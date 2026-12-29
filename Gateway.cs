using System.Net.Http.Json;
using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Confluent.Kafka;
using Npgsql;

static class GatewayApp {
 public static async Task Run(string[] args) {
  var builder=WebApplication.CreateBuilder(args);
  builder.WebHost.ConfigureKestrel(options=>options.Limits.MaxRequestBodySize=1_048_576);
  Observability.ConfigureLogging(builder.Logging);
  Observability.ConfigureTelemetry(builder.Services,"homesentinel-gateway");
  builder.Services.AddSingleton<GatewayStore>();builder.Services.AddSingleton<GatewayState>();builder.Services.AddHostedService<GatewayPublisher>();
  var app=builder.Build();
  var internalToken=GatewayInternalAuth.RequiredToken();
  app.Use(async (context,next)=>{
   if(context.Request.Path.Value is "/health" or "/livez" or "/metrics"){await next();return;}
   if(!GatewayInternalAuth.IsAuthorized(context,internalToken)){context.Response.StatusCode=401;context.Response.Headers.WWWAuthenticate="Bearer";return;}
   await next();
  });
  Observability.Configure(app);await app.Services.GetRequiredService<GatewayStore>().Initialize();
  app.MapGet("/health",()=>Results.Ok(new {status="ok", storage="postgresql"}));
  app.MapGet("/status",async (string tenantId,GatewayStore store,GatewayState state)=>Results.Ok(await store.Status(tenantId,state)));
  app.MapGet("/events/{id}",async (string id,string tenantId,GatewayStore store)=>await store.EventStatus(tenantId,id) is { } status ? Results.Ok(status) : Results.NotFound(new {message="Không tìm thấy event trên gateway."}));
  app.MapPost("/events",async (HomeEvent e,GatewayStore store)=>{
   if(!HomeSecurity.Valid(e)||!new[]{"front","gate","back"}.Contains(e.CameraId)||e.OccurredAt<DateTimeOffset.UtcNow.AddDays(-1)||e.OccurredAt>DateTimeOffset.UtcNow.AddDays(1))return Results.BadRequest(new {message="Event không hợp lệ hoặc camera không tồn tại."});
   var result=await store.Enqueue(e,Activity.Current?.Id,Activity.Current?.TraceStateString);return result switch { EnqueueResult.Conflict=>Results.Conflict(new {message="Event ID đã được dùng cho nội dung khác."}), EnqueueResult.Duplicate=>Results.Ok(new {eventId=e.EventId,status="already_queued"}), _=>Results.Accepted($"/events/{Uri.EscapeDataString(e.EventId)}",new {eventId=e.EventId,status="queued_locally"}) };
  });
  app.MapPut("/connection",async (GatewayControl input,string tenantId,GatewayStore store)=>{await store.SetPaused(tenantId,input.Paused);return Results.Ok(new {paused=input.Paused});});
  await app.RunAsync();
 }
}
static class GatewayInternalAuth {
 public static string RequiredToken(){var token=Environment.GetEnvironmentVariable("GATEWAY_INTERNAL_TOKEN");if(string.IsNullOrWhiteSpace(token)||Encoding.UTF8.GetByteCount(token)<32)throw new InvalidOperationException("Set a private GATEWAY_INTERNAL_TOKEN with at least 32 bytes.");return token;}
 public static bool IsAuthorized(HttpContext context,string expected){
  var header=context.Request.Headers.Authorization.ToString();
  if(!header.StartsWith("Bearer ",StringComparison.Ordinal))return false;
  var supplied=Encoding.UTF8.GetBytes(header[7..]);var actual=Encoding.UTF8.GetBytes(expected);
  return supplied.Length==actual.Length&&CryptographicOperations.FixedTimeEquals(supplied,actual);
 }
}
record GatewayControl(bool Paused);
enum EnqueueResult { Inserted,Duplicate,Conflict }
record GatewayStatus(long Pending, long Published, bool Paused, string BrokerState, DateTimeOffset? LastBrokerCheck, DateTimeOffset? LastPublished, string? LastError);
record QueuedEvent(long Sequence, string TenantId, string EventId, string CameraId, string Payload,string? TraceParent,string? TraceState);
record GatewayEventStatus(string EventId, string State, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt);
sealed class GatewayState {
 readonly object sync=new();string brokerState="checking";DateTimeOffset? lastCheck;string? error;
 public void Checked(bool ok,string? message=null){lock(sync){brokerState=ok?"online":"offline";lastCheck=DateTimeOffset.UtcNow;error=message;}}
 public (string,DateTimeOffset?,string?) Read(){lock(sync)return(brokerState,lastCheck,error);}
}
sealed class GatewayStore {
 readonly string connectionString;
 public GatewayStore(){var raw=Environment.GetEnvironmentVariable("DATABASE_URL")??"Host=localhost;Port=5432;Database=homesentinel;Username=homesentinel;Password=homesentinel";var poolSize=int.TryParse(Environment.GetEnvironmentVariable("DB_POOL_MAX"),out var configuredPool)?Math.Clamp(configuredPool,1,100):10;connectionString=new NpgsqlConnectionStringBuilder(raw){MaxPoolSize=poolSize,Timeout=5,CommandTimeout=15}.ConnectionString;}
 async Task<NpgsqlConnection> Open(){var c=new NpgsqlConnection(connectionString);await c.OpenAsync();return c;}
 public async Task Initialize(){await using var c=await Open();await using var tx=await c.BeginTransactionAsync();await using var migrationLock=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918274)",c,tx);await migrationLock.ExecuteNonQueryAsync();await using var q=new NpgsqlCommand("""
 CREATE TABLE IF NOT EXISTS gateway_outbox(seq BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,tenant_id TEXT NOT NULL,event_id TEXT NOT NULL,camera_id TEXT,payload TEXT NOT NULL,state TEXT NOT NULL DEFAULT 'pending',created_at TEXT NOT NULL,published_at TEXT,traceparent TEXT,tracestate TEXT,UNIQUE(tenant_id,event_id));
 ALTER TABLE gateway_outbox ADD COLUMN IF NOT EXISTS camera_id TEXT;
 CREATE TABLE IF NOT EXISTS gateway_settings(tenant_id TEXT NOT NULL,key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(tenant_id,key));
 CREATE TABLE IF NOT EXISTS gateway_schema_migrations(version INTEGER PRIMARY KEY,applied_at TIMESTAMPTZ NOT NULL DEFAULT now());
 CREATE TABLE IF NOT EXISTS gateway_outbox_stats(tenant_id TEXT NOT NULL,camera_id TEXT NOT NULL,pending BIGINT NOT NULL DEFAULT 0 CHECK(pending>=0),published BIGINT NOT NULL DEFAULT 0 CHECK(published>=0),last_published_at TIMESTAMPTZ,PRIMARY KEY(tenant_id,camera_id));
 CREATE TABLE IF NOT EXISTS gateway_outbox_totals(id BOOLEAN PRIMARY KEY DEFAULT true CHECK(id),pending BIGINT NOT NULL DEFAULT 0 CHECK(pending>=0));
 CREATE TABLE IF NOT EXISTS gateway_outbox_totals_v2(shard_id INTEGER PRIMARY KEY CHECK(shard_id BETWEEN 0 AND 255),pending BIGINT NOT NULL DEFAULT 0 CHECK(pending>=0));
 DO $$ BEGIN
  IF NOT EXISTS(SELECT 1 FROM gateway_schema_migrations WHERE version=1) THEN
   UPDATE gateway_outbox SET camera_id=COALESCE(payload::jsonb->>'CameraId',event_id) WHERE camera_id IS NULL;
   ALTER TABLE gateway_outbox ALTER COLUMN camera_id SET NOT NULL;
   CREATE INDEX IF NOT EXISTS gateway_outbox_pending ON gateway_outbox(state,seq);
   CREATE INDEX IF NOT EXISTS gateway_outbox_tenant_camera_pending ON gateway_outbox(tenant_id,camera_id,seq) WHERE state='pending';
   INSERT INTO gateway_outbox_stats(tenant_id,camera_id,pending,published,last_published_at)
    SELECT tenant_id,camera_id,count(*) FILTER(WHERE state='pending'),count(*) FILTER(WHERE state='published'),max(published_at::timestamptz) FILTER(WHERE published_at IS NOT NULL)
    FROM gateway_outbox GROUP BY tenant_id,camera_id ON CONFLICT DO NOTHING;
   INSERT INTO gateway_schema_migrations(version) VALUES(1);
  END IF;
 END $$;
 DO $$ BEGIN
  IF NOT EXISTS(SELECT 1 FROM gateway_schema_migrations WHERE version=2) THEN
   INSERT INTO gateway_outbox_totals(id,pending) SELECT true,count(*) FILTER(WHERE state='pending') FROM gateway_outbox ON CONFLICT(id) DO NOTHING;
   INSERT INTO gateway_schema_migrations(version) VALUES(2);
  END IF;
 END $$;
 DO $$ BEGIN
  IF NOT EXISTS(SELECT 1 FROM gateway_schema_migrations WHERE version=3) THEN
   INSERT INTO gateway_outbox_totals_v2(shard_id,pending)
    SELECT shard_id,count(o.seq) FILTER(WHERE o.state='pending')
    FROM generate_series(0,255) AS g(shard_id) LEFT JOIN gateway_outbox o ON (o.seq % 256)=g.shard_id
    GROUP BY shard_id ON CONFLICT(shard_id) DO NOTHING;
   INSERT INTO gateway_schema_migrations(version) VALUES(3);
  END IF;
 END $$;
 CREATE INDEX IF NOT EXISTS gateway_outbox_pending_created_at ON gateway_outbox(created_at) WHERE state='pending';
 CREATE INDEX IF NOT EXISTS gateway_outbox_published_retention ON gateway_outbox(published_at,seq) WHERE state='published' AND published_at IS NOT NULL;
 """,c,tx);await q.ExecuteNonQueryAsync();await tx.CommitAsync();}
 public async Task<EnqueueResult> Enqueue(HomeEvent e,string? traceParent,string? traceState){var tenant=e.TenantId??throw new InvalidOperationException("Event tenant is required.");var payload=JsonSerializer.Serialize(e);await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="WITH inserted AS (INSERT INTO gateway_outbox(tenant_id,event_id,camera_id,payload,created_at,traceparent,tracestate) VALUES(@tenant,@id,@camera,@payload,@at,@parent,@state) ON CONFLICT(tenant_id,event_id) DO NOTHING RETURNING seq,tenant_id,camera_id), camera_stats AS (INSERT INTO gateway_outbox_stats(tenant_id,camera_id,pending,published) SELECT tenant_id,camera_id,1,0 FROM inserted ON CONFLICT(tenant_id,camera_id) DO UPDATE SET pending=gateway_outbox_stats.pending+1 RETURNING tenant_id) INSERT INTO gateway_outbox_totals_v2(shard_id,pending) SELECT (seq % 256)::integer,1 FROM inserted ON CONFLICT(shard_id) DO UPDATE SET pending=gateway_outbox_totals_v2.pending+1 RETURNING shard_id";q.Parameters.AddWithValue("@tenant",tenant);q.Parameters.AddWithValue("@id",e.EventId);q.Parameters.AddWithValue("@camera",e.CameraId);q.Parameters.AddWithValue("@payload",payload);q.Parameters.AddWithValue("@at",DateTimeOffset.UtcNow.ToString("O"));q.Parameters.AddWithValue("@parent",(object?)traceParent??DBNull.Value);q.Parameters.AddWithValue("@state",(object?)traceState??DBNull.Value);if(await q.ExecuteScalarAsync() is not null)return EnqueueResult.Inserted;await using var existing=c.CreateCommand();existing.CommandText="SELECT payload FROM gateway_outbox WHERE tenant_id=@tenant AND event_id=@id";existing.Parameters.AddWithValue("@tenant",tenant);existing.Parameters.AddWithValue("@id",e.EventId);return (string?)await existing.ExecuteScalarAsync()==payload?EnqueueResult.Duplicate:EnqueueResult.Conflict;}
 public async Task<GatewayEventStatus?> EventStatus(string tenant,string id){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="SELECT event_id,state,created_at,published_at FROM gateway_outbox WHERE tenant_id=@tenant AND event_id=@id";q.Parameters.AddWithValue("@tenant",tenant);q.Parameters.AddWithValue("@id",id);await using var r=await q.ExecuteReaderAsync();return await r.ReadAsync()?new(r.GetString(0),r.GetString(1),DateTimeOffset.Parse(r.GetString(2)),r.IsDBNull(3)?null:DateTimeOffset.Parse(r.GetString(3))):null;}
 public async Task SetPaused(string tenant,bool value){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="INSERT INTO gateway_settings(tenant_id,key,value) VALUES(@tenant,'paused',@value) ON CONFLICT(tenant_id,key) DO UPDATE SET value=excluded.value";q.Parameters.AddWithValue("@tenant",tenant);q.Parameters.AddWithValue("@value",value?"true":"false");await q.ExecuteNonQueryAsync();}
 public async Task<bool> PublishNextAsync(Func<QueuedEvent,CancellationToken,Task> publish,CancellationToken stop){
  await using var c=await Open();await using var tx=await c.BeginTransactionAsync(stop);
  await using var q=new NpgsqlCommand("SELECT o.seq,o.tenant_id,o.event_id,o.camera_id,o.payload,o.traceparent,o.tracestate FROM gateway_outbox o LEFT JOIN gateway_settings s ON s.tenant_id=o.tenant_id AND s.key='paused' WHERE o.state='pending' AND COALESCE(s.value,'false')<>'true' AND NOT EXISTS(SELECT 1 FROM gateway_outbox earlier WHERE earlier.tenant_id=o.tenant_id AND earlier.camera_id=o.camera_id AND earlier.state='pending' AND earlier.seq<o.seq) ORDER BY o.seq LIMIT 1 FOR UPDATE OF o SKIP LOCKED",c,tx);
  QueuedEvent? item;await using(var r=await q.ExecuteReaderAsync(stop)){item=await r.ReadAsync(stop)?new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:r.GetString(6)):null;}
  if(item is null){await tx.RollbackAsync(stop);return false;}
  await publish(item,stop);
  await using var update=new NpgsqlCommand("UPDATE gateway_outbox SET state='published',published_at=@at,traceparent=NULL,tracestate=NULL WHERE seq=@seq AND state='pending'",c,tx);
  update.Parameters.AddWithValue("@at",DateTimeOffset.UtcNow.ToString("O"));update.Parameters.AddWithValue("@seq",item.Sequence);
  if(await update.ExecuteNonQueryAsync(stop)!=1)throw new InvalidOperationException("Locked gateway outbox row changed before commit.");
  await using var stats=new NpgsqlCommand("UPDATE gateway_outbox_stats SET pending=pending-1,published=published+1,last_published_at=@at::timestamptz WHERE tenant_id=@tenant AND camera_id=@camera AND pending>0",c,tx);
  stats.Parameters.AddWithValue("@at",DateTimeOffset.UtcNow.ToString("O"));stats.Parameters.AddWithValue("@tenant",item.TenantId);stats.Parameters.AddWithValue("@camera",item.CameraId);
  if(await stats.ExecuteNonQueryAsync(stop)!=1)throw new InvalidOperationException("Gateway outbox counters are inconsistent with the claimed row.");
  await using var totals=new NpgsqlCommand("UPDATE gateway_outbox_totals_v2 SET pending=pending-1 WHERE shard_id=@shard AND pending>0",c,tx);
  totals.Parameters.AddWithValue("@shard",(int)(item.Sequence%256));
  if(await totals.ExecuteNonQueryAsync(stop)!=1)throw new InvalidOperationException("Gateway total outbox counter is inconsistent with the claimed row.");
  await tx.CommitAsync(stop);return true;
 }
 public async Task<(long Pending,double OldestAgeSeconds)> OutboxBacklog(){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="SELECT COALESCE((SELECT sum(pending)::bigint FROM gateway_outbox_totals_v2),0::bigint),(SELECT min(created_at) FROM gateway_outbox WHERE state='pending')";await using var r=await q.ExecuteReaderAsync();await r.ReadAsync();var pending=r.GetInt64(0);if(r.IsDBNull(1))return(pending,0);var created=DateTimeOffset.Parse(r.GetString(1),System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.RoundtripKind);return(pending,Math.Max(0,(DateTimeOffset.UtcNow-created).TotalSeconds));}
 public async Task<GatewayStatus> Status(string tenant,GatewayState state){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="SELECT COALESCE((SELECT sum(pending) FROM gateway_outbox_stats WHERE tenant_id=@tenant),0),COALESCE((SELECT sum(published) FROM gateway_outbox_stats WHERE tenant_id=@tenant),0),(SELECT value FROM gateway_settings WHERE tenant_id=@tenant AND key='paused'),(SELECT max(last_published_at) FROM gateway_outbox_stats WHERE tenant_id=@tenant)";q.Parameters.AddWithValue("@tenant",tenant);await using var r=await q.ExecuteReaderAsync();await r.ReadAsync();var (broker,check,error)=state.Read();return new(r.GetInt64(0),r.GetInt64(1),!r.IsDBNull(2)&&r.GetString(2)=="true",broker,check,r.IsDBNull(3)?null:r.GetFieldValue<DateTimeOffset>(3),error);}
}
sealed class GatewayPublisher(GatewayStore store, GatewayState state, ILogger<GatewayPublisher> log) : BackgroundService {
 protected override async Task ExecuteAsync(CancellationToken stop){
  var concurrency=ConcurrencyLimits.Read("GATEWAY_PUBLISH_CONCURRENCY",1,1,8);
  var pool=int.TryParse(Environment.GetEnvironmentVariable("DB_POOL_MAX"),out var configuredPool)?Math.Clamp(configuredPool,1,100):10;
  if(concurrency>pool)throw new InvalidOperationException("GATEWAY_PUBLISH_CONCURRENCY cannot exceed DB_POOL_MAX. Each publisher holds its own database connection during Kafka publish.");
  var brokers=Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP")??"localhost:9092";
  var configuredDelay = Environment.GetEnvironmentVariable("GATEWAY_PUBLISH_INTERVAL_MS") ?? "0";
  if (!int.TryParse(configuredDelay, out var intervalMs) || intervalMs is < 0 or > 60000)
   throw new InvalidOperationException("GATEWAY_PUBLISH_INTERVAL_MS must be between 0 and 60000.");
  using var producer=new ProducerBuilder<string,string>(new ProducerConfig{BootstrapServers=brokers,Acks=Acks.All,EnableIdempotence=true,MessageTimeoutMs=10000}).Build();
  using var admin=new AdminClientBuilder(new AdminClientConfig{BootstrapServers=brokers,SocketTimeoutMs=2000}).Build();
  var loops=new Task[concurrency+1];
  loops[0]=MonitorAsync(admin,store,state,stop);
  for(var i=0;i<concurrency;i++)loops[i+1]=PublishLoop(store,state,producer,intervalMs,log,stop);
  try{await Task.WhenAll(loops);}
  catch(OperationCanceledException) when(stop.IsCancellationRequested){}
 }
 static async Task PublishLoop(GatewayStore store,GatewayState state,IProducer<string,string> producer,int intervalMs,ILogger log,CancellationToken stop){
  while(!stop.IsCancellationRequested)try {
   bool published;
   Observability.GatewayPublishActive(1);
   try{
    published=await store.PublishNextAsync(async(item,token)=>{
     var e=JsonSerializer.Deserialize<HomeEvent>(item.Payload)! with {TenantId=item.TenantId};
     ActivityContext.TryParse(item.TraceParent,item.TraceState,out var parent);
     using var activity=Observability.Events.StartActivity("homesentinel.event.publish",ActivityKind.Producer,parent);
     activity?.SetTag("messaging.system","kafka");activity?.SetTag("messaging.destination.name","home-events");
     var headers=new Headers();if(activity is not null){headers.Add("traceparent",System.Text.Encoding.UTF8.GetBytes(activity.Id!));if(!string.IsNullOrEmpty(activity.TraceStateString))headers.Add("tracestate",System.Text.Encoding.UTF8.GetBytes(activity.TraceStateString));}
     await producer.ProduceAsync("home-events",new Message<string,string>{Key=HomeSecurity.PartitionKey(item.TenantId,e.CameraId),Value=JsonSerializer.Serialize(e),Headers=headers},token);
    },stop);
   }finally{Observability.GatewayPublishActive(-1);}
   if(!published){await Task.Delay(1000,stop);continue;}
   Observability.Published();state.Checked(true);
   if (intervalMs > 0) await Task.Delay(intervalMs, stop);
  }catch(OperationCanceledException) when(stop.IsCancellationRequested){break;}
   catch(Exception ex){Observability.PublishError();state.Checked(false,"Chưa gửi được event; gateway sẽ thử lại.");log.LogWarning(ex,"Gateway delivery failed; event remains in PostgreSQL outbox");try{await Task.Delay(2000,stop);}catch(OperationCanceledException){break;}}
 }
 static async Task MonitorAsync(IAdminClient admin,GatewayStore store,GatewayState state,CancellationToken stop){
  var nextBacklog=DateTime.MinValue;
  while(!stop.IsCancellationRequested){
   try{var metadata=admin.GetMetadata(TimeSpan.FromSeconds(2));state.Checked(metadata.Brokers.Count>0);}
   catch(Exception){state.Checked(false,"Không kết nối được Kafka.");}
   if(DateTime.UtcNow>=nextBacklog){
    try{var backlog=await store.OutboxBacklog();Observability.GatewayOutboxBacklog(backlog.Pending,backlog.OldestAgeSeconds);}catch(Exception){}
    nextBacklog=DateTime.UtcNow.AddSeconds(15);
   }
   try{await Task.Delay(5000,stop);}catch(OperationCanceledException){break;}
  }
 }
}
static class GatewayProxy {
 public static void MapGatewayProxy(this WebApplication app){
  app.MapGet("/api/gateway/status",(HttpContext ctx,IHttpClientFactory clients)=>Forward(clients,HttpMethod.Get,"status?tenantId="+Uri.EscapeDataString(ctx.User.FindFirst("tenant_id")!.Value),null));
  app.MapGet("/api/gateway/events/{id}",(string id,HttpContext ctx,IHttpClientFactory clients)=>Forward(clients,HttpMethod.Get,"events/"+Uri.EscapeDataString(id)+"?tenantId="+Uri.EscapeDataString(ctx.User.FindFirst("tenant_id")!.Value),null));
  app.MapPost("/api/gateway/events",async (HomeEvent input,HttpContext ctx,IHttpClientFactory clients,EarlyWarnings live)=>{
   if(!IdentityEndpoints.CanWrite(ctx.User))return Results.StatusCode(403);
   var tenant=ctx.User.FindFirst("tenant_id")!.Value;
   var e=input with {TenantId=tenant};
   var camera=ctx.Request.Query["live"]=="1" && e.Type is "person_lingering" or "motion_detected";
   if(camera)e=e with {OccurredAt=DateTimeOffset.UtcNow};
   var result=await Forward(clients,HttpMethod.Post,"events",e);
   if(camera&&result is IStatusCodeHttpResult {StatusCode:202})
    await live.Accepted(new(tenant,e.CameraId),e.Type);
   return result;
  });
  app.MapPut("/api/gateway/connection",(GatewayControl input,HttpContext ctx,IHttpClientFactory clients)=>IdentityEndpoints.IsOwner(ctx.User)?Forward(clients,HttpMethod.Put,"connection?tenantId="+Uri.EscapeDataString(ctx.User.FindFirst("tenant_id")!.Value),input):Task.FromResult<IResult>(Results.StatusCode(403)));
 }
 internal static async Task<IResult> Forward(IHttpClientFactory clients,HttpMethod method,string path,object? body){try{using var request=new HttpRequestMessage(method,path);if(body is not null)request.Content=JsonContent.Create(body);using var response=await clients.CreateClient("gateway").SendAsync(request);return Results.Content(await response.Content.ReadAsStringAsync(),"application/json",statusCode:(int)response.StatusCode);}catch(HttpRequestException){return Results.Json(new {message="Không kết nối được gateway cục bộ."},statusCode:503);}catch(TaskCanceledException){return Results.Json(new {message="Gateway không phản hồi."},statusCode:503);}}
}
