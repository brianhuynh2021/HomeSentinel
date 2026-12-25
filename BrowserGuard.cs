using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using StackExchange.Redis;

// Opaque, non-renewable capability. Never accepted as a portal bearer token.
sealed record BrowserGuard(string Tenant,string Camera,string UserId,int Version,DateTimeOffset Until) {
    public const string Photo="/api/guard/watch-photo";
    public const string Stop="/api/guard/watch-stop";
    internal static readonly TimeSpan Lifetime=TimeSpan.FromHours(12);
    static string Key(byte[] token)=>"guard:browser:"+Convert.ToHexString(SHA256.HashData(token));
    internal static string? ReadKey(string header){
        if(!header.StartsWith("Guard ",StringComparison.Ordinal) || header.Length!=70)return null;
        try{return Key(Convert.FromHexString(header[6..]));}
        catch(FormatException){return null;}
    }
    internal static BrowserGuard? Create(ClaimsPrincipal user,string camera,DateTimeOffset now){
        if(!IdentityEndpoints.CanWrite(user) || camera is not ("front" or "gate" or "back")
            || user.FindFirst("tenant_id")?.Value is not string tenant
            || user.FindFirst(ClaimTypes.NameIdentifier)?.Value is not string id
            || !int.TryParse(user.FindFirst("auth_version")?.Value,out int version))return null;
        return new(tenant,camera,id,version,now+Lifetime);
    }
    internal bool Allows(string camera,DateTimeOffset now)=>Camera==camera && now<Until;

    public static void Map(WebApplication app){
        app.MapPost("/api/guard/watch-start/{camera}",async (string camera,HttpContext ctx,IConnectionMultiplexer redis)=>{
            var lease=Create(ctx.User,camera,DateTimeOffset.UtcNow);
            if(lease==null)return Results.StatusCode(403);
            var token=RandomNumberGenerator.GetBytes(32);
            ctx.Response.Headers.CacheControl="no-store";
            try {
                await redis.GetDatabase().StringSetAsync(Key(token),JsonSerializer.Serialize(lease),Lifetime);
                return Results.Ok(new {token=Convert.ToHexString(token),expiresAt=lease.Until});
            } catch(RedisException){return Results.StatusCode(503);}
        });
        app.MapPost(Stop,async (HttpContext ctx,IConnectionMultiplexer redis)=>{
            var key=ReadKey(ctx.Request.Headers.Authorization.ToString());
            if(key==null)return Results.Unauthorized();
            await redis.GetDatabase().KeyDeleteAsync(key);
            return Results.NoContent();
        });
        app.MapPost(Photo,async (HttpContext ctx,IConnectionMultiplexer redis,DistributedQuota quota,
                GuardSettings settings,IGuardMailer mailer)=>{
            var key=ReadKey(ctx.Request.Headers.Authorization.ToString());
            if(key==null)return Results.Unauthorized();
            var value=await redis.GetDatabase().StringGetAsync(key);
            if(!value.HasValue)return Results.Unauthorized();
            var lease=JsonSerializer.Deserialize<BrowserGuard>(value.ToString());
            if(lease==null || !lease.Allows(ctx.Request.Query["camera"].ToString(),DateTimeOffset.UtcNow)
                || !await quota.IsAuthVersionCurrentAsync(lease.UserId,lease.Version))return Results.Unauthorized();
            if(!(await quota.ConsumeTenantAsync(lease.Tenant)).Allowed)return Results.StatusCode(429);
            return await GuardCameraEndpoints.SendPhoto(ctx,lease.Tenant,settings,mailer,redis);
        });
    }
}
