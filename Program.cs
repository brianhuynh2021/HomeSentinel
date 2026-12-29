using System.Text.Json;
using System.Security.Claims;
using System.Diagnostics;
using Confluent.Kafka;
using Npgsql;
using StackExchange.Redis;

if (args.Contains("--gateway")) { await GatewayApp.Run(args); return; }
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1_048_576);
Observability.ConfigureLogging(builder.Logging);
Observability.ConfigureTelemetry(builder.Services,args.Contains("--worker")?"homesentinel-worker":"homesentinel-api");
var rawDatabase=Environment.GetEnvironmentVariable("DATABASE_URL") ?? "Host=localhost;Port=5432;Database=homesentinel;Username=homesentinel;Password=homesentinel";
var poolSize=int.TryParse(Environment.GetEnvironmentVariable("DB_POOL_MAX"),out var configuredPool)?Math.Clamp(configuredPool,1,100):10;
var databaseBuilder=new NpgsqlConnectionStringBuilder(rawDatabase){MaxPoolSize=poolSize,Timeout=5,CommandTimeout=15};
var config = new Settings(
    databaseBuilder.ConnectionString,
    Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP") ?? "localhost:9092");
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<IdentityStore>();
builder.Services.AddSingleton<Producer>();
builder.Services.AddSingleton<HomeSecurity>();
builder.Services.AddSingleton<GuardSettings>();
builder.Services.AddSingleton<IGuardMailer,GuardMailer>();
builder.Services.AddSingleton<NativeGuardStore>();
builder.Services.AddSingleton<QuickCameraStore>();
builder.Services.AddSingleton<NightBus>();
if(!args.Contains("--worker")){
 builder.Services.AddSingleton<EarlyWarnings>();
 builder.Services.AddSingleton<EvidenceStore>();
 builder.Services.AddHostedService<EvidenceCleanup>();
 builder.Services.AddSingleton(PushConfig.Load());
 builder.Services.AddSingleton<PushStore>();
 builder.Services.AddHostedService<GuardPush>();
}
if (!args.Contains("--worker")) builder.Services.AddHostedService<NativeGuardMonitor>();
builder.Services.AddSingleton<VehicleEnrichmentStore>();
builder.Services.AddSingleton<IVehicleEnricher, SyntheticVehicleEnricher>();
var redisOptions=ConfigurationOptions.Parse(Environment.GetEnvironmentVariable("REDIS_URL")??"localhost:6379");redisOptions.AbortOnConnectFail=false;redisOptions.ConnectTimeout=3000;redisOptions.SyncTimeout=3000;redisOptions.AsyncTimeout=3000;
builder.Services.AddSingleton<IConnectionMultiplexer>(_=>ConnectionMultiplexer.Connect(redisOptions));
builder.Services.AddSingleton<DistributedQuota>();
builder.Services.AddHttpClient("gateway", client => { client.BaseAddress = new Uri(Environment.GetEnvironmentVariable("GATEWAY_URL") ?? "http://localhost:8081"); client.Timeout = TimeSpan.FromSeconds(8);client.DefaultRequestHeaders.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",GatewayInternalAuth.RequiredToken()); });
if (args.Contains("--worker")) { builder.Services.AddHostedService<HomeWorker>(); builder.Services.AddHostedService<HomeOfflineMonitor>(); builder.Services.AddHostedService<VehicleEnrichmentWorker>(); }
else { _ = PasswordHasherGate.Shared; _ = SmtpDeliveryGate.Shared; }
var app = builder.Build();
Observability.Configure(app);
app.Use(async (context,next) => {
 context.Response.Headers["X-Content-Type-Options"]="nosniff";
 context.Response.Headers["X-Frame-Options"]="DENY";
 context.Response.Headers["Referrer-Policy"]="no-referrer";
 context.Response.Headers["Permissions-Policy"]=context.Request.Path=="/camera.html" ? "camera=(self), microphone=(self), geolocation=()" : "camera=(self), microphone=(), geolocation=()";
 if(context.Request.Path.StartsWithSegments("/api/auth") || context.Request.Path.StartsWithSegments("/api/guard")){context.Response.Headers["Cache-Control"]="no-store";context.Response.Headers["Pragma"]="no-cache";}
 await next();
});
var demoUser=Environment.GetEnvironmentVariable("HOMESENTINEL_USER")??"demo";
var demoPassword=Environment.GetEnvironmentVariable("HOMESENTINEL_PASSWORD")??"local-demo-change-me";
var allowBasic=bool.TryParse(Environment.GetEnvironmentVariable("ALLOW_DEMO_BASIC_AUTH"),out var basicEnabled)&&basicEnabled;
var identities=args.Contains("--worker")?null:app.Services.GetRequiredService<IdentityStore>();
var distributedQuota=app.Services.GetRequiredService<DistributedQuota>();
app.Use(async (context,next) => {
 if((HttpMethods.IsPost(context.Request.Method) && (context.Request.Path==LiveCamera.DevicePath ||
    context.Request.Path==BrowserGuard.Photo || context.Request.Path==BrowserGuard.Stop)) ||
    (HttpMethods.IsPost(context.Request.Method) &&
    (context.Request.Path==EvidenceEndpoints.CameraPath || context.Request.Path==QuickCameraEndpoints.ClaimPath || context.Request.Path==QuickCameraEndpoints.SignalPath || context.Request.Path==EarlyWarnings.DevicePath || context.Request.Path==NightEndpoints.QuickPath)) ||
    (HttpMethods.IsGet(context.Request.Method) && context.Request.Path==NightEndpoints.NativePath)){
  try {await next();}
  catch(RedisException){Observability.QuotaUnavailable();context.Response.StatusCode=503;}
  catch(NpgsqlException){context.Response.StatusCode=503;}
  return;
 }
 if (!context.Request.Path.StartsWithSegments("/api") || context.Request.Path=="/api/health" || context.Request.Path=="/api/auth/login" || context.Request.Path=="/api/guard/device/status" || context.Request.Path=="/api/guard/device/photo" || context.Request.Path=="/api/guard/device/pair" || context.Request.Path=="/api/guard/device/heartbeat") { await next(); return; }
 var header=context.Request.Headers.Authorization.ToString();ClaimsPrincipal? principal=null;
 if(allowBasic && header.StartsWith("Basic ",StringComparison.Ordinal)) try {
  var pair=System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(header[6..])).Split(':',2);
  var userOk=pair.Length==2 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(pair[0]),System.Text.Encoding.UTF8.GetBytes(demoUser));
  var passOk=pair.Length==2 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(pair[1]),System.Text.Encoding.UTF8.GetBytes(demoPassword));
  if(userOk&&passOk) principal=new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim(ClaimTypes.NameIdentifier,"local-demo-owner"),new Claim(ClaimTypes.Name,demoUser),new Claim("tenant_id","local-demo"),new Claim(ClaimTypes.Role,"owner")},"Basic"));
 } catch { }
 var bearer=header.StartsWith("Bearer ",StringComparison.Ordinal);
 if(bearer)principal=identities?.ValidateToken(header[7..]);
 if(principal is null){context.Response.StatusCode=401;context.Response.Headers.WWWAuthenticate="Bearer";return;}
 context.User=principal;
 if(bearer){
  var userId=context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
  if(userId is null||!int.TryParse(context.User.FindFirst("auth_version")?.Value,out var version)){context.Response.StatusCode=401;return;}
  try {if(!await distributedQuota.IsAuthVersionCurrentAsync(userId,version)){context.Response.StatusCode=401;context.Response.Headers.WWWAuthenticate="Bearer";return;}}
  catch(RedisException){Observability.QuotaUnavailable();context.Response.StatusCode=503;context.Response.Headers.RetryAfter="2";await context.Response.WriteAsJsonAsync(new {message="Dịch vụ kiểm tra phiên đăng nhập tạm thời không khả dụng."});return;}
  catch(NpgsqlException){Observability.AuthVersionUnavailable();context.Response.StatusCode=503;context.Response.Headers.RetryAfter="2";await context.Response.WriteAsJsonAsync(new {message="Dịch vụ kiểm tra phiên đăng nhập tạm thời không khả dụng."});return;}
 }
 if(context.User.FindFirst("tenant_id")?.Value is not { } tenant){context.Response.StatusCode=403;return;}
 try {
  var quota=await distributedQuota.ConsumeTenantAsync(tenant);
  if(!quota.Allowed){Observability.RateLimited();context.Response.StatusCode=429;context.Response.Headers.RetryAfter=quota.RetryAfterSeconds.ToString();context.Response.Headers["X-RateLimit-Limit"]=quota.Limit.ToString();context.Response.Headers["X-RateLimit-Remaining"]="0";await context.Response.WriteAsJsonAsync(new {message="Đã vượt hạn mức request của household. Hãy thử lại sau."});return;}
  context.Response.Headers["X-RateLimit-Limit"]=quota.Limit.ToString();context.Response.Headers["X-RateLimit-Remaining"]=quota.Remaining.ToString();
 } catch(RedisException) {Observability.QuotaUnavailable();context.Response.StatusCode=503;context.Response.Headers.RetryAfter="2";await context.Response.WriteAsJsonAsync(new {message="Dịch vụ giới hạn request tạm thời không khả dụng."});return;}
 await next();
});

await app.Services.GetRequiredService<Database>().Initialize();
await app.Services.GetRequiredService<HomeSecurity>().Initialize();
if (identities is not null) await identities.Initialize();
if (!args.Contains("--worker")) {
 // Guard tables reference auth_tenants, which only the API initializes.
 await app.Services.GetRequiredService<GuardSettings>().Initialize();
 await app.Services.GetRequiredService<NativeGuardStore>().Initialize();
 await app.Services.GetRequiredService<EvidenceStore>().Initialize();
 EvidenceEndpoints.Map(app);
 await app.Services.GetRequiredService<QuickCameraStore>().Initialize();
 await app.Services.GetRequiredService<EarlyWarnings>().Initialize();
 GuardPush.Map(app);
 app.MapQuickCamera();
 app.MapNight();
 app.UseDefaultFiles(); app.UseStaticFiles();
 app.MapIdentity();
 app.MapHomeSecurity(); app.MapGatewayProxy(); app.MapVehicleEnrichment(); app.MapGuardCamera(); app.MapNativeGuard();
 BrowserGuard.Map(app);
 app.MapLiveCamera();
 app.MapGet("/api/health", async (Database db,IConnectionMultiplexer redis) => {
  try { await using var c = await db.Open(); } catch { return Results.Json(new {status="degraded",database="unavailable",quotaStore="unknown"},statusCode:503); }
  try { await redis.GetDatabase().PingAsync(); } catch { return Results.Json(new {status="degraded",database="connected",quotaStore="unavailable"},statusCode:503); }
  return Results.Ok(new {status="ok",database="connected",quotaStore="connected"});
 });
 app.MapGet("/api/events/{id}", async (string id,HttpContext ctx,Database db) => ctx.User.FindFirst("tenant_id")?.Value is { } tenant&&await db.EventStatus(tenant,id) is { } status ? Results.Ok(status) : Results.NotFound(new { message = "Event đang chờ xử lý hoặc không tồn tại." }));
}
await app.RunAsync();
record Settings(string Database, string Kafka);
record EventResult(string EventId, string Status, string? Error);
sealed class Producer : IDisposable {
 readonly IProducer<string,string> producer;
 public Producer(Settings s) => producer = new ProducerBuilder<string,string>(new ProducerConfig { BootstrapServers = s.Kafka, Acks = Acks.All, EnableIdempotence = true, MessageTimeoutMs = 10000 }).Build();
 public async Task SendHome(HomeEvent e) {
  using var activity=Observability.Events.StartActivity("homesentinel.event.publish",ActivityKind.Producer);
  activity?.SetTag("messaging.system","kafka");activity?.SetTag("messaging.destination.name","home-events");
  var headers=new Headers();if(activity is not null){headers.Add("traceparent",System.Text.Encoding.UTF8.GetBytes(activity.Id!));if(!string.IsNullOrEmpty(activity.TraceStateString))headers.Add("tracestate",System.Text.Encoding.UTF8.GetBytes(activity.TraceStateString));}
  await producer.ProduceAsync("home-events",new Message<string,string> { Key = HomeSecurity.PartitionKey(e.TenantId!,e.CameraId), Value = JsonSerializer.Serialize(e),Headers=headers });
 }
 public Task SendHomeDeadLetter(string value) => producer.ProduceAsync("home-events-dead-letter", new Message<string,string> { Key = "invalid", Value = value });
 public void Dispose() => producer.Dispose();
}

sealed class Database(Settings settings) {
 public async Task<NpgsqlConnection> Open() { var c=new NpgsqlConnection(settings.Database); await c.OpenAsync(); return c; }
 public async Task Initialize() { for(var i=0;;i++) try { await using var c=await Open(); await using var tx=await c.BeginTransactionAsync(); await using var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918273)",c,tx); await l.ExecuteNonQueryAsync(); await using var cmd=new NpgsqlCommand("CREATE TABLE IF NOT EXISTS processed_events(event_id text primary key, status text not null, error text, processed_at timestamptz not null default now())",c,tx); await cmd.ExecuteNonQueryAsync(); await tx.CommitAsync(); return; } catch when(i<30) { await Task.Delay(2000); } }
 public async Task<EventResult?> EventStatus(string tenant,string id) { await using var c=await Open();await using var cmd=new NpgsqlCommand("SELECT event_id,status,error FROM tenant_processed_events WHERE tenant_id=@tenant AND event_id=@id",c);cmd.Parameters.AddWithValue("tenant",tenant);cmd.Parameters.AddWithValue("id",id);await using var r=await cmd.ExecuteReaderAsync();return await r.ReadAsync()?new(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2)):null; }
 public async Task<int?> TokenVersion(string userId) { await using var c=await Open();await using var q=new NpgsqlCommand("SELECT token_version FROM auth_users WHERE user_id=@id AND NOT disabled",c);q.Parameters.AddWithValue("id",userId);var value=await q.ExecuteScalarAsync();return value is null or DBNull?null:Convert.ToInt32(value); }
}
