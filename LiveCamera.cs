using Microsoft.Extensions.Caching.Memory;

record LiveMessage(string? Id=null,string? Sdp=null,bool Stop=false);
static class LiveCamera {
    public const string DevicePath="/api/guard/device/live";
    sealed record Session(string Id,string Offer,string? Answer);
    // One short-lived viewer lease per tenant/camera, single API instance.
    static readonly MemoryCache sessions=new(new MemoryCacheOptions{SizeLimit=128});
    static readonly object gate=new();
    static void Save(GuardDeviceIdentity key,Session value) =>
        sessions.Set(key,value,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromSeconds(24)));
    static object[] Ice(){
        var url=Environment.GetEnvironmentVariable("LIVE_ICE_URL");
        if(string.IsNullOrEmpty(url))return [];
        return [new {urls=url,username=Environment.GetEnvironmentVariable("LIVE_ICE_USER")??"",
            credential=Environment.GetEnvironmentVariable("LIVE_ICE_PASSWORD")??""}];
    }
    static bool Valid(string s)=>s.Length<=40000 && s.StartsWith("v=0") && s.Contains("m=video ") && !s.Contains("m=audio ") && !s.Contains("m=application ");
    internal static IResult Exchange(GuardDeviceIdentity key,LiveMessage msg,bool owner){
        if(msg.Sdp!=null && !Valid(msg.Sdp))return Results.BadRequest();
        lock(gate){
            var current=sessions.Get<Session>(key);
            if(owner){
                if(msg.Sdp!=null){
                    current=new(Guid.NewGuid().ToString("N"),msg.Sdp,null);
                    Save(key,current);
                }else if(current==null || current.Id!=msg.Id)return Results.NotFound();
                else if(msg.Stop){sessions.Remove(key);return Results.NoContent();}
                else Save(key,current);
                return Results.Ok(new {current.Id,sdp=current.Answer});
            }
            if(current==null)return Results.Ok(new {});
            if(msg.Sdp!=null){
                if(current.Id!=msg.Id)return Results.Conflict();
                // Camera polls must never renew an absent viewer's lease.
                current=current with {Answer=msg.Sdp};
                Save(key,current);
            }
            return Results.Ok(new {current.Id,sdp=current.Offer,ice=Ice()});
        }
    }
    public static void MapLiveCamera(this WebApplication app){
        app.MapPost("/api/guard/watch/{camera}",(string camera,LiveMessage msg,HttpContext ctx)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!IdentityEndpoints.IsOwner(ctx.User))return Results.StatusCode(403);
            if(camera is not ("gate" or "front" or "back"))return Results.BadRequest();
            if(msg.Id==null && msg.Sdp==null)return Results.Ok(new {ice=Ice()});
            return Exchange(new(ctx.User.FindFirst("tenant_id")!.Value,camera),msg,true);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(50000));
        app.MapPost(DevicePath,async (LiveMessage msg,HttpContext ctx,GuardSettings settings,DistributedQuota quota)=>{
            ctx.Response.Headers.CacheControl="no-store";
            if(!(await quota.ConsumeNightAsync(quota.ClientIp(ctx))).Allowed)return Results.StatusCode(429);
            var device=await settings.ResolveDevice(GuardCameraEndpoints.DeviceToken(ctx));
            return device==null?Results.Unauthorized():Exchange(device,msg,false);
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(50000));
    }
}
