using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using StackExchange.Redis;
using Xunit;

public sealed class VehicleItFactAttribute : FactAttribute {
 public VehicleItFactAttribute() {
  if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VEHICLE_IT_URL")))
   Skip = "Set VEHICLE_IT_URL to an isolated PostgreSQL.";
 }
}

public class VehicleEnrichmentPostgresTests {
 [VehicleItFact]
 public async Task ClaimCommitsAfterTheReaderClosesAndAStaleVersionCannotFinish() {
  var schema = "vehicle_it_" + Guid.NewGuid().ToString("N");
  var baseUrl = Environment.GetEnvironmentVariable("VEHICLE_IT_URL")!;
  await using var admin = new NpgsqlConnection(baseUrl);
  await admin.OpenAsync();
  await using (var create = new NpgsqlCommand($"""
   CREATE SCHEMA {schema};
   CREATE TABLE {schema}.vehicle_enrichments(
     tenant_id text NOT NULL, event_id text NOT NULL, status text NOT NULL DEFAULT 'pending',
     attempts integer NOT NULL DEFAULT 0, claim_version bigint NOT NULL DEFAULT 0,
     next_attempt_at timestamptz NOT NULL DEFAULT now(), vehicle_class text, provider text,
     created_at timestamptz NOT NULL DEFAULT now(), completed_at timestamptz,
     PRIMARY KEY(tenant_id, event_id))
   """, admin)) await create.ExecuteNonQueryAsync();
  var connection = new NpgsqlConnectionStringBuilder(baseUrl) { SearchPath = schema }.ConnectionString;
  var redisOptions = ConfigurationOptions.Parse("127.0.0.1:1");
  redisOptions.AbortOnConnectFail = false;
  redisOptions.ConnectTimeout = 100;
  redisOptions.SyncTimeout = 100;
  redisOptions.AsyncTimeout = 100;
  redisOptions.ConnectRetry = 0;
  using var redis = await ConnectionMultiplexer.ConnectAsync(redisOptions);
  var store = new VehicleEnrichmentStore(new Database(new Settings(connection, "unused")), redis, NullLogger<VehicleEnrichmentStore>.Instance);
  try {
   Assert.False(await store.ProcessNext(new SyntheticVehicleEnricher(), CancellationToken.None));
   await using (var c = new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var insert = new NpgsqlCommand("INSERT INTO vehicle_enrichments(tenant_id,event_id) VALUES('tenant','live'),('tenant','retry-me')", c);
    await insert.ExecuteNonQueryAsync();
   }
   var paused = new HoldEnricher("stale-worker");
   var staleRun = store.ProcessNext(paused, CancellationToken.None);
   await paused.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
   await using (var c = new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var look = new NpgsqlCommand("SELECT attempts,claim_version,status FROM vehicle_enrichments WHERE event_id='live'", c);
    await using var reader = await look.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    Assert.Equal(1, reader.GetInt32(0));
    Assert.Equal(1, reader.GetInt64(1));
    Assert.Equal("pending", reader.GetString(2));
   }
   await using (var c = new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var expire = new NpgsqlCommand("UPDATE vehicle_enrichments SET next_attempt_at=now()-interval '1 second' WHERE event_id='live'", c);
    Assert.Equal(1, await expire.ExecuteNonQueryAsync());
   }
   Assert.True(await store.ProcessNext(new FixedEnricher("fresh-worker"), CancellationToken.None));
   var fresh = await store.Get("tenant", "live");
   Assert.Equal("completed", fresh!.Status);
   Assert.Equal("fresh-worker", fresh.VehicleClass);
   paused.Release.TrySetResult();
   Assert.True(await staleRun);
   var afterStale = await store.Get("tenant", "live");
   Assert.Equal("fresh-worker", afterStale!.VehicleClass);
   Assert.Equal("completed", afterStale.Status);

   for (var i = 0; i < 3; i++) {
    if (i > 0) {
     await using var c = new NpgsqlConnection(connection);
     await c.OpenAsync();
     await using var due = new NpgsqlCommand("UPDATE vehicle_enrichments SET next_attempt_at=now() WHERE event_id='retry-me'", c);
     await due.ExecuteNonQueryAsync();
    }
    Assert.True(await store.ProcessNext(new FailingEnricher(), CancellationToken.None));
   }
   long version;
   await using (var c = new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var look = new NpgsqlCommand("SELECT status,attempts,claim_version FROM vehicle_enrichments WHERE event_id='retry-me'", c);
    await using var reader = await look.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    Assert.Equal("failed", reader.GetString(0));
    Assert.Equal(3, reader.GetInt32(1));
    version = reader.GetInt64(2);
   }
   Assert.True(await store.RetryFailed("tenant", "retry-me"));
   await using (var c = new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var look = new NpgsqlCommand("SELECT status,attempts,claim_version FROM vehicle_enrichments WHERE event_id='retry-me'", c);
    await using var reader = await look.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    Assert.Equal("pending", reader.GetString(0));
    Assert.Equal(0, reader.GetInt32(1));
    Assert.Equal(version, reader.GetInt64(2));
   }
   var late = new HoldEnricher("late-worker");
   var lateRun = store.ProcessNext(late, CancellationToken.None);
   await late.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
   await using (var c = new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var expire = new NpgsqlCommand("UPDATE vehicle_enrichments SET next_attempt_at=now()-interval '1 second' WHERE event_id='retry-me'", c);
    Assert.Equal(1, await expire.ExecuteNonQueryAsync());
   }
   Assert.True(await store.ProcessNext(new FixedEnricher("owner-after-retry"), CancellationToken.None));
   late.Release.TrySetResult();
   Assert.True(await lateRun);
   var owned = await store.Get("tenant", "retry-me");
   Assert.Equal("completed", owned!.Status);
   Assert.Equal("owner-after-retry", owned.VehicleClass);

   await using (var c = new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var insert = new NpgsqlCommand("INSERT INTO vehicle_enrichments(tenant_id,event_id) VALUES('tenant','cancel-me')", c);
    await insert.ExecuteNonQueryAsync();
   }
   var cancelled = new HoldEnricher("should-not-finish");
   using var stop = new CancellationTokenSource();
   var cancelledRun = store.ProcessNext(cancelled, stop.Token);
   await cancelled.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
   stop.Cancel();
   await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledRun);
   await using (var c = new NpgsqlConnection(connection)) {
    await c.OpenAsync();
    await using var look = new NpgsqlCommand("SELECT attempts,claim_version,status FROM vehicle_enrichments WHERE event_id='cancel-me'", c);
    await using var reader = await look.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    Assert.Equal(0, reader.GetInt32(0));
    Assert.Equal(1, reader.GetInt64(1));
    Assert.Equal("pending", reader.GetString(2));
   }
  } finally {
   await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
   await drop.ExecuteNonQueryAsync();
  }
 }

 sealed class FixedEnricher(string vehicleClass) : IVehicleEnricher {
  public Task<VehicleAttributes> EnrichAsync(string eventId, CancellationToken cancellationToken) =>
   Task.FromResult(new VehicleAttributes(vehicleClass, "synthetic-v1"));
 }
 sealed class FailingEnricher : IVehicleEnricher {
  public Task<VehicleAttributes> EnrichAsync(string eventId, CancellationToken cancellationToken) =>
   Task.FromException<VehicleAttributes>(new InvalidOperationException("synthetic"));
 }
 sealed class HoldEnricher(string vehicleClass) : IVehicleEnricher {
  public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public async Task<VehicleAttributes> EnrichAsync(string eventId, CancellationToken cancellationToken) {
   Started.TrySetResult();
   await Release.Task.WaitAsync(cancellationToken);
   return new VehicleAttributes(vehicleClass, "synthetic-v1");
  }
 }
}
