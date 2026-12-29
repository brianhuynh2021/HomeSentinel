using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using StackExchange.Redis;

// This contract represents a synthetic event, not a camera image or an ALPR result.
record VehicleEnrichment(string EventId, string Status, string? VehicleClass, string? Provider, DateTimeOffset? CompletedAt);
record VehicleAttributes(string VehicleClass, string Provider);
interface IVehicleEnricher {
 Task<VehicleAttributes> EnrichAsync(string eventId, CancellationToken cancellationToken);
}
sealed class SyntheticVehicleEnricher : IVehicleEnricher {
 public Task<VehicleAttributes> EnrichAsync(string eventId, CancellationToken cancellationToken) {
  cancellationToken.ThrowIfCancellationRequested();
  var hash=SHA256.HashData(Encoding.UTF8.GetBytes(eventId));
  return Task.FromResult(new VehicleAttributes(hash[0]%2==0 ? "simulated-car" : "simulated-truck", "synthetic-v1"));
 }
}
static class VehicleCacheKey {
 public static string For(string tenant, string eventId) {
  // Length prefixes prevent ambiguous tenant/event pairs; hashes avoid exposing identifiers in Redis keys.
  var input=$"{tenant.Length}:{tenant}{eventId.Length}:{eventId}";
  return "homesentinel:vehicle:{cache-v1}:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
 }
}
static class VehicleCache {
 // All cache keys share one Redis Cluster hash slot. The sorted set tracks admissions until TTL expiry.
 internal const string IndexKey="homesentinel:vehicle:{cache-v1}:index";
 internal const int MaxEntries=256;
 internal const int TtlMilliseconds=60_000;
 const string StoreScript="""
 local t=redis.call('TIME'); local now=t[1]*1000+math.floor(t[2]/1000)
 redis.call('ZREMRANGEBYSCORE',KEYS[1],'-inf',now)
 if not redis.call('ZSCORE',KEYS[1],KEYS[2]) and redis.call('ZCARD',KEYS[1])>=tonumber(ARGV[2]) then return 0 end
 redis.call('SET',KEYS[2],ARGV[1],'PX',ARGV[3])
 redis.call('ZADD',KEYS[1],now+tonumber(ARGV[3]),KEYS[2])
 redis.call('PEXPIRE',KEYS[1],ARGV[3]); return 1
 """;
 public static async Task<bool> TryStoreAsync(IDatabase redis,string key,string payload) =>
  (long)await redis.ScriptEvaluateAsync(StoreScript,[IndexKey,key],[payload,MaxEntries,TtlMilliseconds])==1;
}
sealed class VehicleEnrichmentStore(Database database, IConnectionMultiplexer redis, ILogger<VehicleEnrichmentStore> log) {
 const int MaxAttempts=3;
 static readonly TimeSpan ProviderTimeout=TimeSpan.FromSeconds(5);
 public async Task<VehicleEnrichment?> Get(string tenant, string eventId) {
  var key=VehicleCacheKey.For(tenant,eventId);
  try {
   var value=await redis.GetDatabase().StringGetAsync(key);
   if(value.HasValue) {
    var cached=JsonSerializer.Deserialize<VehicleEnrichment>((string)value!);
    if(cached is {Status:"completed"} && cached.EventId==eventId) return cached;
   }
  } catch(RedisException ex) { log.LogWarning(ex,"Vehicle cache unavailable; reading PostgreSQL"); }
    catch(JsonException ex) { log.LogWarning(ex,"Ignoring invalid vehicle cache entry"); }
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand("SELECT status,vehicle_class,provider,completed_at FROM vehicle_enrichments WHERE tenant_id=@tenant AND event_id=@id",c);
  q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",eventId);
  await using var r=await q.ExecuteReaderAsync();
  if(!await r.ReadAsync())return null;
  var result=new VehicleEnrichment(eventId,r.GetString(0),r.IsDBNull(1)?null:r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetFieldValue<DateTimeOffset>(3));
  // Only immutable completed results are cached; pending/missing results are never cached.
  if(result.Status=="completed") try { await VehicleCache.TryStoreAsync(redis.GetDatabase(),key,JsonSerializer.Serialize(result)); }
   catch(RedisException ex) { log.LogWarning(ex,"Vehicle cache unavailable; returning database result"); }
  return result;
 }
 public async Task<bool> RetryFailed(string tenant,string eventId) {
  await using var c=await database.Open();
  // attempts is the retry count. claim_version is ownership and is never reused.
  await using var q=new NpgsqlCommand("UPDATE vehicle_enrichments SET status='pending',attempts=0,next_attempt_at=now() WHERE tenant_id=@tenant AND event_id=@id AND status='failed'",c);
  q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",eventId);
  return await q.ExecuteNonQueryAsync()==1;
 }
 internal const string ClaimSql="""
  WITH candidate AS (
    SELECT tenant_id,event_id FROM vehicle_enrichments
    WHERE status='pending' AND next_attempt_at<=now()
    ORDER BY next_attempt_at,created_at,tenant_id,event_id
    FOR UPDATE SKIP LOCKED LIMIT 1
  )
  UPDATE vehicle_enrichments v
  SET attempts=v.attempts+1, claim_version=v.claim_version+1, next_attempt_at=now()+make_interval(secs=>@lease)
  FROM candidate c
  WHERE v.tenant_id=c.tenant_id AND v.event_id=c.event_id AND v.status='pending'
  RETURNING v.tenant_id,v.event_id,v.attempts,v.claim_version
  """;
 internal const string CompleteSql="UPDATE vehicle_enrichments SET status='completed',vehicle_class=@class,provider=@provider,completed_at=now() WHERE tenant_id=@tenant AND event_id=@id AND status='pending' AND claim_version=@claim";
 internal const string FailureSql="UPDATE vehicle_enrichments SET status=@status,next_attempt_at=now()+(@delay * interval '1 second') WHERE tenant_id=@tenant AND event_id=@id AND status='pending' AND claim_version=@claim";
 internal const string ReleaseSql="UPDATE vehicle_enrichments SET attempts=attempts-1,next_attempt_at=now() WHERE tenant_id=@tenant AND event_id=@id AND status='pending' AND claim_version=@claim AND attempts>0";
 public async Task<bool> ProcessNext(IVehicleEnricher enricher, CancellationToken stop) {
  var lease=ConcurrencyLimits.Read("VEHICLE_ENRICHMENT_LEASE_SECONDS",20,6,120);
  string tenant="";string id="";int attempts=0;long claim=0;bool found;
  {
   await using var c=await database.Open();await using var tx=await c.BeginTransactionAsync(stop);
   await using var select=new NpgsqlCommand(ClaimSql,c,tx);
   select.Parameters.AddWithValue("lease",lease);
   await using(var reader=await select.ExecuteReaderAsync(stop)){
    found=await reader.ReadAsync(stop);
    if(found){tenant=reader.GetString(0);id=reader.GetString(1);attempts=reader.GetInt32(2);claim=reader.GetInt64(3);}
   }
   await tx.CommitAsync(stop);
  }
  if(!found)return false;
  Observability.EnrichmentActive(1);
  try {
   VehicleAttributes result;
   using var providerStop=CancellationTokenSource.CreateLinkedTokenSource(stop);
   try { result=await enricher.EnrichAsync(id,providerStop.Token).WaitAsync(ProviderTimeout,stop); if(result is null || string.IsNullOrWhiteSpace(result.VehicleClass) || string.IsNullOrWhiteSpace(result.Provider) || result.VehicleClass.Length>64 || result.Provider.Length>64)throw new InvalidOperationException("Invalid provider result."); }
   catch(OperationCanceledException) when(stop.IsCancellationRequested) { providerStop.Cancel();await ReleaseClaim(tenant,id,claim);throw; }
   catch(Exception ex) {
    providerStop.Cancel();
    var failed=attempts>=MaxAttempts;
    var wrote=await Finish(FailureSql,tenant,id,claim,stop,failed?"failed":"pending",attempts,null,null);
    if(!wrote)Observability.EnrichmentStale();
    else Observability.EnrichmentAttemptFailed(failed);
    log.LogWarning("Synthetic enrichment attempt failed ({FailureType}); status {Status}",ex is TimeoutException?"timeout":"provider error",failed?"failed":"pending");
    return true;
   }
   if(!await Finish(CompleteSql,tenant,id,claim,stop,null,0,result.VehicleClass,result.Provider)){Observability.EnrichmentStale();return true;}
   Observability.EnrichmentCompleted();
   try {await redis.GetDatabase().KeyDeleteAsync(VehicleCacheKey.For(tenant,id));} catch(RedisException ex) {log.LogWarning(ex,"Could not invalidate vehicle cache");}
   return true;
  } finally {Observability.EnrichmentActive(-1);}
 }
 async Task ReleaseClaim(string tenant,string id,long claim){
  try{await Finish(ReleaseSql,tenant,id,claim,CancellationToken.None,null,0,null,null);}catch(Exception ex){log.LogWarning(ex,"Could not release a cancelled enrichment claim");}
 }
 async Task<bool> Finish(string sql,string tenant,string id,long claim,CancellationToken stop,string? status,int delay,string? vehicleClass,string? provider){
  await using var c=await database.Open();
  await using var q=new NpgsqlCommand(sql,c);
  q.Parameters.AddWithValue("tenant",tenant);q.Parameters.AddWithValue("id",id);q.Parameters.AddWithValue("claim",claim);
  if(status is not null){q.Parameters.AddWithValue("status",status);q.Parameters.AddWithValue("delay",delay);}
  if(vehicleClass is not null){q.Parameters.AddWithValue("class",vehicleClass);q.Parameters.AddWithValue("provider",provider!);}
  return await q.ExecuteNonQueryAsync(stop)==1;
 }
}
sealed class VehicleEnrichmentWorker(VehicleEnrichmentStore store, IVehicleEnricher enricher, ILogger<VehicleEnrichmentWorker> log) : BackgroundService {
 protected override async Task ExecuteAsync(CancellationToken stop) {
  var concurrency=ConcurrencyLimits.Read("VEHICLE_ENRICHMENT_CONCURRENCY",1,1,4);
  var loops=Enumerable.Range(0,concurrency).Select(_=>Loop(stop)).ToArray();
  try{await Task.WhenAll(loops);}catch(OperationCanceledException) when(stop.IsCancellationRequested){}
 }
 async Task Loop(CancellationToken stop){
  while(!stop.IsCancellationRequested) try {
   if(!await store.ProcessNext(enricher,stop))await Task.Delay(TimeSpan.FromSeconds(1),stop);
  } catch(OperationCanceledException) when(stop.IsCancellationRequested) {break;}
    catch(Exception ex) {log.LogError(ex,"Vehicle enrichment failed; pending work will be retried");try {await Task.Delay(TimeSpan.FromSeconds(2),stop);}catch(OperationCanceledException) when(stop.IsCancellationRequested){break;}}
 }
}
static class VehicleEndpoints {
 public static void MapVehicleEnrichment(this WebApplication app) {
  app.MapGet("/api/vehicles/events/{eventId}",async (string eventId,HttpContext ctx,VehicleEnrichmentStore store) => {
   if(string.IsNullOrWhiteSpace(eventId)||eventId.Length>100)return Results.BadRequest();
   var tenant=ctx.User.FindFirst("tenant_id")?.Value;if(tenant is null)return Results.StatusCode(403);
   return await store.Get(tenant,eventId) is { } result ? Results.Ok(result) : Results.NotFound();
  });
  app.MapPost("/api/vehicles/events/{eventId}/retry",async (string eventId,HttpContext ctx,VehicleEnrichmentStore store) => {
   if(!IdentityEndpoints.CanWrite(ctx.User))return Results.StatusCode(403);
   if(string.IsNullOrWhiteSpace(eventId)||eventId.Length>100)return Results.BadRequest();
   var tenant=ctx.User.FindFirst("tenant_id")?.Value;if(tenant is null)return Results.StatusCode(403);
   if(await store.RetryFailed(tenant,eventId))return Results.Accepted($"/api/vehicles/events/{Uri.EscapeDataString(eventId)}",new {eventId,status="pending"});
   return await store.Get(tenant,eventId) is null ? Results.NotFound() : Results.Conflict(new {message="Chỉ có thể thử lại khi xử lý xe đã thất bại."});
  });
 }
}
