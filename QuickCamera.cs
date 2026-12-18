using System.Security.Claims;
using System.Security.Cryptography;
using Npgsql;

sealed record QuickGrant(string Secret,string CameraId,DateTime ExpiresAt,bool Night=false,bool Evidence=false);
sealed record QuickSignal(string Type,string? Light=null);
sealed record QuickState(bool Pending,DateTime? PairedUntil);

// Independent of Android guard credentials. Each zone and role has one outstanding
// invitation and one session (event-only by default). Creating a QR doesn't evict a running camera.
sealed class QuickCameraStore(Database database) {
 // SQL identifiers are selected only from this fixed list, never from request text.
 static string Table(bool sensor,bool laptop)=>laptop?"quick_laptops":sensor?"quick_sensors":"quick_cameras";
 public async Task Initialize() {
  await using var c=await database.Open();
  await using var tx=await c.BeginTransactionAsync();
  await using(var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918282)",c,tx))await l.ExecuteNonQueryAsync();
  foreach(var (sensor,laptop) in new[]{(false,false),(true,false),(false,true)}){
  await using var q=new NpgsqlCommand($"""
   CREATE TABLE IF NOT EXISTS {Table(sensor,laptop)}(
    tenant_id text NOT NULL, camera_id text NOT NULL,
    invite_hash bytea UNIQUE, invite_until timestamptz, invite_owner text, invite_version int,
    session_hash bytea UNIQUE, session_until timestamptz, session_owner text, session_version int,
    PRIMARY KEY(tenant_id,camera_id),
    FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_home_cameras(tenant_id,camera_id) ON DELETE CASCADE
   );
   ALTER TABLE {Table(sensor,laptop)} ADD COLUMN IF NOT EXISTS invite_evidence boolean NOT NULL DEFAULT false;
   ALTER TABLE {Table(sensor,laptop)} ADD COLUMN IF NOT EXISTS session_evidence boolean NOT NULL DEFAULT false;
   ALTER TABLE {Table(sensor,laptop)} ADD COLUMN IF NOT EXISTS invite_night boolean NOT NULL DEFAULT false;
   ALTER TABLE {Table(sensor,laptop)} ADD COLUMN IF NOT EXISTS session_night boolean NOT NULL DEFAULT false;
   """,c,tx);
  await q.ExecuteNonQueryAsync();
  }
  await tx.CommitAsync();
 }
 static string NewSecret()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
 static bool Valid(string secret)=>secret.Length==64 && secret.All(Uri.IsHexDigit);
 static void Bind(NpgsqlCommand q,string tenant,string camera) {
  q.Parameters.AddWithValue("tenant",tenant);
  q.Parameters.AddWithValue("camera",camera);
 }
 public async Task<QuickGrant?> Invite(string tenant,string camera,string owner,int version,bool night=false,bool sensor=false,bool evidence=false,bool laptop=false) {
  if(laptop){ night=false; evidence=false; }
  var secret=NewSecret();
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand($"""
   INSERT INTO {Table(sensor,laptop)}(tenant_id,camera_id,invite_hash,invite_until,invite_owner,invite_version,invite_night,invite_evidence)
   SELECT @tenant,@camera,@hash,now()+interval '5 minutes',@owner,@version,@night,@evidence
   FROM tenant_home_cameras c JOIN auth_memberships m USING(tenant_id) JOIN auth_users u USING(user_id)
   WHERE c.tenant_id=@tenant AND c.camera_id=@camera AND m.user_id=@owner AND m.role='owner'
    AND NOT u.disabled AND u.token_version=@version
   ON CONFLICT(tenant_id,camera_id) DO UPDATE SET invite_hash=@hash,invite_until=excluded.invite_until,
     invite_owner=@owner,invite_version=@version,invite_night=@night,invite_evidence=@evidence
   RETURNING invite_until
   """,c);
  Bind(q,tenant,camera);
  q.Parameters.AddWithValue("night",night);
  q.Parameters.AddWithValue("evidence",evidence && !sensor);
  q.Parameters.AddWithValue("owner",owner);
  q.Parameters.AddWithValue("version",version);
  q.Parameters.AddWithValue("hash",NativeGuardStore.Hash(secret));
  return await q.ExecuteScalarAsync() is DateTime expiry ? new(secret,camera,expiry,night,evidence && !sensor) : null;
 }
 public async Task<QuickGrant?> Claim(string code,bool sensor=false,bool laptop=false) {
  if(!Valid(code))return null;
  var token=NewSecret();
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand($"""
   UPDATE {Table(sensor,laptop)} d SET invite_hash=NULL,invite_until=NULL,
    session_evidence=d.invite_evidence,session_night=d.invite_night,session_owner=d.invite_owner,session_version=d.invite_version,
    session_hash=@hash,session_until=now()+interval '12 hours'
   FROM auth_memberships m JOIN auth_users u USING(user_id)
   WHERE d.invite_hash=@code AND d.invite_until>now() AND m.tenant_id=d.tenant_id
    AND m.user_id=d.invite_owner AND m.role='owner' AND NOT u.disabled AND u.token_version=d.invite_version
   RETURNING d.camera_id,d.session_until,d.session_night,d.session_evidence
   """,c);
  q.Parameters.AddWithValue("code",NativeGuardStore.Hash(code));
  q.Parameters.AddWithValue("hash",NativeGuardStore.Hash(token));
  await using var reader=await q.ExecuteReaderAsync();
  return await reader.ReadAsync() ? new(token,reader.GetString(0),reader.GetDateTime(1),reader.GetBoolean(2),reader.GetBoolean(3)) : null;
 }
 public async Task<GuardDeviceIdentity?> Resolve(string token,bool requireNight=false,bool sensor=false,bool requireEvidence=false,bool laptop=false) {
  if(!Valid(token))return null;
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand($"""
   SELECT d.tenant_id,d.camera_id FROM {Table(sensor,laptop)} d
   JOIN auth_memberships m ON m.tenant_id=d.tenant_id AND m.user_id=d.session_owner
   JOIN auth_users u ON u.user_id=d.session_owner
   WHERE (NOT @evidence OR d.session_evidence) AND (NOT @night OR d.session_night) AND d.session_hash=@hash AND d.session_until>now() AND m.role='owner'
    AND NOT u.disabled AND u.token_version=d.session_version
   """,c);
  q.Parameters.AddWithValue("night",requireNight);
  q.Parameters.AddWithValue("evidence",requireEvidence);
  q.Parameters.AddWithValue("hash",NativeGuardStore.Hash(token));
  await using var reader=await q.ExecuteReaderAsync();
  return await reader.ReadAsync() ? new(reader.GetString(0),reader.GetString(1)) : null;
 }
 public async Task<QuickState> State(string tenant,string camera,bool sensor=false,bool laptop=false) {
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand($"""
   SELECT COALESCE(invite_until>now(),false),CASE WHEN session_until>now()
    AND u.token_version=d.session_version AND NOT u.disabled AND m.role='owner' THEN session_until END
   FROM {Table(sensor,laptop)} d LEFT JOIN auth_users u ON u.user_id=d.session_owner
   LEFT JOIN auth_memberships m ON m.user_id=d.session_owner AND m.tenant_id=d.tenant_id
   WHERE d.tenant_id=@tenant AND d.camera_id=@camera
   """,c);
  Bind(q,tenant,camera);
  await using var r=await q.ExecuteReaderAsync();
  return await r.ReadAsync() ? new(r.GetBoolean(0),r.IsDBNull(1)?null:r.GetDateTime(1)) : new(false,null);
 }
 public async Task Revoke(string tenant,string camera,bool sensor=false,bool laptop=false) {
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand($"DELETE FROM {Table(sensor,laptop)} WHERE tenant_id=@tenant AND camera_id=@camera",c);
  Bind(q,tenant,camera);
  await q.ExecuteNonQueryAsync();
 }
}

static class QuickCameraEndpoints {
 public const string ClaimPath="/api/guard/quick-camera/claim";
 public const string SignalPath="/api/guard/quick-camera/signal";
 static bool Laptop(HttpContext ctx)=>ctx.Request.Query["laptop"]=="1";
 static bool Sensor(HttpContext ctx)=>ctx.Request.Query["sensor"]=="1";
 internal static string Credential(HttpContext ctx) {
  var header=ctx.Request.Headers.Authorization.ToString();
  return header.StartsWith("Camera ",StringComparison.Ordinal)?header[7..]:"";
 }
 public static void MapQuickCamera(this WebApplication app) {
  var owner=app.MapGroup("/api/guard/quick-camera/zones/{camera}");
  owner.AddEndpointFilter(async (context,next)=>{
   var user=context.HttpContext.User;
   if(!IdentityEndpoints.IsOwner(user)||user.FindFirst("tenant_id") is null)return Results.StatusCode(403);
   return await next(context);
  });
  owner.MapPost("/invite",async (string camera,HttpContext ctx,QuickCameraStore store)=>{
   if(ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value is not {} id ||
      !int.TryParse(ctx.User.FindFirst("auth_version")?.Value,out var version))return Results.StatusCode(403);
   var grant=await store.Invite(ctx.User.FindFirst("tenant_id")!.Value,camera,id,version,!Sensor(ctx)&&ctx.Request.Query["night"]=="1",Sensor(ctx),ctx.Request.Query["evidence"]=="1",Laptop(ctx));
   return grant is null ? Results.NotFound() : Results.Ok(grant);
  });
  owner.MapGet("/",async (string camera,HttpContext ctx,QuickCameraStore store)=>
   Results.Ok(await store.State(ctx.User.FindFirst("tenant_id")!.Value,camera,Sensor(ctx),Laptop(ctx))));
  owner.MapPost("/revoke",async (string camera,HttpContext ctx,QuickCameraStore store)=>{
   await store.Revoke(ctx.User.FindFirst("tenant_id")!.Value,camera,Sensor(ctx),Laptop(ctx));
   return Results.NoContent();
  });

  owner.MapPost("/watch/{action}",async (string camera,string action,HttpContext ctx,HomeSecurity home,
    NightBus bus,IHttpClientFactory clients,EarlyWarnings live,EvidenceStore archive)=>{
   var tenant=ctx.User.FindFirst("tenant_id")!.Value;
   if(!await home.HasCamera(tenant,camera))return Results.NotFound();
   var device=new GuardDeviceIdentity(tenant,camera);
   if(action=="night")return Results.Ok(new { pulse=await bus.Read(device,false) });
   if(action=="evidence")return await EvidenceEndpoints.Upload(ctx,device,archive);
   if(action!="signal" || !ctx.Request.HasJsonContentType())return Results.BadRequest();
   QuickSignal? signal;
   try { signal=await ctx.Request.ReadFromJsonAsync<QuickSignal>(); }
   catch(System.Text.Json.JsonException){return Results.BadRequest();}
   if(signal is null || !CameraSignal(signal.Type))return Results.BadRequest();
   return await Handle(signal,false,device,clients,bus,live);
  });

  // These two POSTs use their own opaque credentials, never a household session.
  app.MapPost(ClaimPath,async (HttpContext ctx,QuickCameraStore store,DistributedQuota quota)=>{
   var limit=await quota.ConsumeCameraAsync(quota.ClientIp(ctx));
   if(!limit.Allowed)return Results.StatusCode(429);
   var grant=await store.Claim(Credential(ctx),Sensor(ctx),Laptop(ctx));
   return grant is null ? Results.Unauthorized() : Results.Ok(grant);
  });
  app.MapPost(SignalPath,async (QuickSignal signal,HttpContext ctx,QuickCameraStore store,
                               DistributedQuota quota,IHttpClientFactory clients,NightBus bus,EarlyWarnings live)=>{
   if(Laptop(ctx)){
    if(signal.Type is not ("poll" or "person_seen" or "camera_lost" or "camera_obstructed" or "camera_moved"))return Results.BadRequest();
    if(!(await quota.ConsumeNightAsync(quota.ClientIp(ctx))).Allowed)return Results.StatusCode(429);
    var laptop=await store.Resolve(Credential(ctx),laptop:true);
    if(laptop is null)return Results.Unauthorized();
    if(!(await quota.ConsumeTenantAsync(laptop.TenantId)).Allowed)return Results.StatusCode(429);
    if(signal.Type!="poll"){
     await live.Record(laptop,signal.Type);
     if(signal.Type=="person_seen")await bus.Pulse(laptop,"laptop");
    }
    return Results.Ok(new { pulse=await bus.Read(laptop,true) });
   }
   var sensor=Sensor(ctx);
   if(sensor ? signal.Type is not ("door_vibration" or "vehicle_movement" or "sensor_ready")
             : !CameraSignal(signal.Type))return Results.BadRequest();
   var limit=await quota.ConsumeCameraAsync(quota.ClientIp(ctx));
   if(!limit.Allowed)return Results.StatusCode(429);
   var device=await store.Resolve(Credential(ctx),sensor:sensor);
   if(device is null)return Results.Unauthorized();
   if(!(await quota.ConsumeTenantAsync(device.TenantId)).Allowed)return Results.StatusCode(429);
   return await Handle(signal,sensor,device,clients,bus,live);
  });
 }
 static bool CameraSignal(string type)=>type is "heartbeat" or "motion_detected" or "asset_motion" or "camera_obstructed" or "camera_moved" or "person_seen";
 static async Task<IResult> Handle(QuickSignal signal,bool sensor,GuardDeviceIdentity device,IHttpClientFactory clients,NightBus bus,EarlyWarnings live){
   if(signal.Type is "camera_obstructed" or "camera_moved" or "person_seen"){
    await live.Record(device,signal.Type);
    if(signal.Type=="person_seen")await bus.Pulse(device,"camera");
    return Results.NoContent();
   }
   if(signal.Type=="sensor_ready"){
    await bus.Report(device,"ready",true);
    return Results.NoContent();
   }
   var e=new HomeEvent(Guid.NewGuid().ToString("N"),device.CameraId,signal.Type,DateTimeOffset.UtcNow,0,null,device.TenantId);
   var result=await GatewayProxy.Forward(clients,HttpMethod.Post,"events",e);
   if(result is IStatusCodeHttpResult {StatusCode:202}){
    if(sensor)await bus.Pulse(device,"sensor");
    if(signal.Type is "motion_detected" or "asset_motion")await bus.Pulse(device,"camera");
    if(signal.Type!="heartbeat")await live.Accepted(device,signal.Type);
    if(!sensor && signal.Type=="heartbeat" && signal.Light=="waiting")await bus.Report(device,"waiting");
    else if(!sensor && signal.Light is ("dark" or "bright" or "normal" or "low_battery" or "obstructed"))
     await bus.Report(device,signal.Light);
   }
   return result;
 }
}
