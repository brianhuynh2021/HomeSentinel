using System.Text.Json;
using System.Diagnostics;
using Confluent.Kafka;
using Npgsql;

record HomeEvent(string EventId, string CameraId, string Type, DateTimeOffset OccurredAt, int DurationSeconds, string? Plate, string? TenantId = null);
record HomeRule(bool PersonEnabled, bool UnknownEnabled, bool DepartureEnabled, bool OfflineEnabled, int StartHour, int EndHour, int MinimumSeconds, bool MotionEnabled = true, bool SensorEnabled = true, bool LingeringEnabled = true);
record HomeCamera(string Id, string Name, string Zone, DateTimeOffset? LastSeen, bool Online);
record HomeIncident(string EventId, string Camera, string Zone, string Type, DateTimeOffset OccurredAt, int DurationSeconds, string? Plate);
record HomeAlert(string Id, string Camera, string Zone, string Title, string Detail, DateTimeOffset CreatedAt, string Status,string Kind="");
record HomeSnapshot(HomeRule Rule, List<HomeCamera> Cameras, List<HomeIncident> Incidents, List<HomeAlert> Alerts,List<HomeInsight>? Insights=null,Dictionary<string,string>? QuickHealth=null,List<ZoneWarning>? LiveWarnings=null);
record IncidentPage(List<HomeIncident> Items, DateTimeOffset? NextAt, string? NextId, DateTimeOffset? Since = null);

static class HomeEndpoints {
 static string? Tenant(HttpContext context) => context.User.FindFirst("tenant_id")?.Value;
 public static void MapHomeSecurity(this WebApplication app) {
  app.MapGet("/api/home", async (HttpContext ctx,HomeSecurity db,NightBus bus,EarlyWarnings live) => {
   if(Tenant(ctx) is not { } tenant)return Results.StatusCode(403);
   var snapshot=await db.Snapshot(tenant);
   snapshot=snapshot with {LiveWarnings=await live.Current(tenant,snapshot.Rule)};
   try { return Results.Ok(snapshot with {QuickHealth=await bus.Health(tenant)}); }
   catch(StackExchange.Redis.RedisException){return Results.Ok(snapshot);}
  });
  app.MapGet("/api/home/incidents", async (string? camera, string? type, DateTimeOffset? beforeAt, string? beforeId, DateTimeOffset? since, HttpContext ctx, HomeSecurity db) => {
   if ((beforeAt is null) != string.IsNullOrWhiteSpace(beforeId) || (camera is not null && camera is not ("front" or "gate" or "back")) || (type is not null && !HomeSecurity.IsIncident(type)))
    return Results.BadRequest(new {message="Bộ lọc hoặc con trỏ không hợp lệ."});
   return Tenant(ctx) is { } tenant?Results.Ok(await db.Incidents(tenant,camera,type,beforeAt,beforeId,since)):Results.StatusCode(403);
  });
  app.MapPut("/api/home/rule", async (HomeRule rule, HttpContext ctx, HomeSecurity db) => {
   if(!IdentityEndpoints.IsOwner(ctx.User)) return Results.StatusCode(403);
   if(rule.StartHour is < 0 or > 23 || rule.EndHour is < 0 or > 23 || rule.MinimumSeconds is < 1 or > 3600) return Results.BadRequest(new { message="Giờ từ 0 đến 23; thời gian tối thiểu từ 1 đến 3600 giây." });
   var tenant=Tenant(ctx);if(tenant is null)return Results.StatusCode(403);await db.UpdateRule(tenant,rule); return Results.Ok(rule);
  });
  app.MapPost("/api/home/events", async (HomeEvent e, HttpContext ctx, HomeSecurity db, Producer producer) => {
   if(!IdentityEndpoints.CanWrite(ctx.User)) return Results.StatusCode(403);
   var tenant=Tenant(ctx);if(tenant is null)return Results.StatusCode(403);e=e with {TenantId=tenant};
   if(!HomeSecurity.Valid(e) || e.OccurredAt < DateTimeOffset.UtcNow.AddDays(-1) || e.OccurredAt > DateTimeOffset.UtcNow.AddDays(1) || !await db.HasCamera(tenant,e.CameraId)) return Results.BadRequest(new { message="Event không hợp lệ hoặc camera không tồn tại." });
   try { await producer.SendHome(e);return Results.Accepted($"/api/events/{Uri.EscapeDataString(e.EventId)}",new {eventId=e.EventId,status="queued"}); }
   catch(ProduceException<string,string>) { return Results.Problem("Không thể gửi event đến Kafka.",statusCode:503); }
  });
  app.MapPost("/api/home/alerts/{id}/review", async (string id, ReviewInput input, HttpContext ctx, HomeSecurity db) => {
   if(!IdentityEndpoints.CanWrite(ctx.User)) return Results.StatusCode(403);
   if(input.Status is not ("reviewed" or "false_alarm" or "normal" or "suspicious")) return Results.BadRequest(new {message="Trạng thái không hợp lệ."});
   var tenant=Tenant(ctx);if(tenant is null)return Results.StatusCode(403);return await db.Review(tenant,id,input.Status) ? Results.Ok(new {status=input.Status}) : Results.NotFound();
  });
 }
}
record ReviewInput(string Status);
sealed class HomeSecurity(Database database) {
 internal static string PartitionKey(string tenantId, string cameraId) => tenantId + ":" + cameraId;
 // A replica may scan again only after the interval, minus two seconds of scheduler skew.
 internal static bool OfflineScanDue(DateTimeOffset? lastSuccess, DateTimeOffset now, int intervalSeconds) {
  if (lastSuccess is null) return true;
  var skew = Math.Max(intervalSeconds - 2, 1);
  return lastSuccess.Value <= now.AddSeconds(-skew);
 }
 public static bool IsIncident(string type) => type is "person_near_vehicle" or "unknown_vehicle" or "vehicle_departed"
  or "vehicle_missing" or "vehicle_shifted" or "vehicle_exited"
  or "motion_detected" or "asset_motion" or "vehicle_detected_synthetic" or "door_vibration" or "vehicle_movement" or "person_lingering";
 public static bool Valid(HomeEvent? e) => e is not null && !string.IsNullOrWhiteSpace(e.TenantId) && !string.IsNullOrWhiteSpace(e.EventId) && e.EventId.Length<=100 && !string.IsNullOrWhiteSpace(e.CameraId) && e.CameraId.Length<=50 && (e.Type == "heartbeat" || IsIncident(e.Type))
  && (e.Type != "person_lingering" || e.DurationSeconds >= 60) && e.OccurredAt != default && e.DurationSeconds is >= 0 and <= 3600 && (e.Plate is null || e.Plate.Length<=30);
 public async Task Initialize() { await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();await using var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918274)",c,tx);await l.ExecuteNonQueryAsync();await using var cmd=new NpgsqlCommand("""
 CREATE TABLE IF NOT EXISTS home_cameras(id text primary key,name text not null,zone text not null,last_seen timestamptz);
 CREATE TABLE IF NOT EXISTS home_rules(id int primary key,person_enabled boolean not null,unknown_enabled boolean not null,departure_enabled boolean not null,offline_enabled boolean not null,start_hour int not null,end_hour int not null,minimum_seconds int not null);
 CREATE TABLE IF NOT EXISTS home_events(event_id text primary key,camera_id text not null references home_cameras(id),type text not null,occurred_at timestamptz not null,duration_seconds int not null,plate text);
 ALTER TABLE home_rules ADD COLUMN IF NOT EXISTS motion_enabled boolean NOT NULL DEFAULT true;
 CREATE INDEX IF NOT EXISTS home_events_timeline ON home_events(occurred_at DESC,event_id DESC) WHERE type <> 'heartbeat';
 CREATE TABLE IF NOT EXISTS home_alerts(id text primary key,camera_id text not null references home_cameras(id),title text not null,detail text not null,created_at timestamptz not null,status text not null default 'open',kind text not null,bucket bigint not null, UNIQUE(camera_id,kind,bucket));
 INSERT INTO home_cameras VALUES ('front','Camera sân trước','Sân trước',now()),('gate','Camera cổng','Cổng và trước nhà',now()),('back','Camera sau nhà','Sau nhà',now()) ON CONFLICT DO NOTHING;
 INSERT INTO home_rules(id,person_enabled,unknown_enabled,departure_enabled,offline_enabled,start_hour,end_hour,minimum_seconds) VALUES (1,true,true,true,true,23,5,30) ON CONFLICT DO NOTHING;
 CREATE TABLE IF NOT EXISTS tenant_home_cameras(tenant_id text NOT NULL,camera_id text NOT NULL,name text NOT NULL,zone text NOT NULL,last_seen timestamptz,PRIMARY KEY(tenant_id,camera_id));
 CREATE TABLE IF NOT EXISTS tenant_home_rules(tenant_id text PRIMARY KEY,person_enabled boolean NOT NULL,unknown_enabled boolean NOT NULL,departure_enabled boolean NOT NULL,offline_enabled boolean NOT NULL,start_hour int NOT NULL,end_hour int NOT NULL,minimum_seconds int NOT NULL,motion_enabled boolean NOT NULL DEFAULT true);
 ALTER TABLE tenant_home_rules ADD COLUMN IF NOT EXISTS sensor_enabled boolean NOT NULL DEFAULT true;
 ALTER TABLE tenant_home_rules ADD COLUMN IF NOT EXISTS lingering_enabled boolean NOT NULL DEFAULT true;
 CREATE INDEX IF NOT EXISTS tenant_home_cameras_last_seen ON tenant_home_cameras(last_seen,tenant_id,camera_id) WHERE last_seen IS NOT NULL;
 CREATE TABLE IF NOT EXISTS tenant_home_events(tenant_id text NOT NULL,event_id text NOT NULL,camera_id text NOT NULL,type text NOT NULL,occurred_at timestamptz NOT NULL,duration_seconds int NOT NULL,plate text,PRIMARY KEY(tenant_id,event_id),FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_home_cameras(tenant_id,camera_id));
 CREATE TABLE IF NOT EXISTS tenant_home_alerts(tenant_id text NOT NULL,id text NOT NULL,camera_id text NOT NULL,title text NOT NULL,detail text NOT NULL,created_at timestamptz NOT NULL,status text NOT NULL DEFAULT 'open',kind text NOT NULL,bucket bigint NOT NULL,PRIMARY KEY(tenant_id,id),UNIQUE(tenant_id,camera_id,kind,bucket),FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_home_cameras(tenant_id,camera_id));
 CREATE TABLE IF NOT EXISTS vehicle_enrichments(tenant_id text NOT NULL,event_id text NOT NULL,status text NOT NULL DEFAULT 'pending',vehicle_class text,provider text,created_at timestamptz NOT NULL DEFAULT now(),completed_at timestamptz,PRIMARY KEY(tenant_id,event_id),FOREIGN KEY(tenant_id,event_id) REFERENCES tenant_home_events(tenant_id,event_id));
 ALTER TABLE vehicle_enrichments ADD COLUMN IF NOT EXISTS attempts integer NOT NULL DEFAULT 0;
 ALTER TABLE vehicle_enrichments ADD COLUMN IF NOT EXISTS next_attempt_at timestamptz NOT NULL DEFAULT now();
 ALTER TABLE vehicle_enrichments ADD COLUMN IF NOT EXISTS claim_version bigint NOT NULL DEFAULT 0;
 DROP INDEX IF EXISTS vehicle_enrichments_pending;
 CREATE INDEX IF NOT EXISTS vehicle_enrichments_due ON vehicle_enrichments(next_attempt_at,created_at,tenant_id,event_id) WHERE status='pending';
 CREATE TABLE IF NOT EXISTS tenant_processed_events(tenant_id text NOT NULL,event_id text NOT NULL,status text NOT NULL,error text,processed_at timestamptz NOT NULL DEFAULT now(),PRIMARY KEY(tenant_id,event_id));
 CREATE INDEX IF NOT EXISTS tenant_home_events_timeline ON tenant_home_events(tenant_id,occurred_at DESC,event_id DESC) WHERE type <> 'heartbeat';
 CREATE INDEX IF NOT EXISTS tenant_home_heartbeats_retention ON tenant_home_events(tenant_id,occurred_at,event_id) WHERE type='heartbeat';
 CREATE INDEX IF NOT EXISTS tenant_home_alerts_timeline ON tenant_home_alerts(tenant_id,created_at DESC);
 CREATE TABLE IF NOT EXISTS home_offline_scans(id boolean PRIMARY KEY DEFAULT true CHECK (id), last_success_at timestamptz);
 INSERT INTO home_offline_scans(id) VALUES (true) ON CONFLICT DO NOTHING;
 INSERT INTO tenant_home_cameras(tenant_id,camera_id,name,zone,last_seen) VALUES('local-demo','front','Camera sân trước','Sân trước',now()),('local-demo','gate','Camera cổng','Cổng và trước nhà',now()),('local-demo','back','Camera sau nhà','Sau nhà',now()) ON CONFLICT DO NOTHING;
 INSERT INTO tenant_home_rules(tenant_id,person_enabled,unknown_enabled,departure_enabled,offline_enabled,start_hour,end_hour,minimum_seconds,motion_enabled) SELECT 'local-demo',person_enabled,unknown_enabled,departure_enabled,offline_enabled,start_hour,end_hour,minimum_seconds,motion_enabled FROM home_rules WHERE id=1 ON CONFLICT DO NOTHING;
 INSERT INTO tenant_home_events(tenant_id,event_id,camera_id,type,occurred_at,duration_seconds,plate) SELECT 'local-demo',event_id,camera_id,type,occurred_at,duration_seconds,plate FROM home_events ON CONFLICT DO NOTHING;
 INSERT INTO tenant_home_alerts(tenant_id,id,camera_id,title,detail,created_at,status,kind,bucket) SELECT 'local-demo',id,camera_id,title,detail,created_at,status,kind,bucket FROM home_alerts ON CONFLICT DO NOTHING;
 INSERT INTO tenant_processed_events(tenant_id,event_id,status,error,processed_at) SELECT 'local-demo',event_id,status,error,processed_at FROM processed_events ON CONFLICT DO NOTHING;
 """,c,tx);await cmd.ExecuteNonQueryAsync();await tx.CommitAsync(); }
 public async Task ProvisionTenant(string tenant) {await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();await ProvisionTenant(tenant,c,tx);await tx.CommitAsync();}
 public async Task ProvisionTenant(string tenant,NpgsqlConnection c,NpgsqlTransaction tx) {await using(var cameras=new NpgsqlCommand("INSERT INTO tenant_home_cameras(tenant_id,camera_id,name,zone) VALUES(@tenant,'front','Camera sân trước','Sân trước'),(@tenant,'gate','Camera cổng','Cổng và trước nhà'),(@tenant,'back','Camera sau nhà','Sau nhà') ON CONFLICT DO NOTHING",c,tx)){cameras.Parameters.AddWithValue("tenant",tenant);await cameras.ExecuteNonQueryAsync();}await using(var rule=new NpgsqlCommand("INSERT INTO tenant_home_rules(tenant_id,person_enabled,unknown_enabled,departure_enabled,offline_enabled,start_hour,end_hour,minimum_seconds,motion_enabled) VALUES(@tenant,true,true,true,true,23,5,30,true) ON CONFLICT DO NOTHING",c,tx)){rule.Parameters.AddWithValue("tenant",tenant);await rule.ExecuteNonQueryAsync();}}
 public async Task<bool> HasCamera(string tenant,string id) {await using var c=await database.Open();await using var q=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM tenant_home_cameras WHERE tenant_id=@tenant AND camera_id=@id)",c);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",id);return (bool)(await q.ExecuteScalarAsync())!;}
 public async Task UpdateRule(string tenant,HomeRule r) {
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand("UPDATE tenant_home_rules SET person_enabled=@person,unknown_enabled=@unknown,departure_enabled=@departure,offline_enabled=@offline,start_hour=@start,end_hour=@end,minimum_seconds=@seconds,motion_enabled=@motion,sensor_enabled=@sensor,lingering_enabled=@lingering WHERE tenant_id=@tenant",c);
  q.Parameters.AddWithValue("tenant",tenant);
  q.Parameters.AddWithValue("person",r.PersonEnabled);
  q.Parameters.AddWithValue("unknown",r.UnknownEnabled);
  q.Parameters.AddWithValue("departure",r.DepartureEnabled);
  q.Parameters.AddWithValue("offline",r.OfflineEnabled);
  q.Parameters.AddWithValue("start",r.StartHour);
  q.Parameters.AddWithValue("end",r.EndHour);
  q.Parameters.AddWithValue("seconds",r.MinimumSeconds);
  q.Parameters.AddWithValue("motion",r.MotionEnabled);
  q.Parameters.AddWithValue("sensor",r.SensorEnabled);
  q.Parameters.AddWithValue("lingering",r.LingeringEnabled);
  await q.ExecuteNonQueryAsync();
 }
 const string RuleQuery = """
  SELECT person_enabled,unknown_enabled,departure_enabled,offline_enabled,start_hour,end_hour,
         minimum_seconds,motion_enabled,sensor_enabled,lingering_enabled
  FROM tenant_home_rules WHERE tenant_id=@tenant
  """;
 static HomeRule ReadRule(NpgsqlDataReader r) => new(r.GetBoolean(0),r.GetBoolean(1),r.GetBoolean(2),r.GetBoolean(3),r.GetInt32(4),r.GetInt32(5),r.GetInt32(6),r.GetBoolean(7),r.GetBoolean(8),r.GetBoolean(9));
 public async Task<HomeSnapshot> Snapshot(string tenant) {await using var c=await database.Open();HomeRule rule;var cameras=new List<HomeCamera>();var events=new List<HomeIncident>();var alerts=new List<HomeAlert>();
  await using var batch=new NpgsqlBatch(c);
  foreach(var sql in new[]{
   RuleQuery,
   "SELECT camera_id,name,zone,last_seen,last_seen > now()-interval '5 minutes' FROM tenant_home_cameras WHERE tenant_id=@tenant ORDER BY camera_id",
   "SELECT e.event_id,c.name,c.zone,e.type,e.occurred_at,e.duration_seconds,e.plate FROM tenant_home_events e JOIN tenant_home_cameras c ON c.tenant_id=e.tenant_id AND c.camera_id=e.camera_id WHERE e.tenant_id=@tenant AND e.type <> 'heartbeat' ORDER BY e.occurred_at DESC LIMIT 100",
   "SELECT a.id,c.name,c.zone,a.title,a.detail,a.created_at,a.status,a.kind FROM tenant_home_alerts a JOIN tenant_home_cameras c ON c.tenant_id=a.tenant_id AND c.camera_id=a.camera_id WHERE a.tenant_id=@tenant ORDER BY a.created_at DESC LIMIT 100"
  }) {var command=new NpgsqlBatchCommand(sql);command.Parameters.AddWithValue("tenant",tenant);batch.BatchCommands.Add(command);}
  await using var r=await batch.ExecuteReaderAsync();
  if(!await r.ReadAsync())throw new InvalidOperationException("Tenant home not provisioned.");rule=ReadRule(r);
  await r.NextResultAsync();while(await r.ReadAsync())cameras.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.IsDBNull(3)?null:r.GetFieldValue<DateTimeOffset>(3),!r.IsDBNull(4)&&r.GetBoolean(4)));
  await r.NextResultAsync();while(await r.ReadAsync())events.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetFieldValue<DateTimeOffset>(4),r.GetInt32(5),r.IsDBNull(6)?null:r.GetString(6)));
  await r.NextResultAsync();while(await r.ReadAsync())alerts.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetFieldValue<DateTimeOffset>(5),r.GetString(6),r.GetString(7)));
  return new(rule,cameras,events,alerts,HomeInsights.Build(rule,events,alerts,DateTimeOffset.UtcNow));
 }
 public async Task<IncidentPage> Incidents(string tenant,string? camera,string? type,DateTimeOffset? beforeAt,string? beforeId,DateTimeOffset? since = null) {
  const int pageSize=20;var items=new List<HomeIncident>();await using var c=await database.Open();
  await using var q=new NpgsqlCommand("""
   SELECT e.event_id,c.name,c.zone,e.type,e.occurred_at,e.duration_seconds,e.plate
   FROM tenant_home_events e JOIN tenant_home_cameras c ON c.tenant_id=e.tenant_id AND c.camera_id=e.camera_id
   WHERE e.tenant_id=@tenant AND e.type <> 'heartbeat' AND (@camera::text IS NULL OR e.camera_id=@camera)
     AND (@type::text IS NULL OR e.type=@type)
     AND (@since::timestamptz IS NULL OR e.occurred_at >= @since)
     AND (@at::timestamptz IS NULL OR (e.occurred_at,e.event_id)<(@at,@id))
   ORDER BY e.occurred_at DESC,e.event_id DESC LIMIT 21
  """,c);
  q.Parameters.AddWithValue("tenant",tenant);
  q.Parameters.AddWithValue("camera",NpgsqlTypes.NpgsqlDbType.Text,(object?)camera??DBNull.Value);
  q.Parameters.AddWithValue("type",NpgsqlTypes.NpgsqlDbType.Text,(object?)type??DBNull.Value);
  q.Parameters.AddWithValue("since",NpgsqlTypes.NpgsqlDbType.TimestampTz,(object?)since?.ToUniversalTime()??DBNull.Value);
  q.Parameters.AddWithValue("at",NpgsqlTypes.NpgsqlDbType.TimestampTz,(object?)beforeAt?.ToUniversalTime()??DBNull.Value);
  q.Parameters.AddWithValue("id",NpgsqlTypes.NpgsqlDbType.Text,(object?)beforeId??DBNull.Value);
  await using var r=await q.ExecuteReaderAsync();while(await r.ReadAsync())items.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetFieldValue<DateTimeOffset>(4),r.GetInt32(5),r.IsDBNull(6)?null:r.GetString(6)));
  var hasMore=items.Count>pageSize;if(hasMore)items.RemoveAt(pageSize);var last=items.LastOrDefault();
  return new(items,hasMore?last!.OccurredAt:null,hasMore?last!.EventId:null,since);
 }
 public async Task<bool> Review(string tenant,string id,string status){await using var c=await database.Open();await using var q=new NpgsqlCommand("UPDATE tenant_home_alerts SET status=@status WHERE tenant_id=@tenant AND id=@id",c);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("status",status);q.Parameters.AddWithValue("id",id);return await q.ExecuteNonQueryAsync()>0;}
 public async Task Process(HomeEvent e) {var tenant=e.TenantId!;await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync();
  await using(var q=new NpgsqlCommand("INSERT INTO tenant_processed_events(tenant_id,event_id,status) VALUES(@tenant,@id,'processing') ON CONFLICT DO NOTHING",c,tx)){q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",e.EventId);if(await q.ExecuteNonQueryAsync()==0){await tx.CommitAsync();Observability.Duplicate();return;}}
  await using(var q=new NpgsqlCommand("INSERT INTO tenant_home_events(tenant_id,event_id,camera_id,type,occurred_at,duration_seconds,plate) VALUES(@tenant,@id,@camera,@type,@at,@duration,@plate)",c,tx)){q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",e.EventId);q.Parameters.AddWithValue("camera",e.CameraId);q.Parameters.AddWithValue("type",e.Type);q.Parameters.AddWithValue("at",e.OccurredAt.ToUniversalTime());q.Parameters.AddWithValue("duration",e.DurationSeconds);q.Parameters.AddWithValue("plate",(object?)e.Plate??DBNull.Value);await q.ExecuteNonQueryAsync();}
  if(e.Type == "vehicle_detected_synthetic") {await using var q=new NpgsqlCommand("INSERT INTO vehicle_enrichments(tenant_id,event_id) VALUES(@tenant,@id)",c,tx);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",e.EventId);await q.ExecuteNonQueryAsync();}
  // A standalone accelerometer event is not evidence that the camera is alive.
  if(e.Type is not ("door_vibration" or "vehicle_movement")) {
   await using var q=new NpgsqlCommand("""
    UPDATE tenant_home_cameras SET last_seen=GREATEST(COALESCE(last_seen,@at),@at)
    WHERE tenant_id=@tenant AND camera_id=@camera
    """,c,tx);
   q.Parameters.AddWithValue("tenant",tenant);
   q.Parameters.AddWithValue("camera",e.CameraId);
   q.Parameters.AddWithValue("at",e.OccurredAt.ToUniversalTime());
   await q.ExecuteNonQueryAsync();
  }
  HomeRule rule;
  await using(var q=new NpgsqlCommand(RuleQuery,c,tx)) {
   q.Parameters.AddWithValue("tenant",tenant);
   await using var r=await q.ExecuteReaderAsync();
   if(!await r.ReadAsync())throw new InvalidOperationException("Event tenant has no home rules.");
   rule=ReadRule(r);
  }
  var triggered=HomeRules.ShouldAlert(e,rule);
  if(triggered){
   var (title,detail)=HomeRules.DescribeAlert(e);
   await using var q=new NpgsqlCommand("INSERT INTO tenant_home_alerts(tenant_id,id,camera_id,title,detail,created_at,kind,bucket) VALUES(@tenant,@id,@camera,@title,@detail,@at,@kind,@bucket) ON CONFLICT(tenant_id,camera_id,kind,bucket) DO NOTHING",c,tx);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",Guid.NewGuid().ToString("N"));q.Parameters.AddWithValue("camera",e.CameraId);q.Parameters.AddWithValue("title",title);q.Parameters.AddWithValue("detail",detail);q.Parameters.AddWithValue("at",e.OccurredAt.ToUniversalTime());q.Parameters.AddWithValue("kind",e.Type);q.Parameters.AddWithValue("bucket",e.OccurredAt.ToUnixTimeSeconds()/300);await q.ExecuteNonQueryAsync();}
  await using(var q=new NpgsqlCommand("UPDATE tenant_processed_events SET status='processed' WHERE tenant_id=@tenant AND event_id=@id",c,tx)){q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",e.EventId);await q.ExecuteNonQueryAsync();}await tx.CommitAsync();Observability.Processed();
 }
 public readonly record struct OfflineScan(bool Ran, int Alerts);
 public async Task<OfflineScan> CheckOffline(CancellationToken stop = default){
  var interval=ConcurrencyLimits.Read("OFFLINE_SCAN_INTERVAL_SECONDS",30,5,3600);
  await using var c=await database.Open();
  await using var tx=await c.BeginTransactionAsync(stop);
  await using(var election=new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(918277)",c,tx)){
   if(!(bool)(await election.ExecuteScalarAsync(stop))!){await tx.RollbackAsync(stop);Observability.OfflineScanSkipped();return new(false,0);}
  }
  await using(var due=new NpgsqlCommand("SELECT last_success_at IS NULL OR last_success_at <= now() - make_interval(secs => GREATEST(@interval - 2, 1)) FROM home_offline_scans WHERE id",c,tx)){
   due.Parameters.AddWithValue("interval",interval);
   if(await due.ExecuteScalarAsync(stop) is not true){await tx.CommitAsync(stop);Observability.OfflineScanSkipped();return new(false,0);}
  }
  var started=Stopwatch.GetTimestamp();
  int alerts;
  await using(var q=new NpgsqlCommand("""
   WITH inserted AS (
    INSERT INTO tenant_home_alerts(tenant_id,id,camera_id,title,detail,created_at,kind,bucket)
    SELECT c.tenant_id,'offline-'||c.camera_id||'-'||floor(extract(epoch from c.last_seen))::text,c.camera_id,'Camera mất kết nối','Không nhận được heartbeat trong 5 phút. Kiểm tra kết nối camera.',now(),'offline',floor(extract(epoch from c.last_seen))::bigint
    FROM tenant_home_cameras c JOIN tenant_home_rules r USING(tenant_id) WHERE c.last_seen < now()-interval '5 minutes' AND r.offline_enabled ON CONFLICT DO NOTHING
    RETURNING 1
   )
   SELECT count(*)::int FROM inserted
   """,c,tx)){alerts=Convert.ToInt32(await q.ExecuteScalarAsync(stop));}
  await using(var mark=new NpgsqlCommand("UPDATE home_offline_scans SET last_success_at=now() WHERE id",c,tx))await mark.ExecuteNonQueryAsync(stop);
  await tx.CommitAsync(stop);
  Observability.OfflineScanCompleted(Stopwatch.GetElapsedTime(started),alerts);
  return new(true,alerts);
 }
}
sealed class HomeOfflineMonitor(HomeSecurity db, ILogger<HomeOfflineMonitor> log) : BackgroundService {
 readonly SemaphoreSlim gate=new(1,1);
 protected override async Task ExecuteAsync(CancellationToken stop){
  var interval=ConcurrencyLimits.Read("OFFLINE_SCAN_INTERVAL_SECONDS",30,5,3600);
  using var timer=new PeriodicTimer(TimeSpan.FromSeconds(interval));
  await Scan(stop);
  while(await timer.WaitForNextTickAsync(stop))await Scan(stop);
 }
 async Task Scan(CancellationToken stop){
  if(!await gate.WaitAsync(0,stop)){Observability.OfflineScanSkipped();return;}
  try{await db.CheckOffline(stop);}
  catch(OperationCanceledException) when(stop.IsCancellationRequested){throw;}
  catch(Exception ex){Observability.OfflineScanFailed();log.LogWarning(ex,"Offline scan failed");}
  finally{gate.Release();}
 }
 public override void Dispose(){gate.Dispose();base.Dispose();}
}
sealed class HomeWorker(Settings s, HomeSecurity db, Producer producer, ILogger<HomeWorker> log) : BackgroundService {
 protected override async Task ExecuteAsync(CancellationToken stop){
  using var consumer=new ConsumerBuilder<string,string>(new ConsumerConfig{BootstrapServers=s.Kafka,GroupId="homesentinel-home-workers",AutoOffsetReset=AutoOffsetReset.Earliest,EnableAutoCommit=false,EnableAutoOffsetStore=false}).Build();
  using var wake=stop.Register(()=>{try{consumer.Close();}catch(KafkaException){}});
  consumer.Subscribe("home-events");
  while(!stop.IsCancellationRequested)try {
   var message=consumer.Consume(TimeSpan.FromSeconds(1));
   if(message is null)continue;
   if(stop.IsCancellationRequested)break;
   ActivityContext.TryParse(message.Message.Headers?.LastOrDefault(h=>h.Key=="traceparent")?.GetValueBytes() is { } traceparent?System.Text.Encoding.UTF8.GetString(traceparent):null,message.Message.Headers?.LastOrDefault(h=>h.Key=="tracestate")?.GetValueBytes() is { } tracestate?System.Text.Encoding.UTF8.GetString(tracestate):null,out var parent);
   using var activity=Observability.Events.StartActivity("homesentinel.event.process",ActivityKind.Consumer,parent);
   activity?.SetTag("messaging.system","kafka");activity?.SetTag("messaging.destination.name","home-events");activity?.SetTag("messaging.operation.type","process");
   HomeEvent? e;
   try{e=JsonSerializer.Deserialize<HomeEvent>(message.Message.Value);if(!HomeSecurity.Valid(e) || !await db.HasCamera(e!.TenantId!,e.CameraId))throw new JsonException("Invalid home event");}
   catch(JsonException ex){log.LogWarning(ex,"Invalid home event; sending to dead-letter topic");await producer.SendHomeDeadLetter(message.Message.Value);Observability.Invalid();if(!stop.IsCancellationRequested)consumer.Commit(message);continue;}
   await db.Process(e!);
   if(!stop.IsCancellationRequested)consumer.Commit(message);
  }catch(OperationCanceledException) when(stop.IsCancellationRequested){break;}
   catch(KafkaException) when(stop.IsCancellationRequested){break;}
   catch(Exception ex){Observability.WorkerError();log.LogError(ex,"Home processing failed; retrying without committing");try{await Task.Delay(2000,stop);}catch(OperationCanceledException){break;}try{consumer.Unsubscribe();consumer.Subscribe("home-events");}catch(KafkaException) when(stop.IsCancellationRequested){break;}}
  try{consumer.Close();}catch(KafkaException){}
 }
}
