using Npgsql;
using Xunit;

public class NativeGuardTests {
 [Fact] public void HeartbeatRejectsInventedOrInconsistentStates() {
  Assert.False(NativeHeartbeat.Valid(new("waiting",null,false,null,60)));
  Assert.False(NativeHeartbeat.Valid(new("waiting",null,false,50,-1)));
  Assert.False(NativeHeartbeat.Valid(new("stopped",null,false,50,60)));
  Assert.True(NativeHeartbeat.Valid(new("waiting",null,false,50)));
  Assert.False(NativeHeartbeat.Valid(new("waiting",0,false,50)));
  Assert.False(NativeHeartbeat.Valid(new("waiting",null,true,50)));
  Assert.True(NativeHeartbeat.Valid(new("watching", 2, true, 50)));
  Assert.True(NativeHeartbeat.Valid(new("stopped", null, false, null)));
  Assert.False(NativeHeartbeat.Valid(new("watching", null, false, 50)));
  Assert.False(NativeHeartbeat.Valid(new("watching", -1, false, 50)));
  Assert.False(NativeHeartbeat.Valid(new("stopped", null, true, 50)));
  Assert.False(NativeHeartbeat.Valid(new("invented", 0, false, 50)));
  Assert.False(NativeHeartbeat.Valid(new("watching", 0, false, 101)));
 }

 [DependencyFact] public async Task PairingIsSingleUseScopedAndRevocableAndReceiptsPreventReplay() {
  var schema="native_guard_"+Guid.NewGuid().ToString("N");
  var connection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(connection);await admin.OpenAsync();
  await using(var q=new NpgsqlCommand($"CREATE SCHEMA {schema}",admin))await q.ExecuteNonQueryAsync();
  try {
   var scoped=new NpgsqlConnectionStringBuilder(connection){SearchPath=schema}.ConnectionString;
   await using(var c=new NpgsqlConnection(scoped)) {
    await c.OpenAsync();
    await using var q=new NpgsqlCommand("CREATE TABLE auth_tenants(tenant_id text PRIMARY KEY); INSERT INTO auth_tenants VALUES ('a'),('b'); CREATE TABLE tenant_home_cameras(tenant_id text,camera_id text,PRIMARY KEY(tenant_id,camera_id)); INSERT INTO tenant_home_cameras VALUES ('a','front'),('a','back'),('b','front'); CREATE TABLE tenant_home_rules(tenant_id text PRIMARY KEY,offline_enabled boolean); INSERT INTO tenant_home_rules VALUES ('a',true),('b',true); CREATE TABLE tenant_home_alerts(tenant_id text,id text,camera_id text,title text,detail text,created_at timestamptz,kind text,bucket bigint,PRIMARY KEY(tenant_id,id),UNIQUE(tenant_id,camera_id,kind,bucket));",c);await q.ExecuteNonQueryAsync();
   }
   var db=new Database(new Settings(scoped,"unused"));var guards=new GuardSettings(db);await guards.Initialize();
   var store=new NativeGuardStore(db);await store.Initialize();
   var pair=await store.CreatePairing("a","front");Assert.NotNull(pair);
   var superseded=pair!;pair=await store.CreatePairing("a","front");
   Assert.Null(await store.Claim(superseded.Code,new string('s',43)));
   var claims=await Task.WhenAll(Enumerable.Range(0,8).Select(i=>store.Claim(pair!.Code,new string((char)('A'+i),43))));
   Assert.Single(claims,x=>x is not null);
   Assert.Equal(new GuardDeviceIdentity("a","front"),claims.Single(x=>x is not null));
   Assert.Null(await store.Claim(pair!.Code,new string('z',43)));
   var expired=await store.CreatePairing("b","front");
   await using(var c=await db.Open()) {await using var q=new NpgsqlCommand("UPDATE guard_pairings SET expires_at=now()-interval '1 second' WHERE tenant_id='b'",c);await q.ExecuteNonQueryAsync();}
   Assert.Null(await store.Claim(expired!.Code,new string('x',43)));
   var device=new GuardDeviceIdentity("a","front");
   await store.Heartbeat(device,new("watching",1,true,42));
   Assert.Equal("watching",Assert.Single(await store.Devices("a")).State);
   Assert.Empty(await store.Devices("b"));
   await using(var c=await db.Open()) {await using var q=new NpgsqlCommand("UPDATE guard_device_live SET last_seen=now()-interval '2 minutes',last_frame=now()-interval '2 minutes'",c);await q.ExecuteNonQueryAsync();}
   Assert.False(Assert.Single(await store.Devices("a")).Online);
   await Task.WhenAll(store.Sweep(),store.Sweep());
   await using(var c=await db.Open()) {await using var q=new NpgsqlCommand("SELECT count(*) FROM tenant_home_alerts WHERE tenant_id='a'",c);Assert.Equal(1L,await q.ExecuteScalarAsync());}
   await store.Heartbeat(device,new("stopped",null,false,42));await store.Sweep();
   await using(var c=await db.Open()) {await using var q=new NpgsqlCommand("SELECT count(*) FROM tenant_home_alerts WHERE tenant_id='a'",c);Assert.Equal(1L,await q.ExecuteScalarAsync());}

   await store.Heartbeat(device,new("waiting",null,false,41,95));
   var standby=Assert.Single(await store.Devices("a"));
   Assert.True(standby.Online);
   Assert.Null(standby.LastFrame);
   Assert.Equal(95,standby.ReserveMinutes);
   await store.Sweep();
   await using(var c=await db.Open()) {
    await using var count=new NpgsqlCommand("SELECT count(*) FROM tenant_home_alerts WHERE tenant_id='a'",c);
    Assert.Equal(1L,await count.ExecuteScalarAsync());
    await using var age=new NpgsqlCommand("UPDATE guard_device_live SET last_seen=now()-interval '3 minutes'",c);
    await age.ExecuteNonQueryAsync();
    Assert.False(Assert.Single(await store.Devices("a")).Online);
    await Task.WhenAll(store.Sweep(),store.Sweep());
    Assert.Equal(2L,await count.ExecuteScalarAsync());
   }
   var id=Guid.NewGuid().ToString();var digest=new byte[32];
   Assert.Null(await store.Reserve(device,id,digest));
   var replay=await store.Reserve(device,id,digest);Assert.Equal("sending",replay!.State);Assert.True(replay.SameContent);
   Assert.False((await store.Reserve(device,id,Enumerable.Repeat((byte)1,32).ToArray()))!.SameContent);
   await store.Complete(device,id,"sent");Assert.Equal("sent",(await store.Receipt(device,id,digest))!.State);
   Assert.Null(await store.Receipt(new("a","back"),id,digest));
   Assert.Null(await store.Receipt(new("b","front"),id,digest));
   var pending=await store.CreatePairing("a","front");
   await store.CancelPairing("a","front");await guards.RevokeDevice("a","front");
   Assert.Null(await store.Claim(pending!.Code,new string('r',43)));
   Assert.Empty(await store.Devices("a"));
  } finally {await using var q=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);await q.ExecuteNonQueryAsync();}
 }
}
