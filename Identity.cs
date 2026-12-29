using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Security.Claims;
using Npgsql;
using StackExchange.Redis;

record LoginInput(string Username, string Password, string? TenantId = null);
record CreateTenantInput(string Name);
record CreateMemberInput(string Username, string Password, string Role = "member");
record RoleInput(string Role);
record ChangePasswordInput(string CurrentPassword,string NewPassword);
record SessionIdentity(string UserId, string Username, string TenantId, string Role, DateTimeOffset ExpiresAt, int AuthVersion);
record LoginResult(string AccessToken, string TokenType, DateTimeOffset ExpiresAt, SessionIdentity User);

sealed class IdentityStore(Database database,HomeSecurity homes,DistributedQuota quota) {
 readonly byte[] signingKey = LoadSigningKey();
 static byte[] LoadSigningKey(){var configured=Environment.GetEnvironmentVariable("AUTH_SIGNING_KEY");if(string.IsNullOrWhiteSpace(configured))throw new InvalidOperationException("Set a private AUTH_SIGNING_KEY with at least 32 bytes.");var key=Encoding.UTF8.GetBytes(configured);if(key.Length<32)throw new InvalidOperationException("AUTH_SIGNING_KEY must contain at least 32 bytes.");return key;}
 static byte[] PasswordHash(string password, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA512, 64);
 static string CreateDummyPasswordHash(){var salt=RandomNumberGenerator.GetBytes(16);return $"pbkdf2-sha512$600000${Encode(salt)}${Encode(PasswordHash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),salt))}";}
 static readonly string DummyPasswordHash=CreateDummyPasswordHash();
 static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+','-').Replace('/','_');
 static byte[] Decode(string value) => Convert.FromBase64String(value.Replace('-','+').Replace('_','/') + new string('=',(4-value.Length%4)%4));
 public async Task Initialize() {
  await using var c=await database.Open(); await using var tx=await c.BeginTransactionAsync();
  await using var lockCmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918275)",c,tx); await lockCmd.ExecuteNonQueryAsync();
  await using var schema=new NpgsqlCommand("""
   CREATE TABLE IF NOT EXISTS auth_tenants(tenant_id text PRIMARY KEY,name text NOT NULL,created_at timestamptz NOT NULL DEFAULT now());
   CREATE TABLE IF NOT EXISTS auth_users(user_id text PRIMARY KEY,username text NOT NULL UNIQUE,password_hash text NOT NULL,created_at timestamptz NOT NULL DEFAULT now(),disabled boolean NOT NULL DEFAULT false,token_version integer NOT NULL DEFAULT 0);
   ALTER TABLE auth_users ADD COLUMN IF NOT EXISTS token_version integer NOT NULL DEFAULT 0;
   CREATE TABLE IF NOT EXISTS auth_memberships(user_id text NOT NULL REFERENCES auth_users(user_id),tenant_id text NOT NULL REFERENCES auth_tenants(tenant_id),role text NOT NULL CHECK(role IN ('owner','member','viewer')),created_at timestamptz NOT NULL DEFAULT now(),PRIMARY KEY(user_id,tenant_id));
   CREATE UNIQUE INDEX IF NOT EXISTS auth_users_username_ci ON auth_users(lower(username));
   INSERT INTO auth_tenants(tenant_id,name) VALUES('local-demo','HomeSentinel Demo Home') ON CONFLICT DO NOTHING;
  """,c,tx); await schema.ExecuteNonQueryAsync();
  var username=Environment.GetEnvironmentVariable("HOMESENTINEL_USER")??"demo"; var password=Environment.GetEnvironmentVariable("HOMESENTINEL_PASSWORD")??"local-demo-change-me";
  if(username.Length is <3 or >64||password.Length<12)throw new InvalidOperationException("Set HOMESENTINEL_USER (3-64 chars) and HOMESENTINEL_PASSWORD (12+ chars) before starting.");
  await using var exists=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM auth_users WHERE username=@username)",c,tx);exists.Parameters.AddWithValue("username",username);var userExists=(bool)(await exists.ExecuteScalarAsync())!;
  if(!userExists){var salt=RandomNumberGenerator.GetBytes(16);var hash=$"pbkdf2-sha512$600000${Encode(salt)}${Encode(PasswordHash(password,salt))}";await using var seed=new NpgsqlCommand("INSERT INTO auth_users(user_id,username,password_hash) VALUES('local-demo-owner',@username,@hash) ON CONFLICT DO NOTHING",c,tx);seed.Parameters.AddWithValue("username",username);seed.Parameters.AddWithValue("hash",hash);await seed.ExecuteNonQueryAsync();}
  await using var membership=new NpgsqlCommand("INSERT INTO auth_memberships(user_id,tenant_id,role) SELECT user_id,'local-demo','owner' FROM auth_users WHERE username=@username ON CONFLICT DO NOTHING",c,tx);membership.Parameters.AddWithValue("username",username);await membership.ExecuteNonQueryAsync();
  await tx.CommitAsync();
  await homes.ProvisionTenant("local-demo");
 }
 public async Task<LoginResult?> Login(LoginInput input, CancellationToken stop = default) {
  if(string.IsNullOrWhiteSpace(input.Username)||input.Username.Length>64||string.IsNullOrEmpty(input.Password)||input.Password.Length>256) return null;
  var snapshot=await ReadLogin(input,stop);
  var stored=snapshot?.PasswordHash??DummyPasswordHash;
  var ok=await PasswordHasherGate.Shared.RunCpu(()=>{var started=Stopwatch.GetTimestamp();try{return Verify(input.Password,stored);}finally{Observability.AuthHashDuration(Stopwatch.GetTimestamp()-started);}},stop);
  if(snapshot is null||!ok) return null;
  var fresh=await ReadLogin(input,stop);
  if(fresh is null||!SameHash(fresh.PasswordHash,snapshot.PasswordHash)) return null;
  var expires=DateTimeOffset.UtcNow.AddMinutes(15);var identity=new SessionIdentity(fresh.Id,fresh.Username,fresh.Tenant,fresh.Role,expires,fresh.AuthVersion);
  return new(Sign(identity),"Bearer",expires,identity);
 }
 sealed record LoginSnapshot(string Id,string Username,string PasswordHash,string Tenant,string Role,int AuthVersion);
 async Task<LoginSnapshot?> ReadLogin(LoginInput input, CancellationToken stop) {
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand("SELECT u.user_id,u.username,u.password_hash,m.tenant_id,m.role,u.token_version FROM auth_users u JOIN auth_memberships m USING(user_id) WHERE lower(u.username)=lower(@username) AND NOT u.disabled AND (@tenant IS NULL OR m.tenant_id=@tenant) ORDER BY (m.tenant_id='local-demo') DESC,m.tenant_id LIMIT 1",c);
  q.Parameters.AddWithValue("username",input.Username.Trim());q.Parameters.AddWithValue("tenant",NpgsqlTypes.NpgsqlDbType.Text,(object?)input.TenantId??DBNull.Value);
  await using var r=await q.ExecuteReaderAsync(stop);
  if(!await r.ReadAsync(stop)) return null;
  return new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt32(5));
 }
 static bool SameHash(string left,string right){var a=Encoding.UTF8.GetBytes(left);var b=Encoding.UTF8.GetBytes(right);return a.Length==b.Length&&CryptographicOperations.FixedTimeEquals(a,b);}
 bool Verify(string password,string stored) {
  try { var parts=stored.Split('$');if(parts.Length!=4||parts[0]!="pbkdf2-sha512"||parts[1]!="600000")return false;var salt=Decode(parts[2]);var expected=Decode(parts[3]);return CryptographicOperations.FixedTimeEquals(PasswordHash(password,salt),expected); } catch { return false; }
 }
 string Sign(SessionIdentity user) {
  var header=Encode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));var payload=Encode(JsonSerializer.SerializeToUtf8Bytes(new {iss="homesentinel",aud="homesentinel-api",sub=user.UserId,username=user.Username,tenant_id=user.TenantId,role=user.Role,ver=user.AuthVersion,exp=user.ExpiresAt.ToUnixTimeSeconds()}));var input=$"{header}.{payload}";var signature=HMACSHA256.HashData(signingKey,Encoding.ASCII.GetBytes(input));return $"{input}.{Encode(signature)}";
 }
 public ClaimsPrincipal? ValidateToken(string token) {
  try {var p=token.Split('.');if(p.Length!=3)return null;using var head=JsonDocument.Parse(Decode(p[0]));if(head.RootElement.GetProperty("alg").GetString()!="HS256")return null;var signed=$"{p[0]}.{p[1]}";var actual=Decode(p[2]);var expected=HMACSHA256.HashData(signingKey,Encoding.ASCII.GetBytes(signed));if(!CryptographicOperations.FixedTimeEquals(actual,expected))return null;
   using var doc=JsonDocument.Parse(Decode(p[1]));var root=doc.RootElement;if(root.GetProperty("iss").GetString()!="homesentinel"||root.GetProperty("aud").GetString()!="homesentinel-api")return null;var exp=root.GetProperty("exp").GetInt64();if(exp<=DateTimeOffset.UtcNow.ToUnixTimeSeconds())return null;var version=root.TryGetProperty("ver",out var v)?v.GetInt32():0;if(version<0)return null;
   var claims=new[]{new Claim(ClaimTypes.NameIdentifier,root.GetProperty("sub").GetString()!),new Claim(ClaimTypes.Name,root.GetProperty("username").GetString()!),new Claim("tenant_id",root.GetProperty("tenant_id").GetString()!),new Claim(ClaimTypes.Role,root.GetProperty("role").GetString()!),new Claim("auth_version",version.ToString()),new Claim("exp",exp.ToString())};return new ClaimsPrincipal(new ClaimsIdentity(claims,"Bearer"));
  }catch{return null;}
 }
 public async Task<bool> CreateMember(string username,string password,string tenantId,string role) {
  username=username.Trim();if(username.Length is <3 or >64||password.Length is <12 or >256||username.Any(char.IsControl)||role is not ("member" or "viewer"))return false;
  var hash=await PasswordHasherGate.Shared.RunCpu(()=>{var salt=RandomNumberGenerator.GetBytes(16);var started=Stopwatch.GetTimestamp();try{return $"pbkdf2-sha512$600000${Encode(salt)}${Encode(PasswordHash(password,salt))}";}finally{Observability.AuthHashDuration(Stopwatch.GetTimestamp()-started);}},CancellationToken.None);
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  await using var insert=new NpgsqlCommand("INSERT INTO auth_users(user_id,username,password_hash) VALUES(@id,@username,@hash) ON CONFLICT DO NOTHING",c,tx);insert.Parameters.AddWithValue("id",Guid.NewGuid().ToString("N"));insert.Parameters.AddWithValue("username",username);insert.Parameters.AddWithValue("hash",hash);if(await insert.ExecuteNonQueryAsync()==0)return false;
  await using var member=new NpgsqlCommand("INSERT INTO auth_memberships(user_id,tenant_id,role) SELECT user_id,@tenant,@role FROM auth_users WHERE username=@username AND EXISTS(SELECT 1 FROM auth_tenants WHERE tenant_id=@tenant)",c,tx);member.Parameters.AddWithValue("tenant",tenantId);member.Parameters.AddWithValue("username",username);member.Parameters.AddWithValue("role",role);if(await member.ExecuteNonQueryAsync()!=1){await tx.RollbackAsync();return false;}
  await tx.CommitAsync();return true;
 }
 public async Task<(string TenantId,string Name)?> CreateTenant(string userId,string name) {
  name=name.Trim();if(name.Length is <2 or >80||name.Any(char.IsControl))return null;var id=Guid.NewGuid().ToString("N");
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  await using(var tenant=new NpgsqlCommand("INSERT INTO auth_tenants(tenant_id,name) VALUES(@id,@name)",c,tx)){tenant.Parameters.AddWithValue("id",id);tenant.Parameters.AddWithValue("name",name);await tenant.ExecuteNonQueryAsync();}
  await using(var membership=new NpgsqlCommand("INSERT INTO auth_memberships(user_id,tenant_id,role) VALUES(@user,@tenant,'owner')",c,tx)){membership.Parameters.AddWithValue("user",userId);membership.Parameters.AddWithValue("tenant",id);await membership.ExecuteNonQueryAsync();}
  await homes.ProvisionTenant(id,c,tx);await tx.CommitAsync();return(id,name);
 }
 public async Task<bool> ChangePassword(string userId,string currentPassword,string newPassword, CancellationToken stop = default) {
  if(newPassword.Length is <12 or >256)return false;
  string? stored;
  {await using var read=await database.Open();await using var q=new NpgsqlCommand("SELECT password_hash FROM auth_users WHERE user_id=@id AND NOT disabled",read);q.Parameters.AddWithValue("id",userId);stored=(string?)await q.ExecuteScalarAsync(stop);}
  if(stored is null){await PasswordHasherGate.Shared.RunCpu(()=>{var startedDummy=Stopwatch.GetTimestamp();try{return Verify(currentPassword,DummyPasswordHash);}finally{Observability.AuthHashDuration(Stopwatch.GetTimestamp()-startedDummy);}},stop);return false;}
  var currentOk=await PasswordHasherGate.Shared.RunCpu(()=>{var started=Stopwatch.GetTimestamp();try{return Verify(currentPassword,stored);}finally{Observability.AuthHashDuration(Stopwatch.GetTimestamp()-started);}},stop);
  if(!currentOk)return false;
  var hash=await PasswordHasherGate.Shared.RunCpu(()=>{var salt=RandomNumberGenerator.GetBytes(16);var hashStarted=Stopwatch.GetTimestamp();try{return $"pbkdf2-sha512$600000${Encode(salt)}${Encode(PasswordHash(newPassword,salt))}";}finally{Observability.AuthHashDuration(Stopwatch.GetTimestamp()-hashStarted);}},stop);
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync(stop);
  await using var check=new NpgsqlCommand("SELECT password_hash FROM auth_users WHERE user_id=@id AND NOT disabled FOR UPDATE",c,tx);check.Parameters.AddWithValue("id",userId);
  var current=(string?)await check.ExecuteScalarAsync(stop);
  if(current is null||!SameHash(current,stored))return false;
  await using var update=new NpgsqlCommand("UPDATE auth_users SET password_hash=@hash,token_version=token_version+1 WHERE user_id=@id RETURNING token_version",c,tx);update.Parameters.AddWithValue("id",userId);update.Parameters.AddWithValue("hash",hash);var version=Convert.ToInt32(await update.ExecuteScalarAsync(stop));await tx.CommitAsync(stop);await quota.AdvanceAuthVersionAsync(userId,version);return true;
 }
 public async Task<bool> SetRole(string username,string tenantId,string role) {
  if(role is not ("member" or "viewer"))return false;await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  string? userId;await using(var q=new NpgsqlCommand("UPDATE auth_memberships SET role=@role FROM auth_users u WHERE auth_memberships.user_id=u.user_id AND lower(u.username)=lower(@username) AND auth_memberships.tenant_id=@tenant AND auth_memberships.role<>'owner' RETURNING auth_memberships.user_id",c,tx)){q.Parameters.AddWithValue("role",role);q.Parameters.AddWithValue("username",username.Trim());q.Parameters.AddWithValue("tenant",tenantId);userId=(string?)await q.ExecuteScalarAsync();}
  if(userId is null)return false;await using var bump=new NpgsqlCommand("UPDATE auth_users SET token_version=token_version+1 WHERE user_id=@id RETURNING token_version",c,tx);bump.Parameters.AddWithValue("id",userId);var version=Convert.ToInt32(await bump.ExecuteScalarAsync());await tx.CommitAsync();await quota.AdvanceAuthVersionAsync(userId,version);return true;
 }
 public async Task<bool> RevokeMembership(string username,string tenantId) {
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();string? userId;
  await using(var q=new NpgsqlCommand("DELETE FROM auth_memberships m USING auth_users u WHERE m.user_id=u.user_id AND lower(u.username)=lower(@username) AND m.tenant_id=@tenant AND m.role<>'owner' RETURNING m.user_id",c,tx)){q.Parameters.AddWithValue("username",username.Trim());q.Parameters.AddWithValue("tenant",tenantId);userId=(string?)await q.ExecuteScalarAsync();}
  if(userId is null)return false;await using var bump=new NpgsqlCommand("UPDATE auth_users SET token_version=token_version+1 WHERE user_id=@id RETURNING token_version",c,tx);bump.Parameters.AddWithValue("id",userId);var version=Convert.ToInt32(await bump.ExecuteScalarAsync());await tx.CommitAsync();await quota.AdvanceAuthVersionAsync(userId,version);return true;
 }
}

static class IdentityEndpoints {
 public static bool CanWrite(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Role)?.Value is "owner" or "member";
 public static bool IsOwner(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Role)?.Value=="owner";
 public static void MapIdentity(this WebApplication app) {
  app.MapPost("/api/auth/login",async (LoginInput input,HttpContext context,IdentityStore identities,DistributedQuota quota)=>{
   QuotaDecision limit;try{limit=await quota.ConsumeLoginAsync(input.Username,quota.ClientIp(context));}catch(RedisException){Observability.QuotaUnavailable();context.Response.Headers.RetryAfter="2";return Results.Json(new {message="Dịch vụ giới hạn đăng nhập tạm thời không khả dụng."},statusCode:503);}
   if(!limit.Allowed){Observability.RateLimited();context.Response.Headers.RetryAfter=limit.RetryAfterSeconds.ToString();context.Response.Headers["X-RateLimit-Limit"]=limit.Limit.ToString();context.Response.Headers["X-RateLimit-Remaining"]="0";return Results.Json(new {message="Đăng nhập quá nhiều lần. Hãy thử lại sau."},statusCode:429);}
   context.Response.Headers["X-RateLimit-Limit"]=limit.Limit.ToString();context.Response.Headers["X-RateLimit-Remaining"]=limit.Remaining.ToString();
   try {var result=await identities.Login(input,context.RequestAborted);if(result is null)return Results.Unauthorized();await quota.PrimeAuthVersionAsync(result.User.UserId,result.User.AuthVersion);return Results.Ok(result);}
   catch(HashBusyException){context.Response.Headers.RetryAfter="2";return Results.Json(new {message="Máy chủ đang bận xác minh mật khẩu. Hãy thử lại sau."},statusCode:503);}
   catch(RedisException){Observability.QuotaUnavailable();context.Response.Headers.RetryAfter="2";return Results.Json(new {message="Dịch vụ phiên đăng nhập tạm thời không khả dụng."},statusCode:503);}
  });
  app.MapGet("/api/auth/session",(HttpContext ctx)=>Results.Ok(new {authenticated=true,user=ctx.User.Identity?.Name,tenantId=ctx.User.FindFirst("tenant_id")?.Value,role=ctx.User.FindFirst(ClaimTypes.Role)?.Value}));
  app.MapPost("/api/auth/users",async (CreateMemberInput input,HttpContext ctx,IdentityStore identities)=>{
   if(ctx.User.FindFirst(ClaimTypes.Role)?.Value!="owner")return Results.StatusCode(403);
   var tenant=ctx.User.FindFirst("tenant_id")?.Value;if(tenant is null)return Results.StatusCode(403);
   try{return await identities.CreateMember(input.Username,input.Password,tenant,input.Role)?Results.Created("/api/auth/users",new {username=input.Username.Trim(),role=input.Role,tenantId=tenant}):Results.Conflict(new {message="Username đã tồn tại, role không hợp lệ hoặc mật khẩu không đạt yêu cầu tối thiểu 12 ký tự."});}
   catch(HashBusyException){return Results.Json(new {message="Máy chủ đang bận xác minh mật khẩu. Hãy thử lại sau."},statusCode:503);}
  });
  app.MapPost("/api/auth/tenants",async (CreateTenantInput input,HttpContext ctx,IdentityStore identities)=>{
   if(!IsOwner(ctx.User))return Results.StatusCode(403);var user=ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;if(user is null)return Results.StatusCode(403);
   return await identities.CreateTenant(user,input.Name) is { } tenant?Results.Created("/api/auth/tenants",new {tenantId=tenant.TenantId,name=tenant.Name,role="owner"}):Results.BadRequest(new {message="Tên household phải có từ 2 đến 80 ký tự."});
  });
  app.MapPut("/api/auth/password",async (ChangePasswordInput input,HttpContext ctx,IdentityStore identities)=>{try{return await identities.ChangePassword(ctx.User.FindFirst(ClaimTypes.NameIdentifier)!.Value,input.CurrentPassword,input.NewPassword,ctx.RequestAborted)?Results.NoContent():Results.BadRequest(new {message="Mật khẩu hiện tại không đúng hoặc mật khẩu mới phải có ít nhất 12 ký tự."});}catch(HashBusyException){return Results.Json(new {message="Máy chủ đang bận xác minh mật khẩu. Hãy thử lại sau."},statusCode:503);}});
  app.MapPut("/api/auth/users/{username}/role",async (string username,RoleInput input,HttpContext ctx,IdentityStore identities)=>{
   if(!IsOwner(ctx.User))return Results.StatusCode(403);var tenant=ctx.User.FindFirst("tenant_id")?.Value;if(tenant is null)return Results.StatusCode(403);
   return await identities.SetRole(username,tenant,input.Role)?Results.NoContent():Results.NotFound();
  });
  app.MapDelete("/api/auth/users/{username}",async (string username,HttpContext ctx,IdentityStore identities)=>{
   if(!IsOwner(ctx.User))return Results.StatusCode(403);var tenant=ctx.User.FindFirst("tenant_id")?.Value;if(tenant is null)return Results.StatusCode(403);
   return await identities.RevokeMembership(username,tenant)?Results.NoContent():Results.NotFound();
  });
 }
}
