using Npgsql;
using Xunit;

public class HomeStoreTests {
 [DependencyFact] public async Task RulesTimelineReviewAndOfflineAlertsStayTenantScoped() {
  var schema="home_test_"+Guid.NewGuid().ToString("N");var baseConnection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(baseConnection);await admin.OpenAsync();
  await using(var create=new NpgsqlCommand($"CREATE SCHEMA {schema}",admin))await create.ExecuteNonQueryAsync();
  try {
   var connection=new NpgsqlConnectionStringBuilder(baseConnection){SearchPath=schema}.ConnectionString;
   var db=new Database(new Settings(connection,"unused"));var home=new HomeSecurity(db);
   await db.Initialize();await home.Initialize();
   await using(var indexCheck=new NpgsqlCommand("SELECT count(*)=2 FROM pg_indexes WHERE schemaname=@schema AND indexname IN ('tenant_home_cameras_last_seen','tenant_home_heartbeats_retention')",admin)){indexCheck.Parameters.AddWithValue("schema",schema);Assert.True((bool)(await indexCheck.ExecuteScalarAsync())!);}
   await home.ProvisionTenant("second-home");
   var rule=new HomeRule(true,true,true,true,23,5,30,false);await home.UpdateRule("local-demo",rule);
   var when=new DateTimeOffset(2026,1,1,1,0,0,TimeSpan.FromHours(7));
   HomeEvent Person(string id,int duration)=>new(id,"front","person_near_vehicle",when,duration,null,"local-demo");
   await home.Process(Person("below-threshold",29));
   Assert.Empty((await home.Snapshot("local-demo")).Alerts);
   await home.Process(Person("first",30));await home.Process(Person("same-bucket",60));await home.Process(Person("first",30));
   var snapshot=await home.Snapshot("local-demo");Assert.Equal(rule,snapshot.Rule);Assert.Single(snapshot.Alerts);
   Assert.Equal(3,snapshot.Incidents.Count);
   Assert.Empty((await home.Snapshot("second-home")).Alerts);
   Assert.False(await home.Review("second-home",snapshot.Alerts[0].Id,"reviewed"));
   Assert.True(await home.Review("local-demo",snapshot.Alerts[0].Id,"reviewed"));
   Assert.Equal("reviewed",Assert.Single((await home.Snapshot("local-demo")).Alerts).Status);
   for(var i=0;i<22;i++)await home.Process(new HomeEvent($"motion-{i:D2}","gate","motion_detected",when.AddMinutes(i+1),0,null,"local-demo"));
   var first=await home.Incidents("local-demo","gate","motion_detected",null,null);
   Assert.Equal(20,first.Items.Count);Assert.NotNull(first.NextAt);Assert.NotNull(first.NextId);
   var next=await home.Incidents("local-demo","gate","motion_detected",first.NextAt,first.NextId);
   Assert.Equal(2,next.Items.Count);Assert.Null(next.NextAt);Assert.Empty(first.Items.Select(x=>x.EventId).Intersect(next.Items.Select(x=>x.EventId)));
   var since = when.AddMinutes(3);
   var filtered = await home.Incidents("local-demo", "gate", "motion_detected", null, null, since);
   Assert.Equal(since, filtered.Since);
   Assert.Equal(20, filtered.Items.Count);
   Assert.Equal(since, filtered.Items.Last().OccurredAt);
   Assert.Null(filtered.NextAt);
   var empty = await home.Incidents("second-home", null, null, null, null, since);
   Assert.Empty(empty.Items);
   Assert.Empty((await home.Incidents("second-home",null,null,null,null)).Items);
   await using(var c=new NpgsqlConnection(connection)){await c.OpenAsync();await using var update=new NpgsqlCommand("UPDATE tenant_home_cameras SET last_seen=now()-interval '6 minutes' WHERE tenant_id='local-demo' AND camera_id='front'",c);await update.ExecuteNonQueryAsync();}
   await home.Process(new HomeEvent("stale-heartbeat","front","heartbeat",when,0,null,"local-demo"));
   await using(var c=new NpgsqlConnection(connection)){await c.OpenAsync();await using var stale=new NpgsqlCommand("SELECT last_seen<now()-interval '5 minutes' FROM tenant_home_cameras WHERE tenant_id='local-demo' AND camera_id='front'",c);Assert.True((bool)(await stale.ExecuteScalarAsync())!);}
   await home.CheckOffline();await home.CheckOffline();
   var offline=(await home.Snapshot("local-demo")).Alerts.Where(x=>x.Title=="Camera mất kết nối").ToList();Assert.Single(offline);
   Assert.Empty((await home.Snapshot("second-home")).Alerts);
   // A door sensor at the camera location must not mask a stale camera.
   var before=(await home.Snapshot("local-demo")).Cameras.Single(x=>x.Id=="front").LastSeen;
   foreach(var type in new[]{"door_vibration","vehicle_movement"}) {
    var signal=Person(type,0) with {Type=type,OccurredAt=when.AddDays(1)};
    await home.Process(signal);await home.Process(signal with {EventId=type+"-again"});
    Assert.Equal(2,(await home.Incidents("local-demo","front",type,null,null)).Items.Count);
   }
   Assert.Equal(before,(await home.Snapshot("local-demo")).Cameras.Single(x=>x.Id=="front").LastSeen);
   await home.Process(Person("person",60) with {Type="person_lingering"});
   var signalAlerts=(await home.Snapshot("local-demo")).Alerts;
   Assert.Single(signalAlerts,a=>a.Title=="Cửa rung nhiều lần");
   Assert.Single(signalAlerts,a=>a.Title=="Cảm biến trên xe dịch chuyển");
   Assert.Single(signalAlerts,a=>a.Title=="Có người trong khung hình lâu");
   var disabled=rule with {SensorEnabled=false,LingeringEnabled=false};
   await home.UpdateRule("second-home",disabled);
   await home.Process(Person("test-disabled",60) with {Type="person_lingering",TenantId="second-home"});
   var other=await home.Snapshot("second-home");
   Assert.Equal(disabled,other.Rule);Assert.Empty(other.Alerts);Assert.Single(other.Incidents);
   var invalid=new HomeEvent("missing-camera","does-not-exist","heartbeat",when,0,null,"local-demo");
   await Assert.ThrowsAsync<PostgresException>(()=>home.Process(invalid));
   Assert.Null(await db.EventStatus("local-demo",invalid.EventId));
  } finally {await using var drop=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);await drop.ExecuteNonQueryAsync();}
 }
}
