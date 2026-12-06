using Microsoft.Extensions.Configuration;
using Npgsql;
using StackExchange.Redis;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Xunit;

public class IdentityTests {
 [DependencyFact] public async Task MembershipChangesInvalidateTokensAndFailedProvisioningRollsBack() {
  var schema="identity_test_"+Guid.NewGuid().ToString("N");
  var baseConnection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(baseConnection);await admin.OpenAsync();
  await using(var create=new NpgsqlCommand($"CREATE SCHEMA {schema}",admin))await create.ExecuteNonQueryAsync();
  var options=ConfigurationOptions.Parse(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);options.AbortOnConnectFail=false;
  using var redis=await ConnectionMultiplexer.ConnectAsync(options);
  string? memberId=null;
  try {
   var connection=new NpgsqlConnectionStringBuilder(baseConnection){SearchPath=schema}.ConnectionString;
   var db=new Database(new Settings(connection,"unused"));var home=new HomeSecurity(db);
   var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>()).Build();
   var quota=new DistributedQuota(redis,config,db);var identity=new IdentityStore(db,home,quota);
   await db.Initialize();await home.Initialize();await identity.Initialize();
   var owner=await identity.Login(new LoginInput(Environment.GetEnvironmentVariable("HOMESENTINEL_USER")??"demo",Environment.GetEnvironmentVariable("HOMESENTINEL_PASSWORD")??"local-demo-change-me"));
   Assert.NotNull(owner);Assert.True(IdentityEndpoints.IsOwner(identity.ValidateToken(owner!.AccessToken)!));
   Assert.Null(identity.ValidateToken("invalid"));
   var parts=owner.AccessToken.Split('.');parts[2]=(parts[2][0]=='A'?"B":"A")+parts[2][1..];
   Assert.Null(identity.ValidateToken(string.Join('.',parts)));
   Assert.Null(await identity.Login(new LoginInput(owner.User.Username,"incorrect-password")));
   var tenant=await identity.CreateTenant(owner.User.UserId,"Second test home");Assert.NotNull(tenant);
   Assert.Equal(3,(await home.Snapshot(tenant!.Value.TenantId)).Cameras.Count);
   var name="member-"+Guid.NewGuid().ToString("N");const string password="Valid-test-password-123";const string next="Different-test-password-456";
   // A failed membership insert must roll back on the same connection. A second cleanup
   // connection deadlocks this one-slot pool until it times out and can race another insert.
   var singleConnection=new NpgsqlConnectionStringBuilder(connection){MaxPoolSize=1,Timeout=2}.ConnectionString;
   var singleDb=new Database(new Settings(singleConnection,"unused"));
   var singleIdentity=new IdentityStore(singleDb,new HomeSecurity(singleDb),new DistributedQuota(redis,config,singleDb));
   Assert.False(await singleIdentity.CreateMember(name,password,"missing-tenant","member"));
   Assert.True(await identity.CreateMember(name,password,"local-demo","member"));
   Assert.False(await identity.CreateMember(name,password,"local-demo","member"));
   Assert.Null(await identity.Login(new LoginInput("missing-"+Guid.NewGuid().ToString("N"),password)));
   var login=await identity.Login(new LoginInput(name,password));Assert.NotNull(login);memberId=login!.User.UserId;
   Assert.True(IdentityEndpoints.CanWrite(identity.ValidateToken(login.AccessToken)!));
   await quota.PrimeAuthVersionAsync(memberId,login.User.AuthVersion);
   Assert.True(await quota.IsAuthVersionCurrentAsync(memberId,login.User.AuthVersion));
   Assert.False(await identity.ChangePassword(memberId,"wrong",next));
   Assert.True(await identity.ChangePassword(memberId,password,next));
   Assert.False(await quota.IsAuthVersionCurrentAsync(memberId,login.User.AuthVersion));
   Assert.Null(await identity.Login(new LoginInput(name,password)));
   var updated=await identity.Login(new LoginInput(name,next));Assert.NotNull(updated);
   Assert.True(await quota.IsAuthVersionCurrentAsync(memberId,updated!.User.AuthVersion));
   Assert.True(await identity.SetRole(name,"local-demo","viewer"));
   Assert.False(await quota.IsAuthVersionCurrentAsync(memberId,updated.User.AuthVersion));
   var viewer=await identity.Login(new LoginInput(name,next));Assert.NotNull(viewer);
   var principal=identity.ValidateToken(viewer!.AccessToken)!;
   Assert.Equal("viewer",principal.FindFirst(ClaimTypes.Role)!.Value);Assert.False(IdentityEndpoints.CanWrite(principal));
   Assert.True(await identity.RevokeMembership(name,"local-demo"));
   Assert.False(await quota.IsAuthVersionCurrentAsync(memberId,viewer.User.AuthVersion));
   Assert.Null(await identity.Login(new LoginInput(name,next)));
  } finally {
   if(memberId is not null){var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(memberId))).ToLowerInvariant();await redis.GetDatabase().KeyDeleteAsync("homesentinel:auth-version:v1:"+hash);}
   await using var drop=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);await drop.ExecuteNonQueryAsync();
  }
 }
}
