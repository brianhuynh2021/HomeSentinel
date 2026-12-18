using Npgsql;

record EvidenceRow(Guid Id,string Camera,string Reason,DateTime CreatedAt,bool HasClip);

// Short, opt-in incident captures. No media in Kafka, notifications, or public URLs.
sealed class EvidenceStore(Database db) {
 public async Task Initialize(){
  await using var c=await db.Open();
  await using var q=new NpgsqlCommand("""
   SELECT pg_advisory_xact_lock(918296);
   CREATE TABLE IF NOT EXISTS guard_evidence(
     id uuid PRIMARY KEY, tenant_id text NOT NULL,camera_id text NOT NULL,reason text NOT NULL,
     created_at timestamptz NOT NULL DEFAULT clock_timestamp(), photo bytea NOT NULL,clip bytea, mime text,
     FOREIGN KEY(tenant_id,camera_id) REFERENCES tenant_home_cameras(tenant_id,camera_id) ON DELETE CASCADE);
   CREATE INDEX IF NOT EXISTS evidence_recent ON guard_evidence(tenant_id,created_at DESC);
   CREATE INDEX IF NOT EXISTS evidence_expiry ON guard_evidence(created_at)
   """,c);
  await q.ExecuteNonQueryAsync();
 }
 public async Task<Guid> Save(GuardDeviceIdentity device,string reason,byte[] jpeg,byte[] clip,string? mime){
  await using var c=await db.Open();
  await using var tx=await c.BeginTransactionAsync();
  // Serialize retention across cameras and API replicas for this household.
  await using(var l=new NpgsqlCommand("SELECT pg_advisory_xact_lock(918297,hashtext(@tenant))",c,tx)){
   l.Parameters.AddWithValue("tenant",device.TenantId);
   await l.ExecuteNonQueryAsync();
  }
  var id=Guid.NewGuid();
  await using var q=new NpgsqlCommand("""
   INSERT INTO guard_evidence(id,tenant_id,camera_id,reason,photo,clip,mime)
   VALUES(@id,@tenant,@camera,@reason,@photo,NULLIF(@clip,''::bytea),NULLIF(@mime,''));
   DELETE FROM guard_evidence WHERE tenant_id=@tenant AND id IN
    (SELECT id FROM guard_evidence WHERE tenant_id=@tenant ORDER BY created_at DESC,id DESC OFFSET 12)
   """,c,tx);
  q.Parameters.AddWithValue("id",id);
  q.Parameters.AddWithValue("tenant",device.TenantId);
  q.Parameters.AddWithValue("camera",device.CameraId);
  q.Parameters.AddWithValue("reason",reason);
  q.Parameters.AddWithValue("photo",jpeg);
  q.Parameters.AddWithValue("clip",clip);
  q.Parameters.AddWithValue("mime",mime??"");
  await q.ExecuteNonQueryAsync();
  await tx.CommitAsync();
  return id;
 }
 public async Task<List<EvidenceRow>> List(string tenant){
  await using var c=await db.Open();
  await using var q=new NpgsqlCommand("""
   SELECT id,camera_id,reason,created_at,clip IS NOT NULL FROM guard_evidence
   WHERE tenant_id=@tenant AND created_at>now()-interval '24 hours' ORDER BY created_at DESC LIMIT 12
   """,c);
  q.Parameters.AddWithValue("tenant",tenant);
  await using var r=await q.ExecuteReaderAsync();
  List<EvidenceRow> rows=[];
  while(await r.ReadAsync())rows.Add(new(r.GetGuid(0),r.GetString(1),r.GetString(2),r.GetDateTime(3),r.GetBoolean(4)));
  return rows;
 }
 public async Task<(byte[] Bytes,string Mime)?> Read(string tenant,Guid id,bool clip){
  await using var c=await db.Open();
  await using var q=new NpgsqlCommand("""
   SELECT CASE WHEN @clip THEN clip ELSE photo END,CASE WHEN @clip THEN mime ELSE 'image/jpeg' END
   FROM guard_evidence WHERE tenant_id=@tenant AND id=@id AND created_at>now()-interval '24 hours'
   """,c);
  q.Parameters.AddWithValue("tenant",tenant);
  q.Parameters.AddWithValue("id",id);
  q.Parameters.AddWithValue("clip",clip);
  await using var r=await q.ExecuteReaderAsync();
  if(!await r.ReadAsync()||r.IsDBNull(0))return null;
  return (r.GetFieldValue<byte[]>(0),r.GetString(1));
 }
 public async Task<bool> Remove(string tenant,Guid id){
  await using var c=await db.Open();
  await using var q=new NpgsqlCommand("DELETE FROM guard_evidence WHERE tenant_id=@tenant AND id=@id",c);
  q.Parameters.AddWithValue("tenant",tenant);
  q.Parameters.AddWithValue("id",id);
  return await q.ExecuteNonQueryAsync()>0;
 }
 public async Task Purge(){
  await using var c=await db.Open();
  await using var q=new NpgsqlCommand("DELETE FROM guard_evidence WHERE created_at<=now()-interval '24 hours'",c);
  await q.ExecuteNonQueryAsync();
 }
}

sealed class EvidenceCleanup(EvidenceStore store,ILogger<EvidenceCleanup> logger):BackgroundService {
 protected override async Task ExecuteAsync(CancellationToken stop){
  using var timer=new PeriodicTimer(TimeSpan.FromMinutes(10));
  do {
   try {await store.Purge();}
   catch(NpgsqlException){logger.LogWarning("Could not expire evidence, will retry");}
  } while(await timer.WaitForNextTickAsync(stop));
 }
}

static class EvidenceEndpoints {
 public const string CameraPath="/api/guard/quick-camera/evidence";
 static string Tenant(HttpContext ctx)=>ctx.User.FindFirst("tenant_id")!.Value;
 public static void Map(WebApplication app){
  var owner=app.MapGroup("/api/guard/evidence");
  owner.AddEndpointFilter(async (context,next)=>IdentityEndpoints.IsOwner(context.HttpContext.User)
    ? await next(context) : Results.StatusCode(403));
  owner.MapGet("/",async (HttpContext ctx,EvidenceStore store)=>Results.Ok(await store.List(Tenant(ctx))));
  owner.MapGet("/{id:guid}/{part}",async (Guid id,string part,HttpContext ctx,EvidenceStore store)=>{
   if(part is not ("photo" or "clip"))return Results.NotFound();
   var item=await store.Read(Tenant(ctx),id,part=="clip");
   ctx.Response.Headers["Content-Security-Policy"]="default-src 'none'; sandbox";
   return item is {} media ? Results.Bytes(media.Bytes,media.Mime) : Results.NotFound();
  });
  owner.MapDelete("/{id:guid}",async (Guid id,HttpContext ctx,EvidenceStore store)=>
   await store.Remove(Tenant(ctx),id)?Results.NoContent():Results.NotFound());
  app.MapPost(CameraPath,async (HttpContext ctx,QuickCameraStore cameras,DistributedQuota quota,EvidenceStore archive)=>{
   if(!(await quota.ConsumeCameraAsync(quota.ClientIp(ctx))).Allowed)return Results.StatusCode(429);
   var device=await cameras.Resolve(QuickCameraEndpoints.Credential(ctx),requireEvidence:true);
   if(device is null)return Results.Unauthorized();
   if(!(await quota.ConsumeTenantAsync(device.TenantId)).Allowed)return Results.StatusCode(429);
   return await Upload(ctx,device,archive);
  });
 }

 // One bounded body holds the JPEG followed by an optional silent clip.
 internal static async Task<IResult> Upload(HttpContext ctx,GuardDeviceIdentity device,EvidenceStore archive){
  var request=ctx.Request;
  var reason=request.Headers["X-Reason"].ToString();
  var mime=request.Headers["X-Clip-Type"].ToString();
  if(reason is not ("person_seen" or "asset_motion" or "motion_detected" or "camera_obstructed" or "camera_moved")
    || request.ContentType!="application/octet-stream" || request.ContentLength is not long n || n is < 4 or > 1000000
    || !int.TryParse(request.Headers["X-Photo-Bytes"],out var split) || split is <4 or >200000 || split>n)
   return Results.BadRequest();
  var photo=new byte[split];
  var clip=new byte[n-split];
  try{
   await request.Body.ReadExactlyAsync(photo,ctx.RequestAborted);
   await request.Body.ReadExactlyAsync(clip,ctx.RequestAborted);
  }catch(EndOfStreamException){return Results.BadRequest();}
  if(photo[0]!=255||photo[1]!=216||photo[^2]!=255||photo[^1]!=217||!ValidClip(clip,mime))return Results.BadRequest();
  return Results.Ok(new {id=await archive.Save(device,reason,photo,clip,mime)});
 }
 internal static bool ValidClip(ReadOnlySpan<byte> clip,string mime)=>mime switch {
  ""=>clip.IsEmpty,
  "video/webm"=>clip.Length>12 && clip.StartsWith((ReadOnlySpan<byte>)[0x1a,0x45,0xdf,0xa3]),
  "video/mp4"=>clip.Length>12 && clip[4..8].SequenceEqual("ftyp"u8),
  _=>false
 };
}
