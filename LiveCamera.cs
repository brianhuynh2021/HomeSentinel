using System.Text.Json;
using StackExchange.Redis;

record LiveMessage(string? Id = null, string? Sdp = null, bool Stop = false);
static class LiveCamera {
    public const string DevicePath = "/api/guard/device/live";
    internal static readonly TimeSpan Lease = TimeSpan.FromSeconds(24);
    const string Script = """
        local cur = redis.call('GET', KEYS[1])
        if cur == false then cur = '' end
        if cur ~= ARGV[2] then return 0 end
        local op = ARGV[1]
        if op == 'put' then
          redis.call('SET', KEYS[1], ARGV[3], 'PX', ARGV[4])
          return 1
        end
        if cur == '' then return 0 end
        if op == 'renew' then
          redis.call('PEXPIRE', KEYS[1], ARGV[4])
          return 1
        end
        if op == 'delete' then
          redis.call('DEL', KEYS[1])
          return 1
        end
        if op == 'answer' then
          local pttl = redis.call('PTTL', KEYS[1])
          if pttl < 1 then return 0 end
          redis.call('SET', KEYS[1], ARGV[3], 'PX', pttl)
          return 1
        end
        return 0
        """;
    sealed record Session(string Id, string Offer, string? Answer);
    internal enum LiveOp { None, Put, Renew, Delete, Answer }
    internal readonly record struct LiveAction(LiveOp Op, string Expected, string? Next, IResult Result);
    internal interface ILiveBackend {
        Task<string?> Get(string key);
        Task<bool> Apply(string key, LiveAction action, TimeSpan ttl);
    }
    internal sealed class RedisLiveBackend(IDatabase db) : ILiveBackend {
        public async Task<string?> Get(string key) {
            var value = await db.StringGetAsync(key);
            return value.IsNullOrEmpty ? null : value.ToString();
        }
        public async Task<bool> Apply(string key, LiveAction action, TimeSpan ttl) {
            if (action.Op == LiveOp.None) return true;
            var op = action.Op switch {
                LiveOp.Put => "put", LiveOp.Renew => "renew", LiveOp.Delete => "delete", LiveOp.Answer => "answer",
                _ => throw new InvalidOperationException("Unknown live session operation.")
            };
            var ms = ((long)ttl.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return (long)await db.ScriptEvaluateAsync(Script, [key], [op, action.Expected, action.Next ?? "", ms]) == 1;
        }
    }
    internal sealed class LiveMemory : ILiveBackend {
        readonly object gate = new();
        readonly Dictionary<string, (string Json, long ExpiresMs)> rows = new();
        internal Func<long> NowMs = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        internal long? RemainingMs(string key) {
            lock (gate) {
                if (!rows.TryGetValue(key, out var row) || row.ExpiresMs <= NowMs()) return null;
                return row.ExpiresMs - NowMs();
            }
        }
        string? Read(string key) {
            if (!rows.TryGetValue(key, out var row) || row.ExpiresMs <= NowMs()) { rows.Remove(key); return null; }
            return row.Json;
        }
        public Task<string?> Get(string key) { lock (gate) return Task.FromResult(Read(key)); }
        public Task<bool> Apply(string key, LiveAction action, TimeSpan ttl) {
            lock (gate) {
                var cur = Read(key);
                if ((cur ?? "") != action.Expected) return Task.FromResult(false);
                var expires = NowMs() + (long)ttl.TotalMilliseconds;
                switch (action.Op) {
                    case LiveOp.Put: rows[key] = (action.Next!, expires); return Task.FromResult(true);
                    case LiveOp.Renew:
                        if (cur == null) return Task.FromResult(false);
                        rows[key] = (cur, expires); return Task.FromResult(true);
                    case LiveOp.Delete: return Task.FromResult(rows.Remove(key));
                    case LiveOp.Answer:
                        if (cur == null || !rows.TryGetValue(key, out var existing)) return Task.FromResult(false);
                        rows[key] = (action.Next!, existing.ExpiresMs); return Task.FromResult(true);
                    default: return Task.FromResult(false);
                }
            }
        }
    }
    internal static string Key(GuardDeviceIdentity key) => "hs:live:" + key.TenantId + ":" + key.CameraId;
    internal static IResult? RejectRevoked(GuardDeviceIdentity? device) => device is null ? Results.Unauthorized() : null;
    internal static IResult Unavailable() {
        Observability.QuotaUnavailable();
        return Results.Json(new { message = "Dịch vụ phiên xem trực tiếp tạm thời không khả dụng." }, statusCode: 503);
    }
    internal static async Task<IResult> Run(Func<Task<IResult>> action) {
        try { return await action(); }
        catch (RedisException) { return Unavailable(); }
    }
    static object[] Ice() {
        var url = Environment.GetEnvironmentVariable("LIVE_ICE_URL");
        if (string.IsNullOrEmpty(url)) return [];
        return [new {
            urls = url,
            username = Environment.GetEnvironmentVariable("LIVE_ICE_USER") ?? "",
            credential = Environment.GetEnvironmentVariable("LIVE_ICE_PASSWORD") ?? ""
        }];
    }
    static bool Valid(string s) => s.Length <= 40000 && s.StartsWith("v=0") && s.Contains("m=video ") && !s.Contains("m=audio ") && !s.Contains("m=application ");
    static LiveAction Decide(string? raw, LiveMessage msg, bool owner) {
        Session? current = string.IsNullOrEmpty(raw) ? null : JsonSerializer.Deserialize<Session>(raw);
        if (owner) {
            if (msg.Sdp != null) {
                var next = new Session(Guid.NewGuid().ToString("N"), msg.Sdp, null);
                return new(LiveOp.Put, raw ?? "", JsonSerializer.Serialize(next), Results.Ok(new { next.Id, sdp = next.Answer }));
            }
            if (current == null || current.Id != msg.Id) return new(LiveOp.None, "", null, Results.NotFound());
            if (msg.Stop) return new(LiveOp.Delete, raw!, null, Results.NoContent());
            return new(LiveOp.Renew, raw!, null, Results.Ok(new { current.Id, sdp = current.Answer }));
        }
        if (current == null) return new(LiveOp.None, "", null, Results.Ok(new { }));
        if (msg.Sdp != null) {
            if (current.Id != msg.Id) return new(LiveOp.None, "", null, Results.Conflict());
            var next = current with { Answer = msg.Sdp };
            // Camera receives the offer. The answer is stored for the owner and must not refresh the lease.
            return new(LiveOp.Answer, raw!, JsonSerializer.Serialize(next), Results.Ok(new { next.Id, sdp = next.Offer, ice = Ice() }));
        }
        return new(LiveOp.None, "", null, Results.Ok(new { current.Id, sdp = current.Offer, ice = Ice() }));
    }
    internal static async Task<IResult> Exchange(ILiveBackend store, GuardDeviceIdentity key, LiveMessage msg, bool owner, TimeSpan? lease = null) {
        if (msg.Sdp != null && !Valid(msg.Sdp)) return Results.BadRequest();
        var ttl = lease is { } requested && requested > TimeSpan.Zero && requested <= Lease ? requested : Lease;
        var redisKey = Key(key);
        for (var attempt = 0; attempt < 5; attempt++) {
            var action = Decide(await store.Get(redisKey), msg, owner);
            if (action.Op == LiveOp.None || await store.Apply(redisKey, action, ttl)) return action.Result;
        }
        return Results.StatusCode(503);
    }
    public static void MapLiveCamera(this WebApplication app) {
        app.MapPost("/api/guard/watch/{camera}", async (string camera, LiveMessage msg, HttpContext ctx, IConnectionMultiplexer redis) => {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!IdentityEndpoints.IsOwner(ctx.User)) return Results.StatusCode(403);
            if (camera is not ("gate" or "front" or "back")) return Results.BadRequest();
            if (msg.Id == null && msg.Sdp == null) return Results.Ok(new { ice = Ice() });
            return await Run(() => Exchange(new RedisLiveBackend(redis.GetDatabase()), new(ctx.User.FindFirst("tenant_id")!.Value, camera), msg, true));
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(50000));
        app.MapPost(DevicePath, async (LiveMessage msg, HttpContext ctx, GuardSettings settings, DistributedQuota quota, IConnectionMultiplexer redis) => {
            ctx.Response.Headers.CacheControl = "no-store";
            if (!(await quota.ConsumeNightAsync(quota.ClientIp(ctx))).Allowed) return Results.StatusCode(429);
            var device = await settings.ResolveDevice(GuardCameraEndpoints.DeviceToken(ctx));
            if (RejectRevoked(device) is { } denied) return denied;
            return await Run(() => Exchange(new RedisLiveBackend(redis.GetDatabase()), device!, msg, false));
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(50000));
    }
}
