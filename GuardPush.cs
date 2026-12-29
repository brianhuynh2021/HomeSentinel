using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using OpenTelemetry;

sealed record BrowserKeys(string P256dh,string Auth);
sealed record BrowserPush(string Endpoint,BrowserKeys? Keys=null);
sealed record PushTarget(long Id,Guid Subscription,BrowserPush Browser,int Level,int Attempts);
sealed record PushConfig(string Subject,string PublicKey,string PrivateKey) {
 public static PushConfig Load(){
  var subject=Environment.GetEnvironmentVariable("PUSH_SUBJECT")??"";
  var pub=Environment.GetEnvironmentVariable("PUSH_PUBLIC_KEY")??"";
  var secret=Environment.GetEnvironmentVariable("PUSH_PRIVATE_KEY")??"";
  if(subject.Length+pub.Length+secret.Length==0)return new("","","");
  try{
   if(!Uri.TryCreate(subject,UriKind.Absolute,out var u)||u.Scheme is not ("mailto" or "https"))throw new FormatException();
   var key=PublicPoint(pub);
   using var verify=ECDsa.Create(key);
   key.D=WebEncoders.Base64UrlDecode(secret);
   using var signer=ECDsa.Create(key);
   byte[] challenge=RandomNumberGenerator.GetBytes(32);
   if(!verify.VerifyData(challenge,signer.SignData(challenge,HashAlgorithmName.SHA256),HashAlgorithmName.SHA256))throw new FormatException();
   return new(subject,pub,secret);
  } catch(Exception){throw new InvalidOperationException("Invalid Web Push configuration. Check PUSH_SUBJECT and the VAPID key pair.");}
 }
 internal static ECParameters PublicPoint(string value){
  var p=WebEncoders.Base64UrlDecode(value);
  if(p.Length!=65||p[0]!=4)throw new FormatException();
  return new(){Curve=ECCurve.NamedCurves.nistP256,Q=new(){X=p[1..33],Y=p[33..]}};
 }
 public bool Enabled=>PublicKey.Length>0;
 public override string ToString()=>"Web Push configuration";
}

sealed class PushStore(Database db) {
 // Endpoints are bearer capabilities. Never follow redirects or contact a
 // caller-selected origin. Restrict paths as well as exact provider hosts.
 internal static bool Allowed(string? value){
  if(string.IsNullOrEmpty(value)||value.Length>2048||value.Contains('\\')||
     !Uri.TryCreate(value,UriKind.Absolute,out var uri)||uri.Scheme!="https"||!uri.IsDefaultPort||
     uri.UserInfo!=""||uri.Fragment!=""||uri.Query!=""||!uri.IsWellFormedOriginalString())return false;
  var prefix=uri.IdnHost switch {
   "fcm.googleapis.com"=>"/fcm/send/",
   "web.push.apple.com"=>"/",
   "updates.push.services.mozilla.com"=>"/wpush/v2/",
   _=>null
  };
  return prefix!=null && uri.AbsolutePath.StartsWith(prefix,StringComparison.Ordinal) &&
   uri.AbsolutePath.Length>prefix.Length && !uri.AbsolutePath[prefix.Length..].Contains('/');
 }
 internal static bool Valid(BrowserPush sub){
  if(!Allowed(sub.Endpoint)||sub.Keys is not { P256dh.Length:87, Auth.Length:22 } keys)return false;
  try{
   using var point=ECDsa.Create(PushConfig.PublicPoint(keys.P256dh));
   return WebEncoders.Base64UrlDecode(keys.Auth).Length==16;
  }catch(Exception e) when(e is CryptographicException or FormatException or ArgumentException){return false;}
 }
 public async Task<bool> Change(string tenant,string user,int version,BrowserPush sub,string action){
  await using var c=await db.Open();
  await using var tx=await c.BeginTransactionAsync();
  await using var lockCmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@user,918285))",c,tx);
  lockCmd.Parameters.AddWithValue("user",user);
  await lockCmd.ExecuteNonQueryAsync();
  const string match="tenant_id=@tenant AND user_id=@user AND endpoint=@endpoint";
  var sql=action switch {
   "remove"=>"DELETE FROM guard_subscriptions WHERE "+match,
   "test"=>"INSERT INTO guard_push_queue(subscription,level) SELECT id,-1 FROM guard_subscriptions WHERE "+match+
     " AND version=@version AND NOT EXISTS(SELECT 1 FROM guard_push_queue WHERE subscription=guard_subscriptions.id AND level=-1)",
   "status"=>"SELECT 1 FROM guard_subscriptions WHERE "+match+" AND version=@version",
   "add"=>"""
    INSERT INTO guard_subscriptions(id,tenant_id,user_id,version,endpoint,p256dh,auth)
    SELECT @id,@tenant,@user,@version,@endpoint,@key,@auth
    WHERE (SELECT count(*) FROM guard_subscriptions WHERE tenant_id=@tenant AND user_id=@user)<10
       OR EXISTS(SELECT 1 FROM guard_subscriptions WHERE tenant_id=@tenant AND user_id=@user AND endpoint=@endpoint)
    ON CONFLICT(endpoint) DO UPDATE SET version=@version,p256dh=@key,auth=@auth
      WHERE guard_subscriptions.user_id=@user AND guard_subscriptions.tenant_id=@tenant
    """,
   _=>throw new ArgumentException()
  };
  await using var q=new NpgsqlCommand(sql,c,tx);
  q.Parameters.AddWithValue("tenant",tenant);
  q.Parameters.AddWithValue("user",user);
  q.Parameters.AddWithValue("version",version);
  q.Parameters.AddWithValue("endpoint",sub.Endpoint);
  if(action=="add"){
   q.Parameters.AddWithValue("id",Guid.NewGuid());
   q.Parameters.AddWithValue("key",sub.Keys!.P256dh);
   q.Parameters.AddWithValue("auth",sub.Keys.Auth);
  }
  if(action=="status")return await q.ExecuteScalarAsync()!=null;
  int n=await q.ExecuteNonQueryAsync();
  await tx.CommitAsync();
  return n==1;
 }
 // The returned attempts value is the claim version. A later claim increments it again.
 // The 20 second lease is longer than the 8 second push HTTP timeout.
 internal const string FinishRetrySql="UPDATE guard_push_queue SET due=now()+make_interval(secs=>@delay) WHERE id=@id AND attempts=@attempt";
 internal const string FinishDeleteSql="DELETE FROM guard_push_queue WHERE id=@id AND attempts=@attempt";
 internal const string FinishGoneSql="""
  WITH owned AS (
    DELETE FROM guard_push_queue WHERE id=@id AND attempts=@attempt RETURNING subscription
  )
  DELETE FROM guard_subscriptions s USING owned o WHERE s.id=o.subscription
  """;
 internal const string FinishGoneProbeSql="""
  WITH owned AS (
    DELETE FROM guard_push_queue WHERE id=@id AND attempts=@attempt RETURNING subscription
  ),
  dropped AS (
    DELETE FROM guard_subscriptions s USING owned o WHERE s.id=o.subscription
  )
  SELECT count(*) FROM owned
  """;
 public async Task<List<PushTarget>> Claim(int limit, CancellationToken stop){
  await using var c=await db.Open();
  await using var q=new NpgsqlCommand($"""
   DELETE FROM guard_push_queue WHERE id IN (SELECT id FROM guard_push_queue
     WHERE due<=now() AND (attempts>=3 OR created_at<now()-interval '90 seconds') LIMIT 100);
   WITH batch AS (
     SELECT j.id,s.id AS sub,s.endpoint,s.p256dh,s.auth FROM guard_push_queue j
     JOIN guard_subscriptions s ON s.id=j.subscription
     JOIN auth_memberships m ON m.tenant_id=s.tenant_id AND m.user_id=s.user_id
     JOIN auth_users u ON u.user_id=m.user_id AND NOT u.disabled AND u.token_version=s.version
     WHERE j.due<=now() AND j.created_at>=now()-interval '90 seconds' AND j.attempts<3
     ORDER BY j.level DESC,j.id LIMIT {limit} FOR UPDATE OF j SKIP LOCKED
   )
   UPDATE guard_push_queue j SET due=now()+interval '20 seconds',attempts=attempts+1 FROM batch b
   WHERE j.id=b.id RETURNING j.id,b.sub,b.endpoint,b.p256dh,b.auth,j.level,j.attempts
   """,c);
  var list=new List<PushTarget>();
  await using var r=await q.ExecuteReaderAsync(stop);
  while(await r.ReadAsync(stop))list.Add(new(r.GetInt64(0),r.GetGuid(1),new(r.GetString(2),new(r.GetString(3),r.GetString(4))),r.GetInt32(5),r.GetInt32(6)));
  return list;
 }
 public async Task<bool> Finish(PushTarget job,HttpStatusCode code,CancellationToken stop){
  var gone=code is HttpStatusCode.Gone or HttpStatusCode.NotFound;
  var retry=!gone && (code is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || code>=HttpStatusCode.InternalServerError) && job.Attempts<3;
  await using var c=await db.Open();
  await using var q=new NpgsqlCommand(gone?FinishGoneProbeSql:retry?FinishRetrySql:FinishDeleteSql,c);
  q.Parameters.AddWithValue("id",job.Id);
  q.Parameters.AddWithValue("attempt",job.Attempts);
  q.Parameters.AddWithValue("sub",job.Subscription);
  q.Parameters.AddWithValue("delay",job.Attempts*5);
  bool owned;
  if(gone) owned=Convert.ToInt64(await q.ExecuteScalarAsync(stop)??0)==1;
  else owned=await q.ExecuteNonQueryAsync(stop)==1;
  if(!owned)Observability.PushStale();
  return owned;
 }
 public Task<List<PushTarget>> Claim() => Claim(8, CancellationToken.None);
 public async Task Finish(PushTarget job, HttpStatusCode code) { await Finish(job, code, CancellationToken.None); }
}

sealed class GuardPush(PushConfig config,PushStore store,ILogger<GuardPush> log):BackgroundService {
 internal static async Task<HttpStatusCode> Deliver(PushTarget job,PushConfig keys,HttpClient http,CancellationToken stop){
  if(!PushStore.Valid(job.Browser))return HttpStatusCode.Gone;
  var sub=new PushSubscription{Endpoint=job.Browser.Endpoint};
  sub.SetKey(PushEncryptionKeyName.P256DH,job.Browser.Keys!.P256dh);
  sub.SetKey(PushEncryptionKeyName.Auth,job.Browser.Keys.Auth);
  // Only a severity indicator leaves the server. No address, photos or event details.
  var msg=new PushMessage(System.Text.Json.JsonSerializer.Serialize(new {level=job.Level,id=job.Id})){
   TimeToLive=60,Urgency=PushMessageUrgency.High
  };
  using var auth=new VapidAuthentication(keys.PublicKey,keys.PrivateKey){Subject=keys.Subject};
  var client=new PushServiceClient(http){AutoRetryAfter=false};
  using var scope=SuppressInstrumentationScope.Begin();
  try{
   await client.RequestPushMessageDeliveryAsync(sub,msg,auth,VapidAuthenticationScheme.Vapid,stop);
   return HttpStatusCode.Accepted;
  }catch(PushServiceClientException e){return e.StatusCode;}
  catch(HttpRequestException){return HttpStatusCode.ServiceUnavailable;}
  catch(OperationCanceledException) when(!stop.IsCancellationRequested){return HttpStatusCode.RequestTimeout;}
 }
 protected override async Task ExecuteAsync(CancellationToken stop){
  if(!config.Enabled)return;
  var limit=ConcurrencyLimits.Read("PUSH_WORKER_CONCURRENCY",8,1,8);
  using var http=new HttpClient(new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,PooledConnectionLifetime=TimeSpan.FromMinutes(10)}){Timeout=TimeSpan.FromSeconds(8)};
  while(!stop.IsCancellationRequested){
   List<PushTarget> jobs;
   try{jobs=await store.Claim(limit,stop);}
   catch(OperationCanceledException) when(stop.IsCancellationRequested){return;}
   catch(Exception){log.LogWarning("Push queue temporarily unavailable");try{await Task.Delay(3000,stop);}catch(OperationCanceledException){return;}continue;}
   if(jobs.Count>0)Observability.PushClaimed(jobs.Count);
   if(stop.IsCancellationRequested)return;
   try{
    await Task.WhenAll(jobs.Select(job=>DeliverOne(job,http,stop)));
    if(jobs.Count<limit)await Task.Delay(1000,stop);
   }catch(OperationCanceledException) when(stop.IsCancellationRequested){return;}
  }
 }
 async Task DeliverOne(PushTarget job,HttpClient http,CancellationToken stop){
  try{
   var code=await Deliver(job,config,http,stop);
   if(code!=HttpStatusCode.Accepted)log.LogWarning("Push provider returned {Status}",(int)code);
   var owned=await store.Finish(job,code,stop);
   if(!owned)log.LogWarning("Ignored a stale push completion with status {Status}",(int)code);
  }catch(OperationCanceledException) when(stop.IsCancellationRequested){}
  catch(Exception ex){log.LogWarning("Push job failed ({FailureType})",ex.GetType().Name);}
 }
 public static void Map(WebApplication app){
  app.MapGet("/api/guard/push/key",(PushConfig cfg)=>Results.Ok(new {publicKey=cfg.PublicKey}));
  app.MapPost("/api/guard/push/{action}",async (string action,BrowserPush input,HttpContext ctx,PushConfig cfg,PushStore store)=>{
   if(ctx.User.FindFirst("tenant_id")?.Value is not string tenant ||
      ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value is not string user ||
      !int.TryParse(ctx.User.FindFirst("auth_version")?.Value,out int version))return Results.Unauthorized();
   if(action is not ("add" or "remove" or "status" or "test")||!PushStore.Allowed(input.Endpoint)||
     action=="add"&&!PushStore.Valid(input))return Results.BadRequest();
   if(!cfg.Enabled&&action!="remove")return Results.StatusCode(503);
   var ok=await store.Change(tenant,user,version,input,action);
   if(action=="status")return Results.Ok(new {active=ok});
   if(!ok&&action!="remove")return Results.Conflict(new {message="Không thể đăng ký hoặc gửi thử. Kiểm tra tài khoản và thiết bị."});
   return Results.NoContent();
  });
 }
}
