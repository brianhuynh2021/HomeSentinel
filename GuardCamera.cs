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

static class GuardEmails {
 public static bool Valid(string email) => email.Length is > 3 and <= 254 && !email.Any(char.IsWhiteSpace) && !email.Contains(',') && !email.Contains(';') && MailAddress.TryCreate(email,out var address) && address.Address==email;
 public static string[] Parse(string? raw) => raw?.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Where(Valid).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray()??[];
}

sealed class GuardSettings(Database database) {
 public async Task Initialize() {
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  await using(var migrationLock=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918276)",c,tx))await migrationLock.ExecuteNonQueryAsync();
  await using(var q=new NpgsqlCommand("CREATE TABLE IF NOT EXISTS tenant_guard_settings(tenant_id text PRIMARY KEY REFERENCES auth_tenants(tenant_id) ON DELETE CASCADE, recipient_email text NOT NULL)",c,tx))await q.ExecuteNonQueryAsync();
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
}

sealed class GuardMailer {
 readonly string host=Environment.GetEnvironmentVariable("GUARD_SMTP_HOST")??"";
 readonly string user=Environment.GetEnvironmentVariable("GUARD_SMTP_USER")??"";
 readonly string password=Environment.GetEnvironmentVariable("GUARD_SMTP_PASSWORD")??"";
 readonly string from=Environment.GetEnvironmentVariable("GUARD_SMTP_FROM")??"";
 readonly int port=int.TryParse(Environment.GetEnvironmentVariable("GUARD_SMTP_PORT"),out var p)?p:587;
 public bool Ready => !string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(password) && MailAddress.TryCreate(from,out _) && port is > 0 and <= 65535;
 public async Task Send(IReadOnlyList<string> recipients,string reason,string camera,byte[]? jpeg,CancellationToken stop) {
  using var message=new MailMessage {
   From=new MailAddress(from),
   Subject=reason=="person_approaching"?"HomeSentinel: người di chuyển trước camera":reason=="person"?"HomeSentinel: phát hiện người":reason=="motion"?"HomeSentinel: phát hiện chuyển động":"HomeSentinel: camera bị ngắt",
   Body=$"Chế độ canh phòng ghi nhận {(reason=="person_approaching"?"người di chuyển trước camera":reason=="person"?"có người trước camera":reason=="motion"?"chuyển động":"camera ngừng hoạt động")} tại khu vực {camera} lúc {DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm:ss} (giờ Việt Nam). Hãy kiểm tra trực tiếp; đây không phải xác nhận có người lạ."
  };
  foreach(var recipient in recipients)message.Bcc.Add(new MailAddress(recipient));
  if(jpeg is not null)message.Attachments.Add(new Attachment(new MemoryStream(jpeg),"guard-photo.jpg","image/jpeg"));
  using var smtp=new SmtpClient(host,port){EnableSsl=true,Credentials=new NetworkCredential(user,password),DeliveryMethod=SmtpDeliveryMethod.Network};
  using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);timeout.CancelAfter(TimeSpan.FromSeconds(15));
  await smtp.SendMailAsync(message,timeout.Token);
 }
}

static class GuardCameraEndpoints {
 const int MaxPhotoBytes=350_000;
 static bool ValidJpeg(byte[] bytes) => bytes.Length is >= 4 and <= MaxPhotoBytes && bytes[0]==0xff && bytes[1]==0xd8 && bytes[^2]==0xff && bytes[^1]==0xd9;
 static bool DeviceAuthorized(HttpContext ctx) {
  var expected=Environment.GetEnvironmentVariable("GUARD_DEVICE_TOKEN");
  var supplied=ctx.Request.Headers["X-Guard-Token"].ToString();
  if(string.IsNullOrEmpty(expected) || supplied.Length!=expected.Length)return false;
  return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied),Encoding.UTF8.GetBytes(expected));
 }

 public static void MapGuardCamera(this WebApplication app) {
  app.MapGet("/api/guard/settings",async (HttpContext ctx,GuardSettings settings,GuardMailer mailer) => {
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
  app.MapGet("/api/guard/device/status",async (HttpContext ctx,GuardSettings settings,GuardMailer mailer) => {
   if(!DeviceAuthorized(ctx))return Results.Unauthorized();
   return Results.Ok(new {mailReady=mailer.Ready,recipientConfigured=(await settings.Get("local-demo")).Length>0});
  });
  app.MapPost("/api/guard/device/photo",async (HttpContext ctx,GuardSettings settings,GuardMailer mailer,IConnectionMultiplexer redis) => {
   if(!DeviceAuthorized(ctx))return Results.Unauthorized();
   return await SendPhoto(ctx,"local-demo",settings,mailer,redis);
  });
  app.MapPost("/api/guard/photo",async (HttpContext ctx,GuardSettings settings,GuardMailer mailer,IConnectionMultiplexer redis) => {
   if(!IdentityEndpoints.CanWrite(ctx.User))return Results.StatusCode(403);
   return await SendPhoto(ctx,ctx.User.FindFirst("tenant_id")!.Value,settings,mailer,redis);
  });
 }
 static async Task<IResult> SendPhoto(HttpContext ctx,string tenant,GuardSettings settings,GuardMailer mailer,IConnectionMultiplexer redis) {
   var reason=ctx.Request.Query["reason"].ToString();
   var camera=ctx.Request.Query["camera"].ToString();
   if(reason is not ("person" or "person_approaching" or "motion" or "camera_lost") || camera is not ("front" or "gate" or "back"))return Results.BadRequest(new {message="Loại cảnh báo hoặc khu vực không hợp lệ."});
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
   var quotaReason=reason is "person" or "person_approaching" ? "person" : reason;
   var key=$"homesentinel:guard-mail:{tenant}:{quotaReason}";
   bool reserved;
   try {reserved=await redis.GetDatabase().StringSetAsync(key,"1",TimeSpan.FromSeconds(quotaReason=="person"?2:30),When.NotExists);}
   catch(RedisException){return Results.Json(new {message="Tạm thời không thể kiểm soát tần suất gửi email."},statusCode:503);}
   if(!reserved)return Results.Json(new {message=quotaReason=="person"?"Cảnh báo người vừa được gửi; hãy đợi 2 giây.":"Cảnh báo cùng loại vừa được kích hoạt; hãy đợi 30 giây."},statusCode:429);
   try {await mailer.Send(recipients,reason,camera,jpeg,ctx.RequestAborted);return Results.Ok(new {sent=true,hasPhoto=jpeg is not null,recipientCount=recipients.Length});}
   catch(OperationCanceledException) when(ctx.RequestAborted.IsCancellationRequested){throw;}
   catch(Exception ex) when(ex is SmtpException or OperationCanceledException or InvalidOperationException) {
    return Results.Json(new {message="Không gửi được email. Kiểm tra cấu hình SMTP và kết nối."},statusCode:502);
   }
  }
}
