using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using StackExchange.Redis;
using Xunit;

// This suite uses an isolated temporary schema and Redis keys. It is skipped without explicit test dependencies.
sealed class DependencyFactAttribute : FactAttribute {
 public DependencyFactAttribute() { if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEST_DATABASE_URL")) || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TEST_REDIS_URL"))) Skip="Set TEST_DATABASE_URL and TEST_REDIS_URL to isolated test services."; }
}
public class VehicleStoreTests {
 [DependencyFact] public async Task CompletesOnceCachesOnlyFinishedResultsAndIsolatesTenants() {
  var schema="vehicle_test_"+Guid.NewGuid().ToString("N");
  var baseConnection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(baseConnection);await admin.OpenAsync();
  await using(var create=new NpgsqlCommand($"CREATE SCHEMA {schema}; CREATE TABLE {schema}.vehicle_enrichments(tenant_id text NOT NULL,event_id text NOT NULL,status text NOT NULL DEFAULT 'pending',attempts integer NOT NULL DEFAULT 0,claim_version bigint NOT NULL DEFAULT 0,next_attempt_at timestamptz NOT NULL DEFAULT now(),vehicle_class text,provider text,created_at timestamptz NOT NULL DEFAULT now(),completed_at timestamptz,PRIMARY KEY(tenant_id,event_id))",admin)) await create.ExecuteNonQueryAsync();
  var redisOptions=ConfigurationOptions.Parse(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);redisOptions.AbortOnConnectFail=false;
  using var redis=await ConnectionMultiplexer.ConnectAsync(redisOptions);
  var connection=new NpgsqlConnectionStringBuilder(baseConnection){SearchPath=schema}.ConnectionString;
  var store=new VehicleEnrichmentStore(new Database(new Settings(connection,"unused")),redis,NullLogger<VehicleEnrichmentStore>.Instance);
  var id="event-"+Guid.NewGuid().ToString("N");var tenant="tenant-"+Guid.NewGuid().ToString("N");var key=VehicleCacheKey.For(tenant,id);
  try {
   await using(var c=new NpgsqlConnection(connection)){await c.OpenAsync();await using var q=new NpgsqlCommand("INSERT INTO vehicle_enrichments(tenant_id,event_id) VALUES(@tenant,@id) ON CONFLICT DO NOTHING",c);q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",id);Assert.Equal(1,await q.ExecuteNonQueryAsync());Assert.Equal(0,await q.ExecuteNonQueryAsync());}
   Assert.Equal("pending",(await store.Get(tenant,id))!.Status);
   Assert.False(await redis.GetDatabase().KeyExistsAsync(key));
   Assert.Null(await store.Get("other-tenant",id));
   await redis.GetDatabase().StringSetAsync(key,"stale",TimeSpan.FromMinutes(1));
   var provider=new SyntheticVehicleEnricher();
   var outcomes=await Task.WhenAll(store.ProcessNext(provider,CancellationToken.None),store.ProcessNext(provider,CancellationToken.None));
   Assert.Single(outcomes,x=>x);
   Assert.False(await redis.GetDatabase().KeyExistsAsync(key));
   var result=await store.Get(tenant,id);
   Assert.Equal("completed",result!.Status);Assert.Equal("synthetic-v1",result.Provider);
   Assert.Equal(result,await store.Get(tenant,id));
   var ttl=await redis.GetDatabase().KeyTimeToLiveAsync(key);
   Assert.NotNull(ttl);Assert.InRange(ttl!.Value.TotalSeconds,1,60);
   Assert.Null(await store.Get("other-tenant",id));
   var unavailable=ConfigurationOptions.Parse("127.0.0.1:1,abortConnect=false,connectTimeout=100,syncTimeout=100,asyncTimeout=100,connectRetry=0");
   using var down=await ConnectionMultiplexer.ConnectAsync(unavailable);
   var fallback=new VehicleEnrichmentStore(new Database(new Settings(connection,"unused")),down,NullLogger<VehicleEnrichmentStore>.Instance);
   Assert.Equal(result,await fallback.Get(tenant,id));
  } finally {
   await redis.GetDatabase().KeyDeleteAsync(key);
   await using var drop=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);await drop.ExecuteNonQueryAsync();
  }
 }

 [DependencyFact] public async Task DuplicateDeliveryCreatesOneEventAndOneEnrichmentJob() {
  var schema="event_test_"+Guid.NewGuid().ToString("N");
  var baseConnection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(baseConnection);await admin.OpenAsync();
  await using(var create=new NpgsqlCommand($"CREATE SCHEMA {schema}",admin))await create.ExecuteNonQueryAsync();
  try {
   var connection=new NpgsqlConnectionStringBuilder(baseConnection){SearchPath=schema}.ConnectionString;
   var database=new Database(new Settings(connection,"unused"));var home=new HomeSecurity(database);
   await database.Initialize();await home.Initialize();
   var e=new HomeEvent("dup-"+Guid.NewGuid().ToString("N"),"front","vehicle_detected_synthetic",DateTimeOffset.UtcNow,0,null,"local-demo");
   await Task.WhenAll(home.Process(e),home.Process(e));
   // Emulate the earlier enrichment schema and verify startup migration preserves queued work.
   await using(var legacy=new NpgsqlConnection(connection)) {
    await legacy.OpenAsync();
    await using var removeColumns=new NpgsqlCommand("ALTER TABLE vehicle_enrichments DROP COLUMN attempts, DROP COLUMN next_attempt_at",legacy);
    await removeColumns.ExecuteNonQueryAsync();
   }
   await home.Initialize();await home.Initialize();
   await using var c=new NpgsqlConnection(connection);await c.OpenAsync();
   await using var q=new NpgsqlCommand("SELECT (SELECT count(*) FROM tenant_home_events WHERE tenant_id=@tenant AND event_id=@id), (SELECT count(*) FROM vehicle_enrichments WHERE tenant_id=@tenant AND event_id=@id), (SELECT status FROM tenant_processed_events WHERE tenant_id=@tenant AND event_id=@id)",c);
   q.Parameters.AddWithValue("tenant",e.TenantId!);q.Parameters.AddWithValue("id",e.EventId);
   await using var reader=await q.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());Assert.Equal(1L,reader.GetInt64(0));Assert.Equal(1L,reader.GetInt64(1));Assert.Equal("processed",reader.GetString(2));
   await reader.DisposeAsync();
   await using var migrationCheck=new NpgsqlCommand("SELECT attempts,next_attempt_at IS NOT NULL,status FROM vehicle_enrichments WHERE tenant_id=@tenant AND event_id=@id",c);
   migrationCheck.Parameters.AddWithValue("tenant",e.TenantId!);migrationCheck.Parameters.AddWithValue("id",e.EventId);
   await using var migrationReader=await migrationCheck.ExecuteReaderAsync();Assert.True(await migrationReader.ReadAsync());Assert.Equal(0,migrationReader.GetInt32(0));Assert.True(migrationReader.GetBoolean(1));Assert.Equal("pending",migrationReader.GetString(2));
   await migrationReader.DisposeAsync();
   using var redis = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
   var store = new VehicleEnrichmentStore(database, redis, NullLogger<VehicleEnrichmentStore>.Instance);
   var provider = new PausedEnricher();
   var enrichment = store.ProcessNext(provider, CancellationToken.None);
   try {
    await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Assert.Equal("processed", (await database.EventStatus(e.TenantId!, e.EventId))!.Status);
    Assert.Equal("pending", (await store.Get(e.TenantId!, e.EventId))!.Status);
    var next = e with { EventId = "independent", Type = "heartbeat" };
    await home.Process(next);
    Assert.Equal("processed", (await database.EventStatus(next.TenantId!, next.EventId))!.Status);
   } finally {
    provider.Release.TrySetResult();
    await enrichment;
   }
  } finally {await using var drop=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);await drop.ExecuteNonQueryAsync();}
 }

 sealed class PausedEnricher : IVehicleEnricher {
  public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public async Task<VehicleAttributes> EnrichAsync(string id, CancellationToken stop) {
   Started.TrySetResult();
   await Release.Task.WaitAsync(stop);
   return new("simulated-car","synthetic-v1");
  }
 }

 sealed class SelectivelyFailingEnricher : IVehicleEnricher {
  public Task<VehicleAttributes> EnrichAsync(string id,CancellationToken stop) => id=="bad" ? Task.FromException<VehicleAttributes>(new InvalidOperationException("synthetic provider failure")) : Task.FromResult(new VehicleAttributes("simulated-car","synthetic-v1"));
 }
 sealed class HangingEnricher : IVehicleEnricher {
  public async Task<VehicleAttributes> EnrichAsync(string id,CancellationToken stop) {await Task.Delay(Timeout.Infinite,stop);return new("unused","unused");}
 }
 [DependencyFact] public async Task FailedJobBacksOffDoesNotBlockOtherJobsAndEventuallyFails() {
  var schema="retry_test_"+Guid.NewGuid().ToString("N");var baseConnection=Environment.GetEnvironmentVariable("TEST_DATABASE_URL")!;
  await using var admin=new NpgsqlConnection(baseConnection);await admin.OpenAsync();
  await using(var create=new NpgsqlCommand($"CREATE SCHEMA {schema}; CREATE TABLE {schema}.vehicle_enrichments(tenant_id text NOT NULL,event_id text NOT NULL,status text NOT NULL DEFAULT 'pending',attempts integer NOT NULL DEFAULT 0,claim_version bigint NOT NULL DEFAULT 0,next_attempt_at timestamptz NOT NULL DEFAULT now(),vehicle_class text,provider text,created_at timestamptz NOT NULL DEFAULT now(),completed_at timestamptz,PRIMARY KEY(tenant_id,event_id))",admin))await create.ExecuteNonQueryAsync();
  using var redis=await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
  var connection=new NpgsqlConnectionStringBuilder(baseConnection){SearchPath=schema}.ConnectionString;
  var store=new VehicleEnrichmentStore(new Database(new Settings(connection,"unused")),redis,NullLogger<VehicleEnrichmentStore>.Instance);
  try {
   await using(var c=new NpgsqlConnection(connection)){await c.OpenAsync();await using var insert=new NpgsqlCommand("INSERT INTO vehicle_enrichments(tenant_id,event_id,created_at) VALUES('tenant','bad',now()-interval '1 minute'),('tenant','good',now())",c);await insert.ExecuteNonQueryAsync();}
   long Metric(string name)=>long.Parse(Observability.Render().Split('\n').Single(line=>line.StartsWith(name+" ")).Split(' ')[1]);
   var failedBefore=Metric("homesentinel_vehicle_enrichment_failed_total");var attemptsBefore=Metric("homesentinel_vehicle_enrichment_attempt_failures_total");
   var provider=new SelectivelyFailingEnricher();
   Assert.True(await store.ProcessNext(provider,CancellationToken.None));
   Assert.Equal("pending",(await store.Get("tenant","bad"))!.Status);
   Assert.True(await store.ProcessNext(provider,CancellationToken.None));
   Assert.Equal("completed",(await store.Get("tenant","good"))!.Status);
   for(var attempt=2;attempt<=3;attempt++){
    await using(var c=new NpgsqlConnection(connection)){await c.OpenAsync();await using var due=new NpgsqlCommand("UPDATE vehicle_enrichments SET next_attempt_at=now() WHERE event_id='bad'",c);await due.ExecuteNonQueryAsync();}
    Assert.True(await store.ProcessNext(provider,CancellationToken.None));
   }
   Assert.Equal("failed",(await store.Get("tenant","bad"))!.Status);
   Assert.True(Metric("homesentinel_vehicle_enrichment_failed_total")>=failedBefore+1);
   Assert.True(Metric("homesentinel_vehicle_enrichment_attempt_failures_total")>=attemptsBefore+3);
   Assert.False(await store.ProcessNext(provider,CancellationToken.None));
   Assert.False(await store.RetryFailed("other-tenant","bad"));
   Assert.False(await store.RetryFailed("tenant","good"));
   var retries=await Task.WhenAll(store.RetryFailed("tenant","bad"),store.RetryFailed("tenant","bad"));
   Assert.Single(retries,x=>x);
   Assert.Equal("pending",(await store.Get("tenant","bad"))!.Status);
   Assert.True(await store.ProcessNext(new SyntheticVehicleEnricher(),CancellationToken.None));
   Assert.Equal("completed",(await store.Get("tenant","bad"))!.Status);
   await using(var c=new NpgsqlConnection(connection)){await c.OpenAsync();await using var insert=new NpgsqlCommand("INSERT INTO vehicle_enrichments(tenant_id,event_id) VALUES('tenant','timeout')",c);await insert.ExecuteNonQueryAsync();}
   using(var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
    await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>store.ProcessNext(new HangingEnricher(),cancel.Token));
   await using(var c=new NpgsqlConnection(connection)){await c.OpenAsync();await using var count=new NpgsqlCommand("SELECT attempts FROM vehicle_enrichments WHERE event_id='timeout'",c);Assert.Equal(0,Convert.ToInt32(await count.ExecuteScalarAsync()));}
   Assert.True(await store.ProcessNext(new HangingEnricher(),CancellationToken.None));
   Assert.Equal("pending",(await store.Get("tenant","timeout"))!.Status);
   await using(var c=new NpgsqlConnection(connection)){await c.OpenAsync();await using var count=new NpgsqlCommand("SELECT attempts FROM vehicle_enrichments WHERE event_id='timeout'",c);Assert.Equal(1,Convert.ToInt32(await count.ExecuteScalarAsync()));}
  } finally {
   await redis.GetDatabase().KeyDeleteAsync(VehicleCacheKey.For("tenant","good"));
   await redis.GetDatabase().KeyDeleteAsync(VehicleCacheKey.For("tenant","bad"));
   await using var drop=new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE",admin);await drop.ExecuteNonQueryAsync();
  }
 }

 [DependencyFact] public async Task CacheAdmissionIsBoundedUnderConcurrentWrites() {
  using var redis=await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
  var cache=redis.GetDatabase(15);
  Assert.False(await cache.KeyExistsAsync(VehicleCache.IndexKey),"Use an isolated Redis instance for this test.");
  var prefix="cache-test-"+Guid.NewGuid().ToString("N");
  var keys=Enumerable.Range(0,VehicleCache.MaxEntries+1).Select(i=>VehicleCacheKey.For(prefix,i.ToString())).ToArray();
  try {
   var accepted=await Task.WhenAll(keys.Select(k=>VehicleCache.TryStoreAsync(cache,k,"synthetic")));
   Assert.Equal(VehicleCache.MaxEntries,accepted.Count(x=>x));
   Assert.Equal((long)VehicleCache.MaxEntries,await cache.SortedSetLengthAsync(VehicleCache.IndexKey));
   var rejected=Array.FindIndex(accepted,x=>!x);Assert.True(rejected>=0);Assert.False(await cache.KeyExistsAsync(keys[rejected]));
   var admitted=Array.FindIndex(accepted,x=>x);Assert.True(admitted>=0);
   await cache.KeyDeleteAsync(keys[admitted]);
   await cache.SortedSetAddAsync(VehicleCache.IndexKey,keys[admitted],0);
   Assert.True(await VehicleCache.TryStoreAsync(cache,keys[rejected],"synthetic"));
   Assert.Equal((long)VehicleCache.MaxEntries,await cache.SortedSetLengthAsync(VehicleCache.IndexKey));
   var ttl=await cache.KeyTimeToLiveAsync(keys[rejected]);Assert.NotNull(ttl);Assert.InRange(ttl!.Value.TotalSeconds,1,60);
  } finally {
   await cache.KeyDeleteAsync(keys.Select(k=>(RedisKey)k).ToArray());
   await cache.SortedSetRemoveAsync(VehicleCache.IndexKey,keys.Select(k=>(RedisValue)k).ToArray());
  }
 }
}
