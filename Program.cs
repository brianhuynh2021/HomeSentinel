using System.Text.Json;
using Confluent.Kafka;
using Npgsql;

if (args.Contains("--gateway")) { await GatewayApp.Run(args); return; }
var builder = WebApplication.CreateBuilder(args);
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
await app.Services.GetRequiredService<Database>().Initialize();
await app.Services.GetRequiredService<HomeSecurity>().Initialize();
if (!args.Contains("--worker")) {
 app.UseDefaultFiles(); app.UseStaticFiles();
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
