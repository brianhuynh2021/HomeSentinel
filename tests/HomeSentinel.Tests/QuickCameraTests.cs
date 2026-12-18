using Npgsql;
using Xunit;

public class QuickCameraTests {
 [Fact] public void ClipTypeMustMatchPayload(){
  byte[] webm=[0x1a,0x45,0xdf,0xa3,0,0,0,0,0,0,0,0,0];
  Assert.True(EvidenceEndpoints.ValidClip(webm,"video/webm"));
  Assert.False(EvidenceEndpoints.ValidClip(webm,"video/mp4"));
  Assert.False(EvidenceEndpoints.ValidClip(webm,"text/html"));
  Assert.False(EvidenceEndpoints.ValidClip(webm,""));
  Assert.True(EvidenceEndpoints.ValidClip([],""));
  Assert.False(EvidenceEndpoints.ValidClip([],"video/webm"));
  Assert.True(EvidenceEndpoints.ValidClip("0000ftyp12345"u8,"video/mp4"));
 }
 [DependencyFact] public async Task CameraLinksAreSingleUseAndRestrictedToTheIssuingHousehold() {
  var schema="quick_"+Guid.NewGuid().ToString("N");
  var connection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(connection);await admin.OpenAsync();
  await using(var q=new NpgsqlCommand($"CREATE SCHEMA {schema}",admin))await q.ExecuteNonQueryAsync();
  try {
   var scoped=new NpgsqlConnectionStringBuilder(connection){SearchPath=schema}.ConnectionString;
   var db=new Database(new Settings(scoped,"unused"));
   await using var c=await db.Open();
   await using(var q=new NpgsqlCommand("""
    CREATE TABLE auth_users(user_id text PRIMARY KEY,token_version int,disabled boolean);
    CREATE TABLE auth_memberships(user_id text,tenant_id text,role text);
    CREATE TABLE tenant_home_cameras(tenant_id text,camera_id text,PRIMARY KEY(tenant_id,camera_id));
    INSERT INTO auth_users VALUES ('owner',1,false),('viewer',1,false);
    INSERT INTO auth_memberships VALUES ('owner','a','owner'),('viewer','a','viewer');
    INSERT INTO tenant_home_cameras VALUES ('a','front'),('b','front');
    """,c))await q.ExecuteNonQueryAsync();
   var store=new QuickCameraStore(db);
   await store.Initialize();await store.Initialize();
   Assert.Null(await store.Invite("b","front","owner",1));
   Assert.Null(await store.Invite("a","front","viewer",1));
   Assert.Null(await store.Invite("a","front","owner",0));
   var invite=await store.Invite("a","front","owner",1);
   Assert.NotNull(invite);
   Assert.Null(await store.Resolve(invite.Secret));
   var results=await Task.WhenAll(store.Claim(invite.Secret),store.Claim(invite.Secret));
   var grant=Assert.Single(results,r=>r!=null)!;
   Assert.Null(await store.Claim(grant.Secret));
   Assert.Null(await store.Resolve(grant.Secret,requireEvidence:true));
   Assert.Null(await store.Resolve(grant.Secret,true));
   await store.Revoke("b","front");
   var scope=await store.Resolve(grant.Secret);
   Assert.NotNull(scope);
   Assert.Equal("a",scope.TenantId);
   Assert.Equal("front",scope.CameraId);
   var code=await store.Invite("a","front","owner",1,evidence:true,laptop:true);
   Assert.Null(await store.Claim(code!.Secret));
   Assert.Null(await store.Claim(code.Secret,sensor:true));
   var laptop=await store.Claim(code.Secret,laptop:true);
   Assert.Null(await store.Claim(code.Secret,laptop:true));
   Assert.False(laptop!.Evidence);
   Assert.Null(await store.Resolve(laptop.Secret));
   Assert.Null(await store.Resolve(laptop.Secret,sensor:true));
   Assert.Null(await store.Resolve(grant.Secret,laptop:true));
   Assert.Equal(scope,await store.Resolve(laptop.Secret,laptop:true));
   await store.Revoke("a","front",laptop:true);
   Assert.Null(await store.Resolve(laptop.Secret,laptop:true));
   Assert.NotNull(await store.Resolve(grant.Secret));
   var sensorCode=await store.Invite("a","front","owner",1,sensor:true);
   Assert.Null(await store.Claim(sensorCode!.Secret));
   var sensor=await store.Claim(sensorCode.Secret,true);
   Assert.Null(await store.Resolve(sensor!.Secret));
   Assert.Null(await store.Resolve(grant.Secret,sensor:true));
   Assert.NotNull(await store.Resolve(sensor.Secret,sensor:true));
   await store.Revoke("a","front",true);
   Assert.Null(await store.Resolve(sensor.Secret,sensor:true));
   var expired=await store.Invite("a","front","owner",1);
   await using(var q=new NpgsqlCommand("UPDATE quick_cameras SET invite_until=now()-interval '1 minute'",c))await q.ExecuteNonQueryAsync();
   Assert.Null(await store.Claim(expired!.Secret));
   Assert.NotNull(await store.Resolve(grant.Secret));
   var replace=await store.Invite("a","front","owner",1,true,evidence:true);
   var newer=await store.Claim(replace!.Secret);
   Assert.Null(await store.Resolve(grant.Secret));
   Assert.True(newer!.Evidence);
   Assert.NotNull(await store.Resolve(newer.Secret,requireEvidence:true));
   Assert.NotNull(await store.Resolve(newer!.Secret,true));
   var archive=new EvidenceStore(db);
   await archive.Initialize();
   var device=new GuardDeviceIdentity("a","front");
   await Task.WhenAll(Enumerable.Range(0,15).Select(_=>archive.Save(device,"motion_detected",[255,216,255,217],[],null)));
   var rows=await archive.List("a");
   Assert.Equal(12,rows.Count);
   var id=rows.First().Id;
   Assert.Empty(await archive.List("b"));
   Assert.Null(await archive.Read("b",id,false));
   Assert.False(await archive.Remove("b",id));
   Assert.NotNull(await archive.Read("a",id,false));
   Assert.Null(await archive.Read("a",id,true));
   Assert.True(await archive.Remove("a",id));
   await using(var age=new NpgsqlCommand("UPDATE guard_evidence SET created_at=now()-interval '25 hours'",c))await age.ExecuteNonQueryAsync();
   Assert.Empty(await archive.List("a"));
   Assert.Null(await archive.Read("a",rows.Last().Id,false));
   Assert.NotNull(await store.Resolve(newer!.Secret));
   await store.Revoke("a","front");
   Assert.Null(await store.Resolve(newer.Secret));
   var last=await store.Invite("a","front","owner",1);
   var final=await store.Claim(last!.Secret);
   await using(var q=new NpgsqlCommand("UPDATE auth_users SET token_version=2",c))await q.ExecuteNonQueryAsync();
   Assert.Null(await store.Resolve(final!.Secret));
  } finally {
   await using var drop=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);
   await drop.ExecuteNonQueryAsync();
  }
 }
}
