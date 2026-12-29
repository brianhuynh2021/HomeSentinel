using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using StackExchange.Redis;

sealed record GuardSettingsInput {
 public string[]? RecipientEmails { get; init; }
 public string? RecipientEmail { get; init; }
}
record GuardSettingsView(string[] RecipientEmails, bool MailReady);
record GuardDeviceIdentity(string TenantId,string CameraId);

static class GuardEmails {
 public static bool Valid(string email) => email.Length is > 3 and <= 254 && !email.Any(char.IsWhiteSpace) && !email.Contains(',') && !email.Contains(';') && MailAddress.TryCreate(email,out var address) && address.Address==email;
 public static string[] Parse(string? raw) => raw?.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Where(Valid).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray()??[];
}

sealed class GuardSettings(Database database) {
 public async Task Initialize() {
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  await using(var migrationLock=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918276)",c,tx))await migrationLock.ExecuteNonQueryAsync();
  await using(var q=new NpgsqlCommand("CREATE TABLE IF NOT EXISTS tenant_guard_settings(tenant_id text PRIMARY KEY REFERENCES auth_tenants(tenant_id) ON DELETE CASCADE, recipient_email text NOT NULL)",c,tx))await q.ExecuteNonQueryAsync();
  await using(var q=new NpgsqlCommand("CREATE TABLE IF NOT EXISTS tenant_guard_devices(tenant_id text NOT NULL,camera_id text NOT NULL,token_hash bytea NOT NULL UNIQUE,created_at timestamptz NOT NULL DEFAULT now(),PRIMARY KEY(tenant_id,camera_id),FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_home_cameras(tenant_id,camera_id) ON DELETE CASCADE)",c,tx))await q.ExecuteNonQueryAsync();
  await tx.CommitAsync();
 }
 public async Task<string[]> Get(string tenant) {
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand("SELECT recipient_email FROM tenant_guard_settings WHERE tenant_id=@tenant",c);
  q.Parameters.AddWithValue("tenant",tenant);
  var saved=(string?)await q.ExecuteScalarAsync();
  var raw=saved??(tenant=="local-demo"?Environment.GetEnvironmentVariable("GUARD_DEFAULT_RECIPIENT"):null);
  return GuardEmails.Parse(raw);
 }
 public async Task Set(string tenant,IReadOnlyList<string> emails) {
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand("INSERT INTO tenant_guard_settings(tenant_id,recipient_email) VALUES(@tenant,@email) ON CONFLICT(tenant_id) DO UPDATE SET recipient_email=excluded.recipient_email",c);
  q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("email",string.Join(',',emails));
  await q.ExecuteNonQueryAsync();
 }
 public async Task<string?> ProvisionDevice(string tenant,string camera) {
  var raw=RandomNumberGenerator.GetBytes(32);var token=Convert.ToBase64String(raw).TrimEnd('=').Replace('+','-').Replace('/','_');var hash=SHA256.HashData(Encoding.UTF8.GetBytes(token));
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand("INSERT INTO tenant_guard_devices(tenant_id,camera_id,token_hash) SELECT @tenant,@camera,@hash WHERE EXISTS(SELECT 1 FROM tenant_home_cameras WHERE tenant_id=@tenant AND camera_id=@camera) ON CONFLICT(tenant_id,camera_id) DO UPDATE SET token_hash=excluded.token_hash,created_at=now()",c);
  q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("camera",camera);q.Parameters.AddWithValue("hash",NpgsqlTypes.NpgsqlDbType.Bytea,hash);
  return await q.ExecuteNonQueryAsync()==1?token:null;
 }
 public async Task<bool> RevokeDevice(string tenant,string camera) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("DELETE FROM tenant_guard_devices WHERE tenant_id=@tenant AND camera_id=@camera",c);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("camera",camera);return await q.ExecuteNonQueryAsync()==1;
 }
 public async Task<GuardDeviceIdentity?> ResolveDevice(string token) {
  if(string.IsNullOrWhiteSpace(token)||token.Length>100)return null;var hash=SHA256.HashData(Encoding.UTF8.GetBytes(token));
  await using var c=await database.Open();await using var q=new NpgsqlCommand("SELECT tenant_id,camera_id FROM tenant_guard_devices WHERE token_hash=@hash",c);q.Parameters.AddWithValue("hash",NpgsqlTypes.NpgsqlDbType.Bytea,hash);await using var r=await q.ExecuteReaderAsync();return await r.ReadAsync()?new GuardDeviceIdentity(r.GetString(0),r.GetString(1)):null;
 }
}

interface IGuardMailer {
 bool Ready {get;}
 Task Send(IReadOnlyList<string> recipients,string reason,string camera,byte[]? jpeg,CancellationToken stop,DateTimeOffset? capturedAt=null);
}

sealed class GuardMailer : IGuardMailer {
 readonly string host=Environment.GetEnvironmentVariable("GUARD_SMTP_HOST")??"";
 readonly string user=Environment.GetEnvironmentVariable("GUARD_SMTP_USER")??"";
 readonly string password=Environment.GetEnvironmentVariable("GUARD_SMTP_PASSWORD")??"";
 readonly string from=Environment.GetEnvironmentVariable("GUARD_SMTP_FROM")??"";
 readonly int port=int.TryParse(Environment.GetEnvironmentVariable("GUARD_SMTP_PORT"),out var p)?p:587;
 public bool Ready => !string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(password) && MailAddress.TryCreate(from,out _) && port is > 0 and <= 65535;
 public Task Send(IReadOnlyList<string> recipients,string reason,string camera,byte[]? jpeg,CancellationToken stop,DateTimeOffset? capturedAt=null) =>
  SendOnce(recipients,reason,camera,jpeg,stop,capturedAt);
 async Task SendOnce(IReadOnlyList<string> recipients,string reason,string camera,byte[]? jpeg,CancellationToken stop,DateTimeOffset? capturedAt) {
  using var message=new MailMessage {
   From=new MailAddress(from),
   Subject=reason=="test"?"HomeSentinel: ảnh thử từ điện thoại":reason=="person_approaching"?"HomeSentinel: người di chuyển trước camera":reason=="person"?"HomeSentinel: phát hiện người":reason=="motion"?"HomeSentinel: phát hiện chuyển động":"HomeSentinel: camera bị ngắt",
   Body=reason=="test"?"Đây là ảnh thử kết nối, không phải cảnh báo phát hiện người.":$"Chế độ canh phòng ghi nhận {(reason=="person_approaching"?"người di chuyển trước camera":reason=="person"?"có người trước camera":reason=="motion"?"chuyển động":"camera ngừng hoạt động")} tại khu vực {camera} lúc {(capturedAt??DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm:ss} (giờ Việt Nam). Email gửi lúc {DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm:ss}. Hãy kiểm tra trực tiếp; đây không phải xác nhận có người lạ."
  };
  foreach(var recipient in recipients)message.Bcc.Add(new MailAddress(recipient));
  if(jpeg is not null)message.Attachments.Add(new Attachment(new MemoryStream(jpeg),"guard-photo.jpg","image/jpeg"));
  using var smtp=new SmtpClient(host,port){EnableSsl=true,Credentials=new NetworkCredential(user,password),DeliveryMethod=SmtpDeliveryMethod.Network};
  using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);timeout.CancelAfter(TimeSpan.FromSeconds(15));
  await smtp.SendMailAsync(message,timeout.Token);
 }
}

static class GuardMailWindow {
 internal const int TenantCameraCap=3;
 internal static string CameraKey(string tenant,string camera,string quotaReason)=>$"homesentinel:guard-mail:{tenant}:{camera}:{quotaReason}";
 internal static string TenantKey(string tenant,string quotaReason)=>$"homesentinel:guard-mail:{tenant}:cap:{quotaReason}";
 internal static string EventKey(string tenant,string eventId)=>$"homesentinel:guard-mail-event:{tenant}:{eventId}";
 // One camera keeps its own window. A tenant can still alert every configured zone, then the cap stops a burst.
 internal const string ReserveScript=@"
local camera=KEYS[1]
local tenant=KEYS[2]
local event=KEYS[3]
local rateTtl=tonumber(ARGV[1])
local cap=tonumber(ARGV[2])
local eventTtl=tonumber(ARGV[3])
if ARGV[4]=='1' then
  local state=redis.call('GET', event)
  if state=='sent' then return 2 end
  if state=='unknown' then return 3 end
  if state=='sending' then return 4 end
  if state=='rejected' then return 5 end
end
if redis.call('EXISTS', camera)==1 then return 0 end
local n=tonumber(redis.call('GET', tenant) or '0')
if n>=cap then return 0 end
local token=ARGV[5]
if not token or token=='' then token='1' end
local windowKey=tenant .. ':owner'
local nextn=redis.call('INCR', tenant)
local window
if nextn==1 then
  window=token
  redis.call('SET', windowKey, window, 'PX', rateTtl)
  redis.call('PEXPIRE', tenant, rateTtl)
else
  window=redis.call('GET', windowKey)
  if not window then
    window=token
    redis.call('SET', windowKey, window, 'PX', rateTtl)
  end
end
redis.call('SET', camera, token .. '|' .. window, 'PX', rateTtl)
if ARGV[4]=='1' then redis.call('SET', event, 'sending', 'PX', eventTtl) end
return 1
";
 // ARGV[1] is the reservation token. A late release whose token no longer matches does not delete a newer camera reservation or decrement a newer tenant window.
 internal const string ReleaseScript=@"
local current=redis.call('GET', KEYS[1])
if not current then return 0 end
local token,window=string.match(current, '^([^|]+)|(.+)$')
if token~=ARGV[1] then return 0 end
redis.call('DEL', KEYS[1])
local windowKey=KEYS[2] .. ':owner'
if redis.call('GET', windowKey)~=window then return 1 end
local n=tonumber(redis.call('GET', KEYS[2]) or '0')
if n>0 then
  n=redis.call('DECR', KEYS[2])
  if n<=0 then redis.call('DEL', KEYS[2]) redis.call('DEL', windowKey) end
end
return 1
";
}

static class GuardCameraEndpoints {
 const int MaxPhotoBytes=350_000;
 static bool ValidJpeg(byte[] bytes) => bytes.Length is >= 4 and <= MaxPhotoBytes && bytes[0]==0xff && bytes[1]==0xd8 && bytes[^2]==0xff && bytes[^1]==0xd9;
 internal static string DeviceToken(HttpContext ctx){var auth=ctx.Request.Headers.Authorization.ToString();return auth.StartsWith("Bearer ",StringComparison.Ordinal)?auth[7..]:ctx.Request.Headers["X-Guard-Token"].ToString();}

 public static void MapGuardCamera(this WebApplication app) {
  app.MapPost("/api/guard/devices/{camera}/token",async (string camera,HttpContext ctx,GuardSettings settings,NativeGuardStore native)=>{
   if(!IdentityEndpoints.IsOwner(ctx.User))return Results.StatusCode(403);
   if(camera is not ("front" or "gate" or "back"))return Results.BadRequest(new {message="Camera không hợp lệ."});
   await native.CancelPairing(ctx.User.FindFirst("tenant_id")!.Value,camera);
   var token=await settings.ProvisionDevice(ctx.User.FindFirst("tenant_id")!.Value,camera);
   if(token is not null)await native.ResetLive(ctx.User.FindFirst("tenant_id")!.Value,camera);
   return token is null?Results.NotFound(new {message="Không tìm thấy camera trong hộ gia đình."}):Results.Ok(new {cameraId=camera,deviceToken=token});
  });
  app.MapDelete("/api/guard/devices/{camera}/token",async (string camera,HttpContext ctx,GuardSettings settings,NativeGuardStore native)=>{
   if(!IdentityEndpoints.IsOwner(ctx.User))return Results.StatusCode(403);
   await native.CancelPairing(ctx.User.FindFirst("tenant_id")!.Value,camera);
   return await settings.RevokeDevice(ctx.User.FindFirst("tenant_id")!.Value,camera)?Results.NoContent():Results.NotFound();
  });
  app.MapGet("/api/guard/settings",async (HttpContext ctx,GuardSettings settings,IGuardMailer mailer) => {
   var tenant=ctx.User.FindFirst("tenant_id")!.Value;
   return Results.Ok(new GuardSettingsView(await settings.Get(tenant),mailer.Ready));
  });
  app.MapPut("/api/guard/settings",async (GuardSettingsInput input,HttpContext ctx,GuardSettings settings) => {
   if(!IdentityEndpoints.IsOwner(ctx.User))return Results.StatusCode(403);
   var raw=input.RecipientEmails??(input.RecipientEmail is null?[]:[input.RecipientEmail]);
   if(raw.Length is < 1 or > 5)return Results.BadRequest(new {message="Chọn từ 1 đến 5 email nhận cảnh báo."});
   var emails=raw.Select(value=>value?.Trim()??"").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
   if(emails.Any(email=>!GuardEmails.Valid(email)))return Results.BadRequest(new {message="Có địa chỉ email nhận cảnh báo không hợp lệ."});
   await settings.Set(ctx.User.FindFirst("tenant_id")!.Value,emails);
   return Results.Ok(new {recipientEmails=emails});
  });
  app.MapGet("/api/guard/device/status",async (string? camera,HttpContext ctx,GuardSettings settings,IGuardMailer mailer) => {
   var device=await settings.ResolveDevice(DeviceToken(ctx));if(device is null)return Results.Unauthorized();
   if(camera is not null&&camera!=device.CameraId)return Results.StatusCode(403);
   return Results.Ok(new {cameraId=device.CameraId,mailReady=mailer.Ready,recipientConfigured=(await settings.Get(device.TenantId)).Length>0});
  });
  app.MapPost("/api/guard/device/photo",async (HttpContext ctx,GuardSettings settings,IGuardMailer mailer,IConnectionMultiplexer redis,NativeGuardStore native,IHostApplicationLifetime lifetime) => {
   var device=await settings.ResolveDevice(DeviceToken(ctx));if(device is null)return Results.Unauthorized();
   if(ctx.Request.Query["camera"].ToString()!=device.CameraId)return Results.StatusCode(403);
   return await SendPhoto(ctx,device.TenantId,settings,mailer,redis,native,device,lifetime.ApplicationStopping);
  });
  app.MapPost("/api/guard/photo",async (HttpContext ctx,GuardSettings settings,IGuardMailer mailer,IConnectionMultiplexer redis) => {
   if(!IdentityEndpoints.CanWrite(ctx.User))return Results.StatusCode(403);
   return await SendPhoto(ctx,ctx.User.FindFirst("tenant_id")!.Value,settings,mailer,redis);
  });
 }
 static async Task MarkBrowserEvent(IConnectionMultiplexer redis,bool useEvent,string eventKey,string state){
  if(!useEvent)return;
  try{await redis.GetDatabase().StringSetAsync(eventKey,state,TimeSpan.FromMinutes(15));}
  catch(RedisException){}
 }
 static IResult ReceiptResult(NativeReceipt receipt) => !receipt.SameContent
  ? Results.Conflict(new {message="Event ID đã được dùng cho nội dung khác."})
  : Results.Json(new {sent=receipt.State=="sent",status=receipt.State,message=receipt.State=="unknown"?"Không xác nhận được kết quả SMTP; không tự gửi lại để tránh email trùng.":null},statusCode:receipt.State=="sending"?202:200);
 internal static async Task<IResult> SendPhoto(HttpContext ctx,string tenant,GuardSettings settings,IGuardMailer mailer,IConnectionMultiplexer redis,NativeGuardStore? native=null,GuardDeviceIdentity? device=null,CancellationToken stop=default) {
   var reason=ctx.Request.Query["reason"].ToString();
   var camera=ctx.Request.Query["camera"].ToString();
   if(!(reason is "person" or "person_approaching" or "motion" or "camera_lost" || device is not null && reason=="test") || camera is not ("front" or "gate" or "back"))return Results.BadRequest(new {message="Loại cảnh báo hoặc khu vực không hợp lệ."});
   if(!mailer.Ready)return Results.Json(new {message="Chưa cấu hình SMTP cho chế độ canh phòng."},statusCode:503);
   var recipients=await settings.Get(tenant);
   if(recipients.Length==0)return Results.Json(new {message="Chưa cài đặt email nhận cảnh báo."},statusCode:409);
   if(ctx.Request.ContentLength is > MaxPhotoBytes)return Results.StatusCode(413);
   if(ctx.Request.ContentType is not ("image/jpeg" or "application/octet-stream"))return Results.BadRequest(new {message="Ảnh phải là JPEG."});
   byte[]? jpeg;
   await using(var buffer=new MemoryStream()) {
    var chunk=new byte[8192];int read;
    while((read=await ctx.Request.Body.ReadAsync(chunk.AsMemory(0,Math.Min(chunk.Length,MaxPhotoBytes+1-(int)buffer.Length)),ctx.RequestAborted))>0) {
     await buffer.WriteAsync(chunk.AsMemory(0,read),ctx.RequestAborted);
     if(buffer.Length>MaxPhotoBytes)return Results.StatusCode(413);
    }
    jpeg=buffer.Length==0&&reason=="camera_lost"?null:buffer.ToArray();
   }
   if(jpeg is not null && !ValidJpeg(jpeg))return Results.BadRequest(new {message="Ảnh JPEG không hợp lệ hoặc quá lớn."});
   var eventId=ctx.Request.Headers["X-Guard-Event-ID"].ToString();
   byte[]? digest=null;
   DateTimeOffset? capturedAt=null;
   var capturedHeader=ctx.Request.Headers["X-Guard-Captured-At"].ToString();
   if(device is not null && capturedHeader.Length>0) {
    if(!DateTimeOffset.TryParse(capturedHeader,System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.AssumeUniversal,out var parsed) || parsed<DateTimeOffset.UtcNow.AddDays(-1) || parsed>DateTimeOffset.UtcNow.AddMinutes(5))return Results.BadRequest(new {message="Thời gian chụp ảnh không hợp lệ hoặc quá hạn 24 giờ."});
    capturedAt=parsed.ToUniversalTime();
   }
   if(device is not null && native is not null && eventId.Length>0) {
    if(!Guid.TryParseExact(eventId,"D",out _))return Results.BadRequest(new {message="Event ID không hợp lệ."});
    digest=SHA256.HashData(Encoding.UTF8.GetBytes(reason+":"+camera+":"+capturedAt?.ToString("O")).Concat(jpeg??[]).ToArray());
    var previous=await native.Receipt(device,eventId,digest);if(previous is not null)return ReceiptResult(previous);
   }
   var quotaReason=reason is "person" or "person_approaching" ? "person" : reason;
   var browserEvent=device is null?ctx.Request.Headers["X-Guard-Event-ID"].ToString():"";
   var useEvent=false;
   var eventKey=GuardMailWindow.CameraKey(tenant,camera,quotaReason);
   if(browserEvent.Length>0){
    if(!Guid.TryParseExact(browserEvent,"D",out _))return Results.BadRequest(new {message="Event ID không hợp lệ."});
    useEvent=true;eventKey=GuardMailWindow.EventKey(tenant,browserEvent);
   }
   var rateTtlMs=quotaReason=="person"?2000:30000;
   var reservationToken=Guid.NewGuid().ToString("N");
   var sendStop=digest is null?ctx.RequestAborted:stop;
   try {
    IResult? gated=null;
    await SmtpDeliveryGate.Shared.RunAsync(async token => {
     long reservation;
     try {
      reservation=(long)await redis.GetDatabase().ScriptEvaluateAsync(GuardMailWindow.ReserveScript,new RedisKey[]{GuardMailWindow.CameraKey(tenant,camera,quotaReason),GuardMailWindow.TenantKey(tenant,quotaReason),eventKey},new RedisValue[]{rateTtlMs,GuardMailWindow.TenantCameraCap,useEvent?20000:0,useEvent?1:0,reservationToken});
     } catch(RedisException){gated=Results.Json(new {message="Tạm thời không thể kiểm soát tần suất gửi email."},statusCode:503);return;}
     if(reservation==2){gated=Results.Ok(new {sent=true,status="sent",hasPhoto=jpeg is not null,recipientCount=recipients.Length});return;}
     if(reservation==3){gated=Results.Json(new {sent=false,status="unknown",message="Không xác nhận được kết quả SMTP; không tự gửi lại để tránh email trùng."},statusCode:200);return;}
     if(reservation==4){ctx.Response.Headers.RetryAfter="2";gated=Results.Json(new {sent=false,status="sending"},statusCode:202);return;}
     if(reservation==5){gated=Results.Json(new {message="Không gửi được email. Kiểm tra cấu hình SMTP và kết nối."},statusCode:422);return;}
     if(reservation!=1){ctx.Response.Headers.RetryAfter=quotaReason=="person"?"2":"30";gated=Results.Json(new {message=quotaReason=="person"?"Cảnh báo người vừa được gửi; hãy đợi 2 giây.":"Cảnh báo cùng loại vừa được kích hoạt; hãy đợi 30 giây."},statusCode:429);return;}
     if(digest is not null) {
      var previous=await native!.Reserve(device!,eventId,digest);if(previous is not null){gated=ReceiptResult(previous);return;}
     }
     try {
      await mailer.Send(recipients,reason,camera,jpeg,token,capturedAt);
      if(digest is not null)await native!.Complete(device!,eventId,"sent");
      await MarkBrowserEvent(redis,useEvent,eventKey,"sent");
      gated=Results.Ok(new {sent=true,status="sent",hasPhoto=jpeg is not null,recipientCount=recipients.Length});
     }
     catch(SmtpBusyException){
      await ReleaseMailReservation(redis,tenant,camera,quotaReason,reservationToken);
      if(digest is not null)await native!.ReleaseSending(device!,eventId);
      await MarkBrowserEvent(redis,useEvent,eventKey,"failed");
      throw;
     }
     catch(OperationCanceledException) when(ctx.RequestAborted.IsCancellationRequested){await MarkBrowserEvent(redis,useEvent,eventKey,"unknown");throw;}
     catch(Exception ex) when(ex is SmtpException or OperationCanceledException or InvalidOperationException) {
      if(digest is not null) {await native!.Complete(device!,eventId,"unknown");gated=ReceiptResult(new("unknown",true));return;}
      if(ex is OperationCanceledException){await MarkBrowserEvent(redis,useEvent,eventKey,"unknown");gated=Results.Json(new {sent=false,status="unknown",message="Không xác nhận được kết quả SMTP; không tự gửi lại để tránh email trùng."},statusCode:200);return;}
      var permanent=ex is InvalidOperationException || ex is SmtpException smtp && smtp.StatusCode is SmtpStatusCode.ClientNotPermitted or SmtpStatusCode.MustIssueStartTlsFirst or SmtpStatusCode.MailboxUnavailable or SmtpStatusCode.MailboxNameNotAllowed or SmtpStatusCode.TransactionFailed or SmtpStatusCode.UserNotLocalTryAlternatePath or SmtpStatusCode.ExceededStorageAllocation or SmtpStatusCode.UserNotLocalWillForward;
      await MarkBrowserEvent(redis,useEvent,eventKey,permanent?"rejected":"failed");
      gated=Results.Json(new {message="Không gửi được email. Kiểm tra cấu hình SMTP và kết nối."},statusCode:permanent?422:502);
     }
    },sendStop);
    return gated??Results.StatusCode(500);
   } catch(SmtpBusyException){
    ctx.Response.Headers.RetryAfter="2";
    return Results.Json(new {message="Hàng đợi gửi email đang đầy. Hãy thử lại."},statusCode:503);
   }
  }
 static async Task ReleaseMailReservation(IConnectionMultiplexer redis,string tenant,string camera,string quotaReason,string reservationToken){
  try{await redis.GetDatabase().ScriptEvaluateAsync(GuardMailWindow.ReleaseScript,new RedisKey[]{GuardMailWindow.CameraKey(tenant,camera,quotaReason),GuardMailWindow.TenantKey(tenant,quotaReason)},new RedisValue[]{reservationToken});}
  catch(RedisException){}
 }
}
