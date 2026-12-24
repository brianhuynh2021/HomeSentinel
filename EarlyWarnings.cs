using System.Text.Json;
using Npgsql;

record WarningView(int Level,string Title,List<SignalStep> Steps,int? NotifyLevel=null);
record ZoneWarning(string Zone,WarningView Warning);

// Only authenticated device reports enter this window. The dashboard simulator
// and Kafka replay never advance it. Use server time and keep repeated signals.
sealed class WarningWindow {
 public List<SignalStep> Steps {get;set;}=[];
 public DateTimeOffset Notified {get;set;}
 public int LastLevel {get;set;}
 static bool Enabled(string kind,HomeRule rule)=>kind switch {
  "vehicle_missing" or "vehicle_exited"=>rule.DepartureEnabled,
  "vehicle_shifted"=>rule.MotionEnabled,
  "person_near_vehicle"=>rule.PersonEnabled,
  "door_vibration" or "vehicle_movement"=>rule.SensorEnabled,
  "motion_detected" or "asset_motion" or "person_seen"=>rule.MotionEnabled,
  "person_lingering"=>rule.LingeringEnabled,
  "camera_moved" or "camera_obstructed" or "camera_lost"=>rule.OfflineEnabled,
  _=>false
 };
 public WarningView? Observe(string kind,DateTimeOffset now,HomeRule rule) {
  if(!Enabled(kind,rule))return null;
  Steps.Add(new(kind,now));
  var view=View(now,rule)!;
  Steps=view.Steps;
  if(view.Level==0 || (view.Level<=LastLevel && now-Notified<TimeSpan.FromSeconds(60)))return view;
  Notified=now;
  LastLevel=view.Level;
  return view with {NotifyLevel=view.Level};
 }
 public WarningView? View(DateTimeOffset now,HomeRule rule) {
  var recent=Steps.Where(x=>x.At>=now.AddMinutes(-2)&&x.At<=now&&Enabled(x.Type,rule)).TakeLast(32).ToList();
  if(recent.Count==0)return null;
  bool Has(string type)=>recent.Any(s=>s.Type==type);
  if(Has("vehicle_exited"))return new(3,"Xe ra ngoài vùng canh · Kiểm tra ngay",recent);
  var impacts=recent.Where(s=>s.Type is "door_vibration" or "vehicle_movement").ToArray();
  bool physical=impacts.Length>0, tamper=Has("camera_lost")||Has("camera_moved")||Has("camera_obstructed");
  bool visual=Has("asset_motion")||Has("person_seen")||Has("person_lingering")||Has("motion_detected");
  bool repeated=physical && impacts[^1].At-impacts[0].At>=TimeSpan.FromSeconds(25);
  if(tamper && physical)
   return new(3,"Camera bất thường cùng lúc có tác động · Kiểm tra ngay",recent);
  if(Has("camera_lost"))return new(2,"Laptop mất tín hiệu webcam · Kiểm tra máy",recent);
  if(tamper)return new(2,Has("camera_moved")?"Góc camera có thể đã thay đổi":"Hình tối đen kéo dài · Kiểm tra ống kính và ánh sáng",recent);
  if(physical&&visual){
   var firstVisual=recent.First(x=>x.Type is "asset_motion" or "motion_detected" or "person_seen" or "person_lingering");
   var title=firstVisual.At<impacts[0].At
    ?"Camera ghi nhận hoạt động trước khi cảm biến báo tác động"
    :"Cảm biến báo tác động, sau đó camera ghi nhận hoạt động";
   return new(2,title,recent);
  }
  var sightings=recent.Where(s=>s.Type=="person_seen").ToArray();
  if(Has("vehicle_shifted"))return new(2,"Vị trí xe trong ảnh thay đổi",recent);
  if(Has("vehicle_missing"))return new(2,"Mất dấu xe · Kiểm tra tầm nhìn",recent);
  if(Has("person_near_vehicle"))return new(2,"Có người gần xe",recent);
  if(sightings.Length>1 && sightings[^1].At-sightings[0].At>=TimeSpan.FromSeconds(30))
   return new(2,"Nhiều lần phát hiện người trong hai phút",recent);
  if(repeated)return new(2,"Nhiều đợt tác động trong hai phút",recent);
  if(physical)return new(1,impacts[^1].Type=="door_vibration"?"Cửa rung nhiều lần":"Xe có dấu hiệu dịch chuyển",recent);
  if(Has("asset_motion"))return new(1,"Chuyển động trong vùng tài sản",recent);
  if(Has("person_seen")||Has("person_lingering"))return new(1,"Camera ghi nhận người",recent);
  return new(0,"Chuyển động trong vùng quan sát",recent);
 }
}

sealed class EarlyWarnings(Database db,ILogger<EarlyWarnings> log) {
 public const string DevicePath="/api/guard/device/signal";
 public async Task Initialize() {
  await using var c=await db.Open();
  await using var tx=await c.BeginTransactionAsync();
  await using var q=new NpgsqlCommand("""
   SELECT pg_advisory_xact_lock(918284);
   CREATE TABLE IF NOT EXISTS guard_warning_windows(
    tenant_id text NOT NULL,camera_id text NOT NULL,state text NOT NULL DEFAULT '{}',updated_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY(tenant_id,camera_id),FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_home_cameras(tenant_id,camera_id) ON DELETE CASCADE);
   CREATE TABLE IF NOT EXISTS guard_subscriptions(
    id uuid PRIMARY KEY,tenant_id text NOT NULL,user_id text NOT NULL,version integer NOT NULL,
    endpoint text UNIQUE NOT NULL,p256dh text NOT NULL,auth text NOT NULL,created_at timestamptz NOT NULL DEFAULT now(),
    FOREIGN KEY(user_id,tenant_id) REFERENCES auth_memberships(user_id,tenant_id) ON DELETE CASCADE);
   CREATE INDEX IF NOT EXISTS guard_subs_home ON guard_subscriptions(tenant_id,user_id);
   CREATE TABLE IF NOT EXISTS guard_push_queue(
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,subscription uuid NOT NULL REFERENCES guard_subscriptions(id) ON DELETE CASCADE,
    level integer NOT NULL,created_at timestamptz NOT NULL DEFAULT now(),due timestamptz NOT NULL DEFAULT now(),attempts integer NOT NULL DEFAULT 0);
   CREATE INDEX IF NOT EXISTS guard_push_due ON guard_push_queue(due);
   CREATE OR REPLACE FUNCTION guard_offline_push() RETURNS trigger LANGUAGE plpgsql SET search_path FROM CURRENT AS $fn$
   BEGIN
    INSERT INTO guard_push_queue(subscription,level) SELECT id,4 FROM guard_subscriptions WHERE tenant_id=NEW.tenant_id;
    RETURN NEW;
   END;
   $fn$;
   CREATE OR REPLACE TRIGGER guard_offline_push_trigger AFTER INSERT ON tenant_home_alerts
    FOR EACH ROW WHEN (NEW.kind='device_offline') EXECUTE FUNCTION guard_offline_push();
   """,c,tx);
  await q.ExecuteNonQueryAsync();
  await tx.CommitAsync();
 }
 public async Task<List<ZoneWarning>> Current(string tenant,HomeRule rule){
  await using var c=await db.Open();
  await using var q=new NpgsqlCommand("""
   SELECT c.zone,w.state FROM guard_warning_windows w JOIN tenant_home_cameras c USING(tenant_id,camera_id)
   WHERE w.tenant_id=@tenant AND w.updated_at>=now()-interval '2 minutes' ORDER BY w.updated_at DESC
   """,c);
  q.Parameters.AddWithValue("tenant",tenant);
  var output=new List<ZoneWarning>();
  await using var r=await q.ExecuteReaderAsync();
  while(await r.ReadAsync()){
   var view=JsonSerializer.Deserialize<WarningWindow>(r.GetString(1))!.View(DateTimeOffset.UtcNow,rule);
   if(view!=null)output.Add(new(r.GetString(0),view));
  }
  return output.OrderByDescending(x=>x.Warning.Level).ToList();
 }
 // A failure here must not invite replay of a signal already accepted by the gateway.
 public async Task Accepted(GuardDeviceIdentity d,string kind){
  try {await Record(d,kind);}
  catch(NpgsqlException){log.LogWarning("Could not update live warning after gateway acceptance");}
 }
 public async Task Record(GuardDeviceIdentity d,string kind){
  await using var c=await db.Open();
  await using var tx=await c.BeginTransactionAsync();
  NpgsqlCommand Command(string sql){
   var cmd=new NpgsqlCommand(sql,c,tx);
   cmd.Parameters.AddWithValue("tenant",d.TenantId);
   cmd.Parameters.AddWithValue("camera",d.CameraId);
   return cmd;
  }
  // Serialize concurrent phones within one household/zone, including the first event.
  await using(var insert=Command("INSERT INTO guard_warning_windows(tenant_id,camera_id) VALUES(@tenant,@camera) ON CONFLICT DO NOTHING"))
   await insert.ExecuteNonQueryAsync();
  WarningWindow state;
  HomeRule rule;
  await using(var read=Command("""
    SELECT w.state,r.motion_enabled,r.sensor_enabled,r.lingering_enabled,r.offline_enabled,
           r.person_enabled,r.departure_enabled,r.start_hour,r.end_hour,r.minimum_seconds
    FROM guard_warning_windows w JOIN tenant_home_rules r USING(tenant_id)
    WHERE w.tenant_id=@tenant AND w.camera_id=@camera FOR UPDATE OF w
    """)){
   await using var r=await read.ExecuteReaderAsync();
   if(!await r.ReadAsync())return;
   state=JsonSerializer.Deserialize<WarningWindow>(r.GetString(0))!;
   rule=new(r.GetBoolean(5),false,r.GetBoolean(6),r.GetBoolean(4),r.GetInt32(7),r.GetInt32(8),r.GetInt32(9),r.GetBoolean(1),r.GetBoolean(2),r.GetBoolean(3));
  }
  var now=DateTimeOffset.UtcNow;
  if(kind=="person_near_vehicle" && !HomeRules.ShouldAlert(new("",d.CameraId,kind,now,10,null),rule))return;
  var view=state.Observe(kind,now,rule);
  if(view==null)return;
  await using(var update=Command("UPDATE guard_warning_windows SET state=@state,updated_at=clock_timestamp() WHERE tenant_id=@tenant AND camera_id=@camera")){
   update.Parameters.AddWithValue("state",JsonSerializer.Serialize(state));
   await update.ExecuteNonQueryAsync();
  }
  if(view.NotifyLevel is int level){
   // Asset and sensor events also have normal timeline entries from the worker.
   if(level>=2||kind=="person_seen"){
    await using var alert=Command("""
     INSERT INTO tenant_home_alerts(tenant_id,id,camera_id,title,detail,created_at,kind,bucket)
     VALUES(@tenant,@id,@camera,@title,@detail,@at,@kind,@bucket) ON CONFLICT DO NOTHING
     """);
    alert.Parameters.AddWithValue("id",Guid.NewGuid().ToString("N"));
    alert.Parameters.AddWithValue("title",view.Title);
    alert.Parameters.AddWithValue("detail",level>=2?"Kiểm tra khu vực và tình trạng camera.":"Kiểm tra khu vực qua điện thoại đã ghép.");
    alert.Parameters.AddWithValue("kind","warning_"+level);
    alert.Parameters.AddWithValue("at",now);
    alert.Parameters.AddWithValue("bucket",now.ToUnixTimeSeconds()/60);
    await alert.ExecuteNonQueryAsync();
   }
   await using var push=Command("""
    INSERT INTO guard_push_queue(subscription,level)
    SELECT id,@level FROM guard_subscriptions WHERE tenant_id=@tenant
    """);
   push.Parameters.AddWithValue("level",level);
   await push.ExecuteNonQueryAsync();
  }
  await tx.CommitAsync();
 }
}
