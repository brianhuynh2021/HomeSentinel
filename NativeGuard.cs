using System.Security.Cryptography;
using System.Text;
using Npgsql;
using StackExchange.Redis;

sealed record NativePairing(string Code, DateTime ExpiresAt);
sealed record NativePairClaim(string Code, string DeviceToken);
sealed record NativeHeartbeat(string State, int? FrameAgeSeconds, bool Torch, int? BatteryPercent, int? ReserveMinutes=null) {
 public static bool Valid(NativeHeartbeat input) => input.State is "watching" or "waiting" or "stopped" or "error"
  && (input.BatteryPercent is null or >= 0 and <= 100)
  && (input.ReserveMinutes is null || (input.State is "watching" or "waiting"
      && input.BatteryPercent is not null && input.ReserveMinutes is >=0 and <=10080))
  && (input.FrameAgeSeconds is null or >= 0 and <= 86400)
  && (input.State!="waiting" || input.FrameAgeSeconds is null)
  && (input.State!="watching" || input.FrameAgeSeconds is not null)
  && (input.State=="watching" || !input.Torch);
}
sealed record NativeDeviceView(string CameraId,string State,DateTime? LastSeen,DateTime? LastFrame,bool Torch,int? BatteryPercent,bool Online,int? ReserveMinutes);
sealed record NativeReceipt(string State,bool SameContent);

sealed class NativeGuardStore(Database database) {
 internal static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
 public async Task Initialize() {
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  await using(var q=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918280)",c,tx))await q.ExecuteNonQueryAsync();
  await using(var q=new NpgsqlCommand("""
   CREATE TABLE IF NOT EXISTS guard_pairings(tenant_id text NOT NULL,camera_id text NOT NULL,code_hash bytea NOT NULL UNIQUE,expires_at timestamptz NOT NULL,PRIMARY KEY(tenant_id,camera_id),FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_home_cameras(tenant_id,camera_id) ON DELETE CASCADE);
   CREATE TABLE IF NOT EXISTS guard_device_live(tenant_id text NOT NULL,camera_id text NOT NULL,state text NOT NULL,last_seen timestamptz NOT NULL,last_frame timestamptz,torch boolean NOT NULL,battery integer,PRIMARY KEY(tenant_id,camera_id),FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_guard_devices(tenant_id,camera_id) ON DELETE CASCADE);
   ALTER TABLE guard_device_live ADD COLUMN IF NOT EXISTS reserve_minutes integer;
   CREATE INDEX IF NOT EXISTS guard_device_live_watch ON guard_device_live(last_seen) WHERE state='watching';
   CREATE TABLE IF NOT EXISTS guard_photo_receipts(tenant_id text NOT NULL,camera_id text NOT NULL,event_id text NOT NULL,content_hash bytea NOT NULL,state text NOT NULL,created_at timestamptz NOT NULL DEFAULT now(),PRIMARY KEY(tenant_id,camera_id,event_id),FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_guard_devices(tenant_id,camera_id) ON DELETE CASCADE);
   CREATE INDEX IF NOT EXISTS guard_photo_receipts_retention ON guard_photo_receipts(created_at);
   """,c,tx))await q.ExecuteNonQueryAsync();
  await tx.CommitAsync();
 }
 public async Task<NativePairing?> CreatePairing(string tenant,string camera) {
  var code=Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
  await using var c=await database.Open();await using var q=new NpgsqlCommand("""
   INSERT INTO guard_pairings(tenant_id,camera_id,code_hash,expires_at)
   SELECT @tenant,@camera,@hash,now()+interval '5 minutes' WHERE EXISTS(SELECT 1 FROM tenant_home_cameras WHERE tenant_id=@tenant AND camera_id=@camera)
   ON CONFLICT(tenant_id,camera_id) DO UPDATE SET code_hash=excluded.code_hash,expires_at=excluded.expires_at RETURNING expires_at
   """,c);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("camera",camera);q.Parameters.AddWithValue("hash",Hash(code));
  var expiry=await q.ExecuteScalarAsync();return expiry is DateTime at?new(code,at):null;
 }
 public async Task CancelPairing(string tenant,string camera) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("DELETE FROM guard_pairings WHERE tenant_id=@tenant AND camera_id=@camera",c);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("camera",camera);await q.ExecuteNonQueryAsync();
 }
 // The phone chooses and saves its token before exchanging the code. A lost HTTP response
 // can be recovered with device/status without making a one-time code reusable.
 public async Task<GuardDeviceIdentity?> Claim(string code,string token) {
  if(code.Length!=48 || token.Length!=43 || !code.All(Uri.IsHexDigit) || !token.All(x=>char.IsAsciiLetterOrDigit(x)||x is '-' or '_'))return null;
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  GuardDeviceIdentity device;
  await using(var q=new NpgsqlCommand("DELETE FROM guard_pairings WHERE code_hash=@hash AND expires_at>now() RETURNING tenant_id,camera_id",c,tx)) {
   q.Parameters.AddWithValue("hash",Hash(code));await using var r=await q.ExecuteReaderAsync();if(!await r.ReadAsync())return null;device=new(r.GetString(0),r.GetString(1));
  }
  await using(var q=new NpgsqlCommand("INSERT INTO tenant_guard_devices(tenant_id,camera_id,token_hash) VALUES(@tenant,@camera,@hash) ON CONFLICT(tenant_id,camera_id) DO UPDATE SET token_hash=excluded.token_hash,created_at=now()",c,tx)) {
   q.Parameters.AddWithValue("tenant",device.TenantId);q.Parameters.AddWithValue("camera",device.CameraId);q.Parameters.AddWithValue("hash",Hash(token));await q.ExecuteNonQueryAsync();
  }
  await using(var q=new NpgsqlCommand("DELETE FROM guard_device_live WHERE tenant_id=@tenant AND camera_id=@camera",c,tx)) {q.Parameters.AddWithValue("tenant",device.TenantId);q.Parameters.AddWithValue("camera",device.CameraId);await q.ExecuteNonQueryAsync();}
  await tx.CommitAsync();return device;
 }
 public async Task ResetLive(string tenant,string camera) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("DELETE FROM guard_device_live WHERE tenant_id=@tenant AND camera_id=@camera",c);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("camera",camera);await q.ExecuteNonQueryAsync();
 }
 public async Task Heartbeat(GuardDeviceIdentity device,NativeHeartbeat input) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("""
   INSERT INTO guard_device_live(tenant_id,camera_id,state,last_seen,last_frame,torch,battery,reserve_minutes)
   VALUES(@tenant,@camera,@state,now(),CASE WHEN @age IS NULL THEN NULL ELSE now()-make_interval(secs=>@age) END,@torch,@battery,@reserve)
   ON CONFLICT(tenant_id,camera_id) DO UPDATE SET state=excluded.state,last_seen=excluded.last_seen,last_frame=excluded.last_frame,torch=excluded.torch,battery=excluded.battery,reserve_minutes=excluded.reserve_minutes
   """,c);q.Parameters.AddWithValue("tenant",device.TenantId);q.Parameters.AddWithValue("camera",device.CameraId);q.Parameters.AddWithValue("state",input.State);q.Parameters.AddWithValue("age",NpgsqlTypes.NpgsqlDbType.Integer,(object?)input.FrameAgeSeconds??DBNull.Value);q.Parameters.AddWithValue("torch",input.Torch);q.Parameters.AddWithValue("battery",NpgsqlTypes.NpgsqlDbType.Integer,(object?)input.BatteryPercent??DBNull.Value);
  q.Parameters.AddWithValue("reserve",NpgsqlTypes.NpgsqlDbType.Integer,(object?)input.ReserveMinutes??DBNull.Value);
  await q.ExecuteNonQueryAsync();
 }
 public async Task<List<NativeDeviceView>> Devices(string tenant) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("""
   SELECT d.camera_id,l.state,l.last_seen,l.last_frame,l.torch,l.battery,
    COALESCE(l.last_seen>now()-interval '90 seconds' AND
      (l.state='waiting' OR l.state='watching' AND l.last_frame>now()-interval '30 seconds'),false),l.reserve_minutes
   FROM tenant_guard_devices d LEFT JOIN guard_device_live l USING(tenant_id,camera_id) WHERE d.tenant_id=@tenant ORDER BY d.camera_id
   """,c);q.Parameters.AddWithValue("tenant",tenant);await using var r=await q.ExecuteReaderAsync();var result=new List<NativeDeviceView>();
  while(await r.ReadAsync())result.Add(new(r.GetString(0),r.IsDBNull(1)?"unreported":r.GetString(1),r.IsDBNull(2)?null:r.GetDateTime(2),r.IsDBNull(3)?null:r.GetDateTime(3),!r.IsDBNull(4)&&r.GetBoolean(4),r.IsDBNull(5)?null:r.GetInt32(5),r.GetBoolean(6),r.IsDBNull(7)?null:r.GetInt32(7)));return result;
 }
 public async Task<NativeReceipt?> Receipt(GuardDeviceIdentity device,string id,byte[] hash) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("SELECT CASE WHEN state='sending' AND created_at<now()-interval '45 seconds' THEN 'unknown' ELSE state END,content_hash FROM guard_photo_receipts WHERE tenant_id=@tenant AND camera_id=@camera AND event_id=@id",c);Bind(q,device,id);await using var r=await q.ExecuteReaderAsync();return await r.ReadAsync()?new(r.GetString(0),CryptographicOperations.FixedTimeEquals(r.GetFieldValue<byte[]>(1),hash)):null;
 }
 public async Task<NativeReceipt?> Reserve(GuardDeviceIdentity device,string id,byte[] hash) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("INSERT INTO guard_photo_receipts(tenant_id,camera_id,event_id,content_hash,state) VALUES(@tenant,@camera,@id,@hash,'sending') ON CONFLICT DO NOTHING",c);Bind(q,device,id);q.Parameters.AddWithValue("hash",hash);
  if(await q.ExecuteNonQueryAsync()==1)return null;return await Receipt(device,id,hash);
 }
 public async Task ReleaseSending(GuardDeviceIdentity device,string id) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("DELETE FROM guard_photo_receipts WHERE tenant_id=@tenant AND camera_id=@camera AND event_id=@id AND state='sending'",c);Bind(q,device,id);await q.ExecuteNonQueryAsync();
 }
 public async Task Complete(GuardDeviceIdentity device,string id,string state) {
  await using var c=await database.Open();await using var q=new NpgsqlCommand("UPDATE guard_photo_receipts SET state=@state WHERE tenant_id=@tenant AND camera_id=@camera AND event_id=@id",c);Bind(q,device,id);q.Parameters.AddWithValue("state",state);await q.ExecuteNonQueryAsync();
 }
 static void Bind(NpgsqlCommand q,GuardDeviceIdentity device,string id) {q.Parameters.AddWithValue("tenant",device.TenantId);q.Parameters.AddWithValue("camera",device.CameraId);q.Parameters.AddWithValue("id",id);}
 public async Task Sweep() {
  await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  await using(var q=new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(918281)",c,tx))if(!(bool)(await q.ExecuteScalarAsync())!)return;
  await using(var q=new NpgsqlCommand("""
   INSERT INTO tenant_home_alerts(tenant_id,id,camera_id,title,detail,created_at,kind,bucket)
   SELECT l.tenant_id,'native-offline-'||l.camera_id||'-'||floor(extract(epoch from LEAST(l.last_seen,l.last_frame)))::text,l.camera_id,
    'Điện thoại ngừng canh phòng','Không nhận được trạng thái hoặc khung hình mới từ app Android. Hãy kiểm tra điện thoại.',now(),'device_offline',floor(extract(epoch from LEAST(l.last_seen,l.last_frame)))::bigint
   FROM guard_device_live l JOIN tenant_home_rules r USING(tenant_id)
   WHERE (l.state='error'
     OR l.state IN ('watching','waiting') AND l.last_seen<now()-interval '90 seconds'
     OR l.state='watching' AND l.last_frame<now()-interval '90 seconds') AND r.offline_enabled
   ON CONFLICT DO NOTHING;
   DELETE FROM guard_photo_receipts WHERE (tenant_id,camera_id,event_id) IN (SELECT tenant_id,camera_id,event_id FROM guard_photo_receipts WHERE created_at<now()-interval '7 days' LIMIT 500);
   DELETE FROM guard_pairings WHERE (tenant_id,camera_id) IN (SELECT tenant_id,camera_id FROM guard_pairings WHERE expires_at<now()-interval '1 day' LIMIT 500);
   """,c,tx))await q.ExecuteNonQueryAsync();await tx.CommitAsync();
 }
}

sealed class NativeGuardMonitor(NativeGuardStore store,ILogger<NativeGuardMonitor> log):BackgroundService {
 protected override async Task ExecuteAsync(CancellationToken stop) {
  using var timer=new PeriodicTimer(TimeSpan.FromSeconds(30));
  while(await timer.WaitForNextTickAsync(stop))try {await store.Sweep();}catch(Exception ex) when(!stop.IsCancellationRequested){log.LogWarning(ex,"Native guard status sweep failed");}
 }
}

static class NativeGuardEndpoints {
 public static void MapNativeGuard(this WebApplication app) {
  app.MapPost("/api/guard/devices/{camera}/pairing",async(string camera,HttpContext ctx,NativeGuardStore store)=>{
   ctx.Response.Headers.CacheControl="no-store";
   if(!IdentityEndpoints.IsOwner(ctx.User))return Results.StatusCode(403);
   if(camera is not ("front" or "gate" or "back"))return Results.BadRequest();
   var pairing=await store.CreatePairing(ctx.User.FindFirst("tenant_id")!.Value,camera);return pairing is null?Results.NotFound():Results.Ok(pairing);
  });
  app.MapDelete("/api/guard/devices/{camera}/pairing",async(string camera,HttpContext ctx,NativeGuardStore store)=>{
   if(!IdentityEndpoints.IsOwner(ctx.User))return Results.StatusCode(403);
   await store.CancelPairing(ctx.User.FindFirst("tenant_id")!.Value,camera);return Results.NoContent();
  });
  app.MapPost("/api/guard/device/pair",async(NativePairClaim input,HttpContext ctx,NativeGuardStore store)=>{
   ctx.Response.Headers.CacheControl="no-store";
   if(input.Code is null || input.DeviceToken is null)return Results.BadRequest();
   var device=await store.Claim(input.Code,input.DeviceToken);return device is null?Results.BadRequest(new {message="Mã ghép nối đã dùng, hết hạn hoặc không hợp lệ."}):Results.Ok(new {cameraId=device.CameraId});
  });
  app.MapGet("/api/guard/devices",async(HttpContext ctx,NativeGuardStore store)=>Results.Ok(await store.Devices(ctx.User.FindFirst("tenant_id")!.Value)));
  app.MapPost("/api/guard/device/heartbeat",async(NativeHeartbeat input,HttpContext ctx,GuardSettings settings,NativeGuardStore store)=>{
   var device=await settings.ResolveDevice(GuardCameraEndpoints.DeviceToken(ctx));if(device is null)return Results.Unauthorized();
   if(!NativeHeartbeat.Valid(input))return Results.BadRequest();await store.Heartbeat(device,input);return Results.Ok(new {received=true});
  });
 }
}
