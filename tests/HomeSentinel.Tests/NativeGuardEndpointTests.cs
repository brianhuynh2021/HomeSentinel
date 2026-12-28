using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using Xunit;

public class NativeGuardEndpointTests {
 sealed class FakeMailer : IGuardMailer {
  public bool Ready=>true;
  public int Calls;
  public bool Fail;
  public DateTimeOffset? LastCapturedAt;
  public TaskCompletionSource? Gate;
  public async Task Send(IReadOnlyList<string> recipients,string reason,string camera,byte[]? jpeg,CancellationToken stop,DateTimeOffset? capturedAt=null) {
   LastCapturedAt=capturedAt;Interlocked.Increment(ref Calls);if(Gate is not null)await Gate.Task;
   if(Fail)throw new System.Net.Mail.SmtpException("Synthetic uncertain SMTP result");
  }
 }
 [DependencyFact] public async Task RepeatedUploadsAreScopedValidatedAndDoNotRepeatSmtp() {
  var schema="native_http_"+Guid.NewGuid().ToString("N");
  var baseConnection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(baseConnection);await admin.OpenAsync();
  await using(var q=new NpgsqlCommand($"CREATE SCHEMA {schema}",admin))await q.ExecuteNonQueryAsync();
  try {
   var connection=new NpgsqlConnectionStringBuilder(baseConnection){SearchPath=schema}.ConnectionString;
   var db=new Database(new Settings(connection,"unused"));
   await using(var c=await db.Open()) {await using var q=new NpgsqlCommand("CREATE TABLE auth_tenants(tenant_id text PRIMARY KEY); INSERT INTO auth_tenants VALUES ('a'),('b'); CREATE TABLE tenant_home_cameras(tenant_id text,camera_id text,PRIMARY KEY(tenant_id,camera_id)); INSERT INTO tenant_home_cameras VALUES ('a','front'),('b','front')",c);await q.ExecuteNonQueryAsync();}
   var settings=new GuardSettings(db);await settings.Initialize();await settings.Set("a",["synthetic@example.com"]);await settings.Set("b",["synthetic@example.com"]);
   var native=new NativeGuardStore(db);await native.Initialize();
   var token=(await settings.ProvisionDevice("a","front"))!;var other=(await settings.ProvisionDevice("b","front"))!;
   using var redis=await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
   var mail=new FakeMailer();var builder=WebApplication.CreateBuilder();builder.WebHost.UseTestServer();
   builder.Services.AddSingleton(settings);builder.Services.AddSingleton(native);builder.Services.AddSingleton<IGuardMailer>(mail);builder.Services.AddSingleton<IConnectionMultiplexer>(redis);
   await using var app=builder.Build();
   app.Use((ctx,next)=>{ctx.User=new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id","a"),new Claim(ClaimTypes.Role,"viewer")],"test"));return next();});
   app.MapGuardCamera();app.MapNativeGuard();await app.StartAsync();using var client=app.GetTestClient();
   var captured=DateTimeOffset.UtcNow.AddHours(-1);
   async Task<HttpResponseMessage> Photo(string auth,string id,byte[]? bytes=null,string camera="front",DateTimeOffset? capturedAt=null) {
    var req=new HttpRequestMessage(HttpMethod.Post,"/api/guard/device/photo?camera="+camera+"&reason=person");req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",auth);req.Headers.Add("X-Guard-Event-ID",id);req.Headers.Add("X-Guard-Captured-At",(capturedAt??captured).ToString("O"));req.Content=new ByteArrayContent(bytes??[0xff,0xd8,0xff,0xd9]);req.Content.Headers.ContentType=new MediaTypeHeaderValue("image/jpeg");return await client.SendAsync(req);
   }
   var id=Guid.NewGuid().ToString();mail.Gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
   var initial=Photo(token,id);
   for(var i=0;i<100&&Volatile.Read(ref mail.Calls)==0;i++)await Task.Delay(10);
   Assert.Equal(1,mail.Calls);Assert.Equal(captured,mail.LastCapturedAt);
   var concurrent=await Photo(token,id);Assert.Equal(HttpStatusCode.Accepted,concurrent.StatusCode);
   mail.Gate.SetResult();Assert.Equal(HttpStatusCode.OK,(await initial).StatusCode);mail.Gate=null;
   Assert.Equal(HttpStatusCode.OK,(await Photo(token,id)).StatusCode);Assert.Equal(1,mail.Calls);
   Assert.Equal(HttpStatusCode.Conflict,(await Photo(token,id,[0xff,0xd8,0,0xff,0xd9])).StatusCode);
   Assert.Equal(HttpStatusCode.Conflict,(await Photo(token,id,capturedAt:captured.AddSeconds(1))).StatusCode);
   Assert.Equal(HttpStatusCode.BadRequest,(await Photo(token,Guid.NewGuid().ToString(),capturedAt:DateTimeOffset.UtcNow.AddDays(-2))).StatusCode);
   Assert.Equal(HttpStatusCode.Forbidden,(await Photo(token,Guid.NewGuid().ToString(),camera:"back")).StatusCode);
   Assert.Equal(HttpStatusCode.RequestEntityTooLarge,(await Photo(token,Guid.NewGuid().ToString(),new byte[350001])).StatusCode);
   Assert.Equal(HttpStatusCode.BadRequest,(await Photo(token,"not-a-guid")).StatusCode);
   // A different household can use the same event ID without reading the first receipt.
   Assert.Equal(HttpStatusCode.OK,(await Photo(other,id)).StatusCode);Assert.Equal(2,mail.Calls);
   await redis.GetDatabase().KeyDeleteAsync(new RedisKey[]{GuardMailWindow.CameraKey("a","front","person"),GuardMailWindow.TenantKey("a","person"),"homesentinel:guard-mail:a:person"});
   mail.Fail=true;var unknown=Guid.NewGuid().ToString();
   var failed=await Photo(token,unknown);Assert.Equal(HttpStatusCode.OK,failed.StatusCode);
   Assert.Contains("unknown",await failed.Content.ReadAsStringAsync());
   Assert.Equal(HttpStatusCode.OK,(await Photo(token,unknown)).StatusCode);Assert.Equal(3,mail.Calls);
   Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsync("/api/guard/devices/front/pairing",null)).StatusCode);
   var heartbeat=new HttpRequestMessage(HttpMethod.Post,"/api/guard/device/heartbeat"){Content=JsonContent.Create(new NativeHeartbeat("watching",0,false,80))};heartbeat.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
   Assert.Equal(HttpStatusCode.OK,(await client.SendAsync(heartbeat)).StatusCode);
   await settings.RevokeDevice("a","front");Assert.Equal(HttpStatusCode.Unauthorized,(await Photo(token,id)).StatusCode);
   await app.StopAsync();
   await redis.GetDatabase().KeyDeleteAsync(new RedisKey[]{GuardMailWindow.CameraKey("a","front","person"),GuardMailWindow.CameraKey("b","front","person"),GuardMailWindow.TenantKey("a","person"),GuardMailWindow.TenantKey("b","person"),"homesentinel:guard-mail:a:person","homesentinel:guard-mail:b:person"});
  } finally {await using var q=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);await q.ExecuteNonQueryAsync();}
 }
}
