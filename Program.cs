using System.Text.Json;
using System.Security.Claims;
using Confluent.Kafka;
using Npgsql;
using System.Threading.RateLimiting;

if (args.Contains("--gateway")) { await GatewayApp.Run(args); return; }
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRateLimiter(options => {
 options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
 options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context => RateLimitPartition.GetFixedWindowLimiter(
  partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
  factory: _ => new FixedWindowRateLimiterOptions { PermitLimit = int.TryParse(Environment.GetEnvironmentVariable("API_REQUESTS_PER_MINUTE"), out var limit) ? Math.Clamp(limit, 30, 10000) : 600, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
 options.AddPolicy("auth-login", context => RateLimitPartition.GetFixedWindowLimiter(
  partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
  factory: _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true }));
});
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
builder.Services.AddHttpClient("gateway", client => { client.BaseAddress = new Uri(Environment.GetEnvironmentVariable("GATEWAY_URL") ?? "http://localhost:8081"); client.Timeout = TimeSpan.FromSeconds(8); });
if (args.Contains("--worker")) builder.Services.AddHostedService<HomeWorker>();
var app = builder.Build();
Observability.Configure(app);
app.Use(async (context,next) => {
 context.Response.Headers["X-Content-Type-Options"]="nosniff";
 context.Response.Headers["X-Frame-Options"]="DENY";
 context.Response.Headers["Referrer-Policy"]="no-referrer";
 context.Response.Headers["Permissions-Policy"]="camera=(self), microphone=(), geolocation=()";
 if(context.Request.Path.StartsWithSegments("/api/auth")){context.Response.Headers["Cache-Control"]="no-store";context.Response.Headers["Pragma"]="no-cache";}
 await next();
});
app.UseRateLimiter();
var demoUser=Environment.GetEnvironmentVariable("HOMESENTINEL_USER")??"demo";
var demoPassword=Environment.GetEnvironmentVariable("HOMESENTINEL_PASSWORD")??"local-demo-change-me";
var allowBasic=!bool.TryParse(Environment.GetEnvironmentVariable("ALLOW_DEMO_BASIC_AUTH"),out var basicEnabled)||basicEnabled;
var identities=app.Services.GetRequiredService<IdentityStore>();
app.Use(async (context,next) => {
 if (!context.Request.Path.StartsWithSegments("/api") || context.Request.Path=="/api/health" || context.Request.Path=="/api/auth/login") { await next(); return; }
 var header=context.Request.Headers.Authorization.ToString();ClaimsPrincipal? principal=null;
 if(allowBasic && header.StartsWith("Basic ",StringComparison.Ordinal)) try {
  var pair=System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(header[6..])).Split(':',2);
  var userOk=pair.Length==2 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(pair[0]),System.Text.Encoding.UTF8.GetBytes(demoUser));
  var passOk=pair.Length==2 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(pair[1]),System.Text.Encoding.UTF8.GetBytes(demoPassword));
  if(userOk&&passOk) principal=new ClaimsPrincipal(new ClaimsIdentity(new[]{new Claim(ClaimTypes.NameIdentifier,"local-demo-owner"),new Claim(ClaimTypes.Name,demoUser),new Claim("tenant_id","local-demo"),new Claim(ClaimTypes.Role,"owner")},"Basic"));
 } catch { }
 else if(header.StartsWith("Bearer ",StringComparison.Ordinal)) principal=identities.ValidateToken(header[7..]);
 if(principal is null){context.Response.StatusCode=401;context.Response.Headers.WWWAuthenticate="Bearer";return;}
 context.User=principal;await next();
});

await app.Services.GetRequiredService<Database>().Initialize();
await app.Services.GetRequiredService<HomeSecurity>().Initialize();
await identities.Initialize();
if (!args.Contains("--worker")) {
 app.UseDefaultFiles(); app.UseStaticFiles();
 app.MapIdentity();
 app.MapHomeSecurity(); app.MapGatewayProxy();
 app.MapGet("/api/health", async (Database db) => { try { await using var c = await db.Open(); return Results.Ok(new { status = "ok", database = "connected" }); } catch { return Results.StatusCode(503); } });
 app.MapGet("/api/events/{id}", async (string id,HttpContext ctx,Database db) => ctx.User.FindFirst("tenant_id")?.Value is { } tenant&&await db.EventStatus(tenant,id) is { } status ? Results.Ok(status) : Results.NotFound(new { message = "Event đang chờ xử lý hoặc không tồn tại." }));
}
await app.RunAsync();
record Settings(string Database, string Kafka);
record EventResult(string EventId, string Status, string? Error);
sealed class Producer : IDisposable {
 readonly IProducer<string,string> producer;
 public Producer(Settings s) => producer = new ProducerBuilder<string,string>(new ProducerConfig { BootstrapServers = s.Kafka, Acks = Acks.All, EnableIdempotence = true, MessageTimeoutMs = 10000 }).Build();
 public Task SendHome(HomeEvent e) => producer.ProduceAsync("home-events", new Message<string,string> { Key = $"{e.TenantId}:{e.CameraId}", Value = JsonSerializer.Serialize(e) });
 public Task SendHomeDeadLetter(string value) => producer.ProduceAsync("home-events-dead-letter", new Message<string,string> { Key = "invalid", Value = value });
 public void Dispose() => producer.Dispose();
}

sealed class Database(Settings settings) {
 public async Task<NpgsqlConnection> Open() { var c=new NpgsqlConnection(settings.Database); await c.OpenAsync(); return c; }
 public async Task Initialize() { for(var i=0;;i++) try { await using var c=await Open(); await using var tx=await c.BeginTransactionAsync(); await using var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918273)",c,tx); await l.ExecuteNonQueryAsync(); await using var cmd=new NpgsqlCommand("CREATE TABLE IF NOT EXISTS processed_events(event_id text primary key, status text not null, error text, processed_at timestamptz not null default now())",c,tx); await cmd.ExecuteNonQueryAsync(); await tx.CommitAsync(); return; } catch when(i<30) { await Task.Delay(2000); } }
 public async Task<EventResult?> EventStatus(string tenant,string id) { await using var c=await Open();await using var cmd=new NpgsqlCommand("SELECT event_id,status,error FROM tenant_processed_events WHERE tenant_id=@tenant AND event_id=@id",c);cmd.Parameters.AddWithValue("tenant",tenant);cmd.Parameters.AddWithValue("id",id);await using var r=await cmd.ExecuteReaderAsync();return await r.ReadAsync()?new(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2)):null; }
}
