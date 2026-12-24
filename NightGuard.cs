using StackExchange.Redis;
using System.Security.Cryptography;
using System.Text;

record NightSensor(string CameraId,string Type);
record SignalStep(string Type,DateTimeOffset At);
record HomeInsight(string Zone,bool Priority,List<SignalStep> Sequence,string? Advice);

static class HomeInsights {
 // Bound the work to the household snapshot. Reviews can suggest a change but
 // never disable alerts. Use local time in Vietnam, as in HomeRules.
 static DateTime Local(DateTimeOffset at)=>at.ToOffset(TimeSpan.FromHours(7)).DateTime;
 static bool Night(DateTimeOffset at)=>Local(at).Hour is >=18 or <6;
 // Compare distinct dates rather than letting many reports from one noisy
 // evening dominate. No automatic changes to armed state or thresholds.
 static string? TimeAdvice(string zone, SignalStep step, IEnumerable<HomeIncident> history) {
  var current=Local(step.At);
  var days=history.Where(e=>e.Type==step.Type && e.Zone==zone && Local(e.OccurredAt).Date<current.Date)
     .GroupBy(e=>Local(e.OccurredAt).Date).ToArray();
  if(days.Length<5)return null;
  int samePeriod=days.Count(day=>day.Any(e=>Night(e.OccurredAt)==Night(step.At)));
  return samePeriod==0 ? $"Khác khung giờ thường gặp trong {days.Length} ngày có dữ liệu gần đây. Hãy kiểm tra." : null;
 }
 public static List<HomeInsight> Build(HomeRule rule,IEnumerable<HomeIncident> events,
                                      IEnumerable<HomeAlert> alerts,DateTimeOffset now) {
  bool Enabled(string type)=>type switch {
   "motion_detected" or "asset_motion"=>rule.MotionEnabled,
   "person_lingering"=>rule.LingeringEnabled,
   "vehicle_movement" or "door_vibration"=>rule.SensorEnabled,
   _=>false
  };
  var result=new List<HomeInsight>();
  var recent=events.Where(e=>Enabled(e.Type)&&e.OccurredAt<=now&&e.OccurredAt>=now.AddMinutes(-2));
  foreach(var group in recent.GroupBy(e=>e.Zone)){
   var steps=group.OrderBy(e=>e.OccurredAt).DistinctBy(e=>e.Type)
     .Select(e=>new SignalStep(e.Type,e.OccurredAt)).ToList();
   var mixed=steps.Any(s=>s.Type is "door_vibration" or "vehicle_movement")
          && steps.Any(s=>s.Type is "person_lingering" or "motion_detected" or "asset_motion");
   string? advice=null;
   foreach(var step in steps){
    var labels=alerts.Where(a=>a.Zone==group.Key&&a.Kind==step.Type&&a.CreatedAt<now.AddMinutes(-2)
       && Night(a.CreatedAt)==Night(step.At)&&a.Status is "false_alarm" or "normal" or "suspicious").ToList();
    if(labels.Count<3)continue;
    int noise=labels.Count(a=>a.Status=="false_alarm");
    if(noise*3>=labels.Count*2){
     var action=step.Type is "door_vibration" or "vehicle_movement"?"Cố định máy và đo lại độ rung.":"Thử thu hẹp vùng canh và kiểm tra ánh sáng.";
     advice=$"{noise}/{labels.Count} lần đánh giá cùng loại vào {(Night(step.At)?"ban đêm":"ban ngày")} là báo nhầm. {action}";
     break;
    }
    if(labels.Count(a=>a.Status=="suspicious")>=2)
     advice="Gia đình từng đánh dấu tín hiệu cùng loại đáng ngờ nhiều lần. Hãy kiểm tra khu vực này.";
    else if(labels.All(a=>a.Status=="normal"))
     advice="Những lần đánh giá cùng loại trước đây đều là bình thường. Vẫn cần kiểm tra lần này.";
   }
   advice??=steps.Select(s=>TimeAdvice(group.Key,s,events)).FirstOrDefault(t=>t!=null);
   result.Add(new(group.Key,mixed,steps,advice));
  }
  return result.OrderByDescending(i=>i.Priority).ThenByDescending(i=>i.Sequence.Last().At).ToList();
 }
}

// A pulse is an opaque hint for a camera which is already armed. No frames,
// coordinates or household history are exposed. Redis expiry prevents replay
// after a delayed Kafka delivery or a device reconnect.
sealed class NightBus(IConnectionMultiplexer redis) {
 readonly IDatabase db=redis.GetDatabase();
 static string Key(GuardDeviceIdentity d,string slot)=>
  "homesentinel:night:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(d.TenantId)))+":"+d.CameraId+":"+slot;
 public async Task Pulse(GuardDeviceIdentity zone,string slot) {
  try {
   await db.StringSetAsync(Key(zone,slot),Guid.NewGuid().ToString("N"),TimeSpan.FromSeconds(8),When.NotExists);
  } catch(RedisException) { Observability.QuotaUnavailable(); } // Do not retry an accepted event.
 }
 public async Task<string?> Read(GuardDeviceIdentity zone,bool native) {
  var sensor=await db.StringGetAsync(Key(zone,"sensor"));
  if(sensor.HasValue)return sensor.ToString();
  return (string?)await db.StringGetAsync(Key(zone,native?"camera":"laptop"));
 }
 public async Task Report(GuardDeviceIdentity zone,string state,bool sensor=false) {
  try {await db.StringSetAsync(Key(zone,sensor?"ready":"light"),state,TimeSpan.FromSeconds(85));}
  catch(RedisException){Observability.QuotaUnavailable();}
 }
 public async Task<Dictionary<string,string>> Health(string tenant) {
  string[] zones=["front","gate","back"];
  var keys=zones.Select(z=>Key(new(tenant,z),"light")).Concat(zones.Select(z=>Key(new(tenant,z),"ready")));
  var values=await db.StringGetAsync(keys.Select(k=>(RedisKey)k).ToArray());
  return zones.Concat(zones.Select(z=>z+"-sensor")).Zip(values).Where(p=>p.Second.HasValue)
    .ToDictionary(p=>p.First,p=>p.Second.ToString());
 }
}

static class NightEndpoints {
 public const string NativePath="/api/guard/device/night";
 public const string QuickPath="/api/guard/quick-camera/night";
 public static void MapNight(this WebApplication app) {
  app.MapPost("/api/guard/night/sensor",async (NightSensor input,HttpContext ctx,NightBus bus,IHttpClientFactory clients,EarlyWarnings live)=>{
   if(!IdentityEndpoints.CanWrite(ctx.User))return Results.StatusCode(403);
   if(input.Type is not ("door_vibration" or "vehicle_movement") || input.CameraId is not ("front" or "gate" or "back"))
    return Results.BadRequest();
   var tenant=ctx.User.FindFirst("tenant_id")!.Value;
   var e=new HomeEvent(Guid.NewGuid().ToString("N"),input.CameraId,input.Type,DateTimeOffset.UtcNow,0,null,tenant);
   var result=await GatewayProxy.Forward(clients,HttpMethod.Post,"events",e);
   if(result is IStatusCodeHttpResult {StatusCode:202}){
    var device=new GuardDeviceIdentity(tenant,e.CameraId);
    await bus.Pulse(device,"sensor");
    await live.Accepted(device,e.Type);
   }
   return result;
  });
  app.MapPost(EarlyWarnings.DevicePath,async (QuickSignal input,HttpContext ctx,GuardSettings settings,EarlyWarnings live,DistributedQuota quota,IHttpClientFactory clients)=>{
   bool vehicle=input.Type is "person_near_vehicle" or "vehicle_missing" or "vehicle_shifted" or "vehicle_exited";
   if(!vehicle && input.Type is not ("person_seen" or "camera_obstructed" or "camera_moved"))return Results.BadRequest();
   if(!(await quota.ConsumeCameraAsync(quota.ClientIp(ctx))).Allowed)return Results.StatusCode(429);
   var device=await settings.ResolveDevice(GuardCameraEndpoints.DeviceToken(ctx));
   if(device is null)return Results.Unauthorized();
   if(!(await quota.ConsumeTenantAsync(device.TenantId)).Allowed)return Results.StatusCode(429);
   await live.Record(device,input.Type);
   if(vehicle){
    var ev=new HomeEvent(Guid.NewGuid().ToString("N"),device.CameraId,input.Type,DateTimeOffset.UtcNow,
        input.Type=="person_near_vehicle"?10:0,null,device.TenantId);
    return await GatewayProxy.Forward(clients,HttpMethod.Post,"events",ev);
   }
   return Results.NoContent();
  });
  app.MapPost(QuickPath,async (HttpContext ctx,QuickCameraStore cameras,NightBus bus,DistributedQuota quota)=>{
   if(!(await quota.ConsumeNightAsync(quota.ClientIp(ctx))).Allowed)return Results.StatusCode(429);
   var device=await cameras.Resolve(QuickCameraEndpoints.Credential(ctx),true);
   return await Read(device,bus,quota,false);
  });
  app.MapGet(NativePath,async (HttpContext ctx,GuardSettings settings,NightBus bus,DistributedQuota quota)=>{
   if(!(await quota.ConsumeNightAsync(quota.ClientIp(ctx))).Allowed)return Results.StatusCode(429);
   var device=await settings.ResolveDevice(GuardCameraEndpoints.DeviceToken(ctx));
   return await Read(device,bus,quota,true);
  });
 }
 static async Task<IResult> Read(GuardDeviceIdentity? device,NightBus bus,DistributedQuota quota,bool native){
  if(device is null)return Results.Unauthorized();
  if(!(await quota.ConsumeTenantAsync(device.TenantId)).Allowed)return Results.StatusCode(429);
  return Results.Ok(new {pulse=await bus.Read(device,native)});
 }
}
