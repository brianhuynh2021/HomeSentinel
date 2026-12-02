using System.Net.Http.Json;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Data.Sqlite;

static class GatewayApp {
 public static async Task Run(string[] args) {
  var builder=WebApplication.CreateBuilder(args);
  Observability.ConfigureLogging(builder.Logging);
  builder.Services.AddSingleton<GatewayStore>();builder.Services.AddSingleton<GatewayState>();builder.Services.AddHostedService<GatewayPublisher>();
  var app=builder.Build();Observability.Configure(app);await app.Services.GetRequiredService<GatewayStore>().Initialize();
  app.MapGet("/health",()=>Results.Ok(new {status="ok", storage="sqlite"}));
  app.MapGet("/status",async (string tenantId,GatewayStore store,GatewayState state)=>Results.Ok(await store.Status(tenantId,state)));
  app.MapGet("/events/{id}",async (string id,string tenantId,GatewayStore store)=>await store.EventStatus(tenantId,id) is { } status ? Results.Ok(status) : Results.NotFound(new {message="Không tìm thấy event trên gateway."}));
  app.MapPost("/events",async (HomeEvent e,GatewayStore store)=>{
   if(!HomeSecurity.Valid(e)||!new[]{"front","gate","back"}.Contains(e.CameraId)||e.OccurredAt<DateTimeOffset.UtcNow.AddDays(-1)||e.OccurredAt>DateTimeOffset.UtcNow.AddDays(1))return Results.BadRequest(new {message="Event không hợp lệ hoặc camera không tồn tại."});
   var result=await store.Enqueue(e);return result switch { EnqueueResult.Conflict=>Results.Conflict(new {message="Event ID đã được dùng cho nội dung khác."}), EnqueueResult.Duplicate=>Results.Ok(new {eventId=e.EventId,status="already_queued"}), _=>Results.Accepted($"/events/{Uri.EscapeDataString(e.EventId)}",new {eventId=e.EventId,status="queued_locally"}) };
  });
  app.MapPut("/connection",async (GatewayControl input,string tenantId,GatewayStore store)=>{await store.SetPaused(tenantId,input.Paused);return Results.Ok(new {paused=input.Paused});});
  await app.RunAsync();
 }
}
record GatewayControl(bool Paused);
enum EnqueueResult { Inserted,Duplicate,Conflict }
record GatewayStatus(long Pending, long Published, bool Paused, string BrokerState, DateTimeOffset? LastBrokerCheck, DateTimeOffset? LastPublished, string? LastError);
record QueuedEvent(long Sequence, string TenantId, string EventId, string Payload);
record GatewayEventStatus(string EventId, string State, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt);
sealed class GatewayState {
 readonly object sync=new();string brokerState="checking";DateTimeOffset? lastCheck;string? error;
 public void Checked(bool ok,string? message=null){lock(sync){brokerState=ok?"online":"offline";lastCheck=DateTimeOffset.UtcNow;error=message;}}
 public (string,DateTimeOffset?,string?) Read(){lock(sync)return(brokerState,lastCheck,error);}
}
sealed class GatewayStore {
 readonly string connectionString;
 public GatewayStore(){var path=Environment.GetEnvironmentVariable("GATEWAY_DB")??Path.Combine(AppContext.BaseDirectory,"gateway-data","gateway.db");Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);connectionString=new SqliteConnectionStringBuilder{DataSource=path,DefaultTimeout=10}.ToString();}
 async Task<SqliteConnection> Open(){var c=new SqliteConnection(connectionString);await c.OpenAsync();await using var settings=c.CreateCommand();settings.CommandText="PRAGMA busy_timeout=10000; PRAGMA synchronous=FULL;";await settings.ExecuteNonQueryAsync();return c;}
 public async Task Initialize(){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="""
 PRAGMA journal_mode=WAL;
 CREATE TABLE IF NOT EXISTS outbox(seq INTEGER PRIMARY KEY AUTOINCREMENT, event_id TEXT NOT NULL UNIQUE, payload TEXT NOT NULL, state TEXT NOT NULL DEFAULT 'pending', created_at TEXT NOT NULL, published_at TEXT);
 CREATE INDEX IF NOT EXISTS outbox_pending ON outbox(state,seq);
 CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
 INSERT OR IGNORE INTO settings VALUES('paused','false');
 CREATE TABLE IF NOT EXISTS tenant_outbox(seq INTEGER PRIMARY KEY AUTOINCREMENT,tenant_id TEXT NOT NULL,event_id TEXT NOT NULL,payload TEXT NOT NULL,state TEXT NOT NULL DEFAULT 'pending',created_at TEXT NOT NULL,published_at TEXT,UNIQUE(tenant_id,event_id));
 CREATE INDEX IF NOT EXISTS tenant_outbox_pending ON tenant_outbox(state,seq);
 CREATE TABLE IF NOT EXISTS tenant_settings(tenant_id TEXT NOT NULL,key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(tenant_id,key));
 INSERT INTO tenant_outbox(tenant_id,event_id,payload,state,created_at,published_at) SELECT 'local-demo',event_id,payload,state,created_at,published_at FROM outbox WHERE true ON CONFLICT DO NOTHING;
 INSERT INTO tenant_settings(tenant_id,key,value) SELECT 'local-demo',key,value FROM settings WHERE true ON CONFLICT DO NOTHING;
 """;await q.ExecuteNonQueryAsync();}
 public async Task<EnqueueResult> Enqueue(HomeEvent e){var tenant=e.TenantId??throw new InvalidOperationException("Event tenant is required.");var payload=JsonSerializer.Serialize(e);await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="INSERT INTO tenant_outbox(tenant_id,event_id,payload,created_at) VALUES($tenant,$id,$payload,$at) ON CONFLICT(tenant_id,event_id) DO NOTHING";q.Parameters.AddWithValue("$tenant",tenant);q.Parameters.AddWithValue("$id",e.EventId);q.Parameters.AddWithValue("$payload",payload);q.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));if(await q.ExecuteNonQueryAsync()>0)return EnqueueResult.Inserted;await using var existing=c.CreateCommand();existing.CommandText="SELECT payload FROM tenant_outbox WHERE tenant_id=$tenant AND event_id=$id";existing.Parameters.AddWithValue("$tenant",tenant);existing.Parameters.AddWithValue("$id",e.EventId);return (string?)await existing.ExecuteScalarAsync()==payload?EnqueueResult.Duplicate:EnqueueResult.Conflict;}
 public async Task<GatewayEventStatus?> EventStatus(string tenant,string id){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="SELECT event_id,state,created_at,published_at FROM tenant_outbox WHERE tenant_id=$tenant AND event_id=$id";q.Parameters.AddWithValue("$tenant",tenant);q.Parameters.AddWithValue("$id",id);await using var r=await q.ExecuteReaderAsync();return await r.ReadAsync()?new(r.GetString(0),r.GetString(1),DateTimeOffset.Parse(r.GetString(2)),r.IsDBNull(3)?null:DateTimeOffset.Parse(r.GetString(3))):null;}
 public async Task<bool> Paused(string tenant){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="SELECT value FROM tenant_settings WHERE tenant_id=$tenant AND key='paused'";q.Parameters.AddWithValue("$tenant",tenant);return (string?)await q.ExecuteScalarAsync()=="true";}
 public async Task SetPaused(string tenant,bool value){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="INSERT INTO tenant_settings(tenant_id,key,value) VALUES($tenant,'paused',$value) ON CONFLICT(tenant_id,key) DO UPDATE SET value=excluded.value";q.Parameters.AddWithValue("$tenant",tenant);q.Parameters.AddWithValue("$value",value?"true":"false");await q.ExecuteNonQueryAsync();}
 public async Task<QueuedEvent?> Next(){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="SELECT o.seq,o.tenant_id,o.event_id,o.payload FROM tenant_outbox o LEFT JOIN tenant_settings s ON s.tenant_id=o.tenant_id AND s.key='paused' WHERE o.state='pending' AND COALESCE(s.value,'false')<>'true' ORDER BY o.seq LIMIT 1";await using var r=await q.ExecuteReaderAsync();return await r.ReadAsync()?new(r.GetInt64(0),r.GetString(1),r.GetString(2),r.GetString(3)):null;}
 public async Task MarkPublished(long seq){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="UPDATE tenant_outbox SET state='published',published_at=$at WHERE seq=$seq AND state='pending'";q.Parameters.AddWithValue("$at",DateTimeOffset.UtcNow.ToString("O"));q.Parameters.AddWithValue("$seq",seq);await q.ExecuteNonQueryAsync();}
 public async Task<GatewayStatus> Status(string tenant,GatewayState state){await using var c=await Open();await using var q=c.CreateCommand();q.CommandText="SELECT (SELECT count(*) FROM tenant_outbox WHERE tenant_id=$tenant AND state='pending'),(SELECT count(*) FROM tenant_outbox WHERE tenant_id=$tenant AND state='published'),(SELECT value FROM tenant_settings WHERE tenant_id=$tenant AND key='paused'),(SELECT max(published_at) FROM tenant_outbox WHERE tenant_id=$tenant)";q.Parameters.AddWithValue("$tenant",tenant);await using var r=await q.ExecuteReaderAsync();await r.ReadAsync();var (broker,check,error)=state.Read();return new(r.GetInt64(0),r.GetInt64(1),!r.IsDBNull(2)&&r.GetString(2)=="true",broker,check,r.IsDBNull(3)?null:DateTimeOffset.Parse(r.GetString(3)),error);}
}
sealed class GatewayPublisher(GatewayStore store, GatewayState state, ILogger<GatewayPublisher> log) : BackgroundService {
 protected override async Task ExecuteAsync(CancellationToken stop){var brokers=Environment.GetEnvironmentVariable("KAFKA_BOOTSTRAP")??"localhost:9092";
  using var producer=new ProducerBuilder<string,string>(new ProducerConfig{BootstrapServers=brokers,Acks=Acks.All,EnableIdempotence=true,MessageTimeoutMs=10000}).Build();using var admin=new AdminClientBuilder(new AdminClientConfig{BootstrapServers=brokers,SocketTimeoutMs=2000}).Build();var nextCheck=DateTime.MinValue;
  while(!stop.IsCancellationRequested)try {
   if(DateTime.UtcNow>=nextCheck){try{var metadata=admin.GetMetadata(TimeSpan.FromSeconds(2));state.Checked(metadata.Brokers.Count>0);}catch(Exception){state.Checked(false,"Không kết nối được Kafka.");}nextCheck=DateTime.UtcNow.AddSeconds(5);}
   var item=await store.Next();if(item is null){await Task.Delay(1000,stop);continue;}
   var e=JsonSerializer.Deserialize<HomeEvent>(item.Payload)! with {TenantId=item.TenantId};
   await producer.ProduceAsync("home-events",new Message<string,string>{Key=$"{item.TenantId}:{e.CameraId}",Value=JsonSerializer.Serialize(e)},stop);
   await store.MarkPublished(item.Sequence);Observability.Published();state.Checked(true);
  }catch(OperationCanceledException) when(stop.IsCancellationRequested){break;}catch(Exception ex){Observability.PublishError();state.Checked(false,"Chưa gửi được event; gateway sẽ thử lại.");log.LogWarning(ex,"Gateway delivery failed; event remains in local outbox");await Task.Delay(2000,stop);}
 }
}
static class GatewayProxy {
 public static void MapGatewayProxy(this WebApplication app){
  app.MapGet("/api/gateway/status",(HttpContext ctx,IHttpClientFactory clients)=>Forward(clients,HttpMethod.Get,"status?tenantId="+Uri.EscapeDataString(ctx.User.FindFirst("tenant_id")!.Value),null));
  app.MapGet("/api/gateway/events/{id}",(string id,HttpContext ctx,IHttpClientFactory clients)=>Forward(clients,HttpMethod.Get,"events/"+Uri.EscapeDataString(id)+"?tenantId="+Uri.EscapeDataString(ctx.User.FindFirst("tenant_id")!.Value),null));
  app.MapPost("/api/gateway/events",(HomeEvent input,HttpContext ctx,IHttpClientFactory clients)=>IdentityEndpoints.CanWrite(ctx.User)?Forward(clients,HttpMethod.Post,"events",input with {TenantId=ctx.User.FindFirst("tenant_id")!.Value}):Task.FromResult<IResult>(Results.StatusCode(403)));
  app.MapPut("/api/gateway/connection",(GatewayControl input,HttpContext ctx,IHttpClientFactory clients)=>IdentityEndpoints.IsOwner(ctx.User)?Forward(clients,HttpMethod.Put,"connection?tenantId="+Uri.EscapeDataString(ctx.User.FindFirst("tenant_id")!.Value),input):Task.FromResult<IResult>(Results.StatusCode(403)));
 }
 static async Task<IResult> Forward(IHttpClientFactory clients,HttpMethod method,string path,object? body){try{using var request=new HttpRequestMessage(method,path);if(body is not null)request.Content=JsonContent.Create(body);using var response=await clients.CreateClient("gateway").SendAsync(request);return Results.Content(await response.Content.ReadAsStringAsync(),"application/json",statusCode:(int)response.StatusCode);}catch(HttpRequestException){return Results.Json(new {message="Không kết nối được gateway cục bộ."},statusCode:503);}catch(TaskCanceledException){return Results.Json(new {message="Gateway không phản hồi."},statusCode:503);}}
}
