using Npgsql;
using Xunit;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

public class EarlyWarningTests {
 [Fact] public void MultiplePersonSightingsEscalateAfterSeparatedReportsOnly() {
  var t=DateTimeOffset.UtcNow;
  var rule=new HomeRule(true,true,true,true,0,0,1);
  var window=new WarningWindow();
  Assert.Equal(1,window.Observe("person_seen",t,rule)!.Level);
  Assert.Equal(1,window.Observe("person_seen",t.AddSeconds(4),rule)!.Level);
  Assert.Equal(2,window.Observe("person_seen",t.AddSeconds(35),rule)!.NotifyLevel);
  Assert.Equal(1,window.Observe("person_seen",t.AddMinutes(4),rule)!.Level);
 }
 [Fact] public void EscalationUsesFreshEnabledSignalsAndPreservesRepeatedVisits() {
  var t=DateTimeOffset.UtcNow;
  var state=new WarningWindow();
  var rule=new HomeRule(true,true,true,true,0,0,1);
  Assert.Null(state.Observe("motion_detected",t,rule)?.NotifyLevel);
  Assert.Equal(1,state.Observe("asset_motion",t.AddSeconds(3),rule)?.NotifyLevel);
  Assert.Null(state.Observe("asset_motion",t.AddSeconds(4),rule)?.NotifyLevel);
  var urgent=state.Observe("door_vibration",t.AddSeconds(6),rule)!;
  Assert.Equal(2,urgent.NotifyLevel);
  Assert.Equal(4,urgent.Steps.Count);
  Assert.Contains("trước khi",urgent.Title);
  Assert.Equal(3,state.Observe("camera_moved",t.AddSeconds(7),rule)?.NotifyLevel);
  Assert.Null(state.Observe("camera_moved",t.AddSeconds(8),rule)?.NotifyLevel);
  Assert.Null(state.View(t.AddMinutes(4),rule));
  Assert.Equal(1,state.Observe("door_vibration",t.AddMinutes(5),rule)?.NotifyLevel);
  Assert.Null(state.Observe("asset_motion",t.AddMinutes(5),rule with {MotionEnabled=false}));
  Assert.Null(state.View(t.AddMinutes(5),rule with {SensorEnabled=false}));
  Assert.Null(state.Observe("unknown_vehicle",t.AddMinutes(5),rule));
 }
 [Fact] public void RepeatedImpactsAndObstructionAreActionableWithoutVideo() {
  var rule=new HomeRule(true,true,true,true,0,0,1);
  var t=DateTimeOffset.UtcNow;
  var state=new WarningWindow();
  Assert.Equal(1,state.Observe("vehicle_movement",t,rule)?.NotifyLevel);
  Assert.Null(state.Observe("vehicle_movement",t.AddSeconds(1),rule)?.NotifyLevel);
  Assert.Equal(2,state.Observe("vehicle_movement",t.AddSeconds(32),rule)?.NotifyLevel);
  Assert.Equal(2,new WarningWindow().Observe("camera_obstructed",t,rule)?.NotifyLevel);
  Assert.Contains("webcam",new WarningWindow().Observe("camera_lost",t,rule)!.Title);
  Assert.Equal(1,new WarningWindow().Observe("person_seen",t,rule)?.NotifyLevel);
 }
 static (BrowserPush Sub,PushConfig Config) Fixture(){
  using var k=ECDsa.Create(ECCurve.NamedCurves.nistP256);
  var p=k.ExportParameters(true);
  var pub=WebEncoders.Base64UrlEncode(new byte[]{4}.Concat(p.Q.X!).Concat(p.Q.Y!).ToArray());
  var keys=new BrowserKeys(pub,WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16)));
  return (new("https://fcm.googleapis.com/fcm/send/synthetic",keys),new("mailto:demo@example.org",pub,WebEncoders.Base64UrlEncode(p.D!)));
 }
 [Theory]
 [InlineData("http://fcm.googleapis.com/fcm/send/test")]
 [InlineData("https://fcm.googleapis.com@localhost/fcm/send/test")]
 [InlineData("https://web.push.apple.com.fake.org/abc")]
 [InlineData("https://127.0.0.1/")]
 [InlineData("https://fcm.googleapis.com:4444/fcm/send/test")]
 [InlineData("https://fcm.googleapis.com/fcm/send/../admin")]
 public void RejectsUntrustedEndpoints(string endpoint)=>Assert.False(PushStore.Allowed(endpoint));
 sealed class Capture:HttpMessageHandler {
  public bool Encrypted,Authorized;
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){
   var bytes=await request.Content!.ReadAsByteArrayAsync(ct);
   Encrypted=request.Content.Headers.ContentEncoding.Contains("aes128gcm")&&bytes.Length>90 &&
    !System.Text.Encoding.UTF8.GetString(bytes).Contains("level");
   Authorized=request.Headers.Authorization?.Scheme=="vapid"&&request.Headers.Contains("TTL");
   return new(System.Net.HttpStatusCode.Created);
  }
 }
 [Fact] public async Task DeliveryEncryptsThePayloadAndUsesVapid(){
  var (sub,keys)=Fixture();
  Assert.True(PushStore.Valid(sub));
  Assert.False(PushStore.Valid(sub with {Keys=null}));
  var fake=new Capture();
  using var client=new HttpClient(fake);
  var result=await GuardPush.Deliver(new(1,Guid.NewGuid(),sub,2,1),keys,client,default);
  Assert.Equal(System.Net.HttpStatusCode.Accepted,result);
  Assert.True(fake.Encrypted);
  Assert.True(fake.Authorized);
 }
 [DependencyFact] public async Task ParallelPhonesStayScopedAndRevocationCancelsDelivery(){
  var schema="early_"+Guid.NewGuid().ToString("N");
  var cs=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(cs);await admin.OpenAsync();
  await using(var create=new NpgsqlCommand($"CREATE SCHEMA {schema}",admin))await create.ExecuteNonQueryAsync();
  try{
   var db=new Database(new Settings(new NpgsqlConnectionStringBuilder(cs){SearchPath=schema}.ConnectionString,"unused"));
   await db.Initialize();
   var home=new HomeSecurity(db);
   await home.Initialize();
   await home.ProvisionTenant("other");
   await using var c=await db.Open();
   await using(var q=new NpgsqlCommand("""
    CREATE TABLE auth_users(user_id text PRIMARY KEY,token_version int,disabled boolean);
    CREATE TABLE auth_memberships(user_id text,tenant_id text,PRIMARY KEY(user_id,tenant_id));
    INSERT INTO auth_users VALUES ('a',1,false),('b',1,false);
    INSERT INTO auth_memberships VALUES ('a','local-demo'),('b','other');
    """,c))await q.ExecuteNonQueryAsync();
   var live=new EarlyWarnings(db,Microsoft.Extensions.Logging.Abstractions.NullLogger<EarlyWarnings>.Instance);
   await live.Initialize();await live.Initialize();
   var push=new PushStore(db);
   var (sub,_)=Fixture();
   Assert.True(await push.Change("local-demo","a",1,sub,"add"));
   Assert.False(await push.Change("other","b",1,sub,"add"));
   Assert.False(await push.Change("other","b",1,sub,"remove"));
   Assert.True(await push.Change("local-demo","a",1,sub,"status"));
   var d=new GuardDeviceIdentity("local-demo","front");
   await live.Record(new("other","front"),"door_vibration");
   await live.Record(new("local-demo","back"),"motion_detected");
   Assert.Empty(await push.Claim());
   await live.Record(d,"asset_motion");
   await Task.WhenAll(Enumerable.Range(1,5).Select(_=>live.Record(d,"door_vibration")));
   var windows=await live.Current("local-demo",(await home.Snapshot("local-demo")).Rule);
   Assert.Equal(2,windows.Count);
   Assert.Equal(2,windows[0].Warning.Level);
   Assert.Equal(6,windows[0].Warning.Steps.Count);
   Assert.Single((await home.Snapshot("local-demo")).Alerts,a=>a.Kind=="warning_2");
   var jobs=(await Task.WhenAll(push.Claim(),push.Claim())).SelectMany(x=>x).ToArray();
   Assert.Equal(new[]{1,2},jobs.Select(j=>j.Level).OrderBy(n=>n));
   foreach(var job in jobs)await push.Finish(job,System.Net.HttpStatusCode.Accepted);
   await using(var insert=new NpgsqlCommand("""
    INSERT INTO tenant_home_alerts(tenant_id,id,camera_id,title,detail,created_at,kind,bucket)
    VALUES('local-demo','native-offline','back','offline','offline',now(),'device_offline',88)
    """,c))await insert.ExecuteNonQueryAsync();
   var missing=Assert.Single(await push.Claim());
   Assert.Equal(4,missing.Level);
   await push.Finish(missing,System.Net.HttpStatusCode.TooManyRequests);
   Assert.Empty(await push.Claim());
   await live.Record(d,"camera_moved");
   Assert.Equal(3,Assert.Single(await push.Claim()).Level);
   await using(var revoke=new NpgsqlCommand("UPDATE auth_users SET token_version=2 WHERE user_id='a'",c))await revoke.ExecuteNonQueryAsync();
   await live.Record(new("local-demo","gate"),"camera_obstructed");
   Assert.Empty(await push.Claim());
   Assert.True(await push.Change("local-demo","a",2,sub,"remove"));
   await using var count=new NpgsqlCommand("SELECT count(*) FROM guard_push_queue",c);
   Assert.Equal(0L,await count.ExecuteScalarAsync());
  }finally{await using var drop=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);await drop.ExecuteNonQueryAsync();}
 }
}
