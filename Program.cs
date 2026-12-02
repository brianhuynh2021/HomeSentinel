using System.Text.Json;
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
});
var config = new Settings(
    Environment.GetEnvironmentVariable("DATABASE_URL") ?? "Host=localhost;Port=5432;Database=homesentinel;Username=homesentinel;Password=homesentinel",
    Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP") ?? "localhost:9092");
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<Producer>();
builder.Services.AddSingleton<HomeSecurity>();
builder.Services.AddHttpClient("gateway", client => { client.BaseAddress = new Uri(Environment.GetEnvironmentVariable("GATEWAY_URL") ?? "http://localhost:8081"); client.Timeout = TimeSpan.FromSeconds(8); });
if (args.Contains("--worker")) builder.Services.AddHostedService<HomeWorker>();
var app = builder.Build();
Observability.Configure(app);
app.UseRateLimiter();
var demoUser=Environment.GetEnvironmentVariable("HOMESENTINEL_USER");
var demoPassword=Environment.GetEnvironmentVariable("HOMESENTINEL_PASSWORD");
if (!string.IsNullOrWhiteSpace(demoUser) && !string.IsNullOrWhiteSpace(demoPassword)) {
 app.Use(async (context,next) => {
  if (!context.Request.Path.StartsWithSegments("/api") || context.Request.Path=="/api/health" || context.Request.Path=="/api/auth/session") { await next(); return; }
  var header=context.Request.Headers.Authorization.ToString();
  var valid=false;
  if(header.StartsWith("Basic ",StringComparison.Ordinal)) try { var pair=System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(header[6..])).Split(':',2); valid=pair.Length==2 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(pair[0]),System.Text.Encoding.UTF8.GetBytes(demoUser)) && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(pair[1]),System.Text.Encoding.UTF8.GetBytes(demoPassword)); } catch { }
  if(!valid){context.Response.StatusCode=401;context.Response.Headers.WWWAuthenticate="Basic realm=HomeSentinel";return;}
  await next();
 });
}

await app.Services.GetRequiredService<Database>().Initialize();
await app.Services.GetRequiredService<HomeSecurity>().Initialize();
if (!args.Contains("--worker")) {
 app.UseDefaultFiles(); app.UseStaticFiles();
 app.MapGet("/api/auth/session", () => Results.Ok(new { authenticated=true }));
 app.MapHomeSecurity(); app.MapGatewayProxy();
 app.MapGet("/api/health", async (Database db) => { try { await using var c = await db.Open(); return Results.Ok(new { status = "ok", database = "connected" }); } catch { return Results.StatusCode(503); } });
 app.MapGet("/api/events/{id}", async (string id, Database db) => await db.EventStatus(id) is { } status ? Results.Ok(status) : Results.NotFound(new { message = "Event đang chờ xử lý hoặc không tồn tại." }));
}
await app.RunAsync();
record Settings(string Database, string Kafka);
record EventResult(string EventId, string Status, string? Error);
sealed class Producer : IDisposable {
 readonly IProducer<string,string> producer;
 public Producer(Settings s) => producer = new ProducerBuilder<string,string>(new ProducerConfig { BootstrapServers = s.Kafka, Acks = Acks.All, EnableIdempotence = true, MessageTimeoutMs = 10000 }).Build();
 public Task SendHome(HomeEvent e) => producer.ProduceAsync("home-events", new Message<string,string> { Key = e.CameraId, Value = JsonSerializer.Serialize(e) });
 public Task SendHomeDeadLetter(string value) => producer.ProduceAsync("home-events-dead-letter", new Message<string,string> { Key = "invalid", Value = value });
 public void Dispose() => producer.Dispose();
}

sealed class Database(Settings settings) {
 public async Task<NpgsqlConnection> Open() { var c=new NpgsqlConnection(settings.Database); await c.OpenAsync(); return c; }
 public async Task Initialize() { for(var i=0;;i++) try { await using var c=await Open(); await using var tx=await c.BeginTransactionAsync(); await using var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918273)",c,tx); await l.ExecuteNonQueryAsync(); await using var cmd=new NpgsqlCommand("CREATE TABLE IF NOT EXISTS processed_events(event_id text primary key, status text not null, error text, processed_at timestamptz not null default now())",c,tx); await cmd.ExecuteNonQueryAsync(); await tx.CommitAsync(); return; } catch when(i<30) { await Task.Delay(2000); } }
 public async Task<EventResult?> EventStatus(string id) { await using var c=await Open();await using var cmd=new NpgsqlCommand("SELECT event_id,status,error FROM processed_events WHERE event_id=@id",c);cmd.Parameters.AddWithValue("id",id);await using var r=await cmd.ExecuteReaderAsync();return await r.ReadAsync()?new(r.GetString(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2)):null; }
}
