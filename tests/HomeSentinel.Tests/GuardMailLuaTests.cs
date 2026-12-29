using StackExchange.Redis;
using Xunit;

sealed class IsolatedRedisFactAttribute : FactAttribute {
    public IsolatedRedisFactAttribute() {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TEST_REDIS_URL")))
            Skip = "Set TEST_REDIS_URL to an isolated Redis.";
    }
}

public class GuardMailLuaTests {
    [IsolatedRedisFact]
    public async Task ThreeCamerasReserveTogetherAndAFourthDoesNotSendAgain() {
        var options = ConfigurationOptions.Parse(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
        options.AbortOnConnectFail = false;
        using var redis = await ConnectionMultiplexer.ConnectAsync(options);
        var db = redis.GetDatabase();
        var tenant = "lua-" + Guid.NewGuid().ToString("N");
        var otherTenant = tenant + "-b";
        var frontEvent = Guid.NewGuid().ToString("D");
        var gateEvent = Guid.NewGuid().ToString("D");
        var backEvent = Guid.NewGuid().ToString("D");
        RedisKey[] Keys(string owner, string camera, string eventId) => new RedisKey[] {
            GuardMailWindow.CameraKey(owner, camera, "person"),
            GuardMailWindow.TenantKey(owner, "person"),
            GuardMailWindow.EventKey(owner, eventId)
        };
        RedisValue[] Args() => new RedisValue[] { 2000, GuardMailWindow.TenantCameraCap, 20000, 1 };
        var keys = new RedisKey[] {
            GuardMailWindow.CameraKey(tenant, "front", "person"), GuardMailWindow.CameraKey(tenant, "gate", "person"), GuardMailWindow.CameraKey(tenant, "back", "person"), GuardMailWindow.CameraKey(tenant, "side", "person"),
            GuardMailWindow.TenantKey(tenant, "person"),
            GuardMailWindow.EventKey(tenant, frontEvent), GuardMailWindow.EventKey(tenant, gateEvent), GuardMailWindow.EventKey(tenant, backEvent), GuardMailWindow.EventKey(tenant, "side-event"),
            GuardMailWindow.CameraKey(otherTenant, "front", "person"), GuardMailWindow.TenantKey(otherTenant, "person"), GuardMailWindow.EventKey(otherTenant, "other-event")
        };
        try {
            var reserved = await Task.WhenAll(
                db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(tenant, "front", frontEvent), Args()),
                db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(tenant, "gate", gateEvent), Args()),
                db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(tenant, "back", backEvent), Args()));
            Assert.Equal(new long[] { 1, 1, 1 }, reserved.Select(item => (long)item).OrderBy(item => item).ToArray());
            Assert.Equal(3, (long)await db.StringGetAsync(GuardMailWindow.TenantKey(tenant, "person")));
            var fourth = (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(tenant, "side", "side-event"), Args());
            Assert.Equal(0, fourth);
            var sending = (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(tenant, "front", frontEvent), Args());
            Assert.Equal(4, sending);
            Assert.Equal(3, (long)await db.StringGetAsync(GuardMailWindow.TenantKey(tenant, "person")));
            await db.StringSetAsync(GuardMailWindow.EventKey(tenant, frontEvent), "sent");
            Assert.Equal(2, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(tenant, "front", frontEvent), Args()));
            await db.StringSetAsync(GuardMailWindow.EventKey(tenant, gateEvent), "unknown");
            Assert.Equal(3, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(tenant, "gate", gateEvent), Args()));
            await db.StringSetAsync(GuardMailWindow.EventKey(tenant, backEvent), "rejected");
            Assert.Equal(5, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(tenant, "back", backEvent), Args()));
            Assert.Equal(1, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys(otherTenant, "front", "other-event"), Args()));
        } finally {
            await db.KeyDeleteAsync(keys);
        }
    }

    [IsolatedRedisFact]
    public async Task ReleasingABusyReservationLetsTheSameCameraSend() {
        var options = ConfigurationOptions.Parse(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
        options.AbortOnConnectFail = false;
        using var redis = await ConnectionMultiplexer.ConnectAsync(options);
        var db = redis.GetDatabase();
        var tenant = "release-" + Guid.NewGuid().ToString("N");
        var firstEvent = Guid.NewGuid().ToString("D");
        var secondEvent = Guid.NewGuid().ToString("D");
        RedisKey[] cameraKeys = [
            GuardMailWindow.CameraKey(tenant, "front", "motion"),
            GuardMailWindow.TenantKey(tenant, "motion"),
            GuardMailWindow.EventKey(tenant, firstEvent)
        ];
        RedisKey[] retryKeys = [
            cameraKeys[0],
            cameraKeys[1],
            GuardMailWindow.EventKey(tenant, secondEvent)
        ];
        RedisValue[] args = [30000, GuardMailWindow.TenantCameraCap, 20000, 1, "owner-1"];
        RedisValue[] retryArgs = [30000, GuardMailWindow.TenantCameraCap, 20000, 1, "owner-2"];
        try {
            Assert.Equal(1, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, cameraKeys, args));
            Assert.Equal(0, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, retryKeys, retryArgs));
            Assert.Equal(1, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReleaseScript, cameraKeys[..2], ["owner-1"]));
            await db.StringSetAsync(cameraKeys[2], "failed");
            Assert.Equal(1, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, retryKeys, retryArgs));
            Assert.Equal(1, (long)await db.StringGetAsync(cameraKeys[1]));
        } finally {
            await db.KeyDeleteAsync(cameraKeys);
            await db.KeyDeleteAsync(retryKeys[2]);
            await db.KeyDeleteAsync((RedisKey)(GuardMailWindow.TenantKey(tenant, "motion") + ":owner"));
        }
    }

    [IsolatedRedisFact]
    public async Task LateReleaseCannotDeleteANewerCameraReservation() {
        var options = ConfigurationOptions.Parse(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
        options.AbortOnConnectFail = false;
        using var redis = await ConnectionMultiplexer.ConnectAsync(options);
        var db = redis.GetDatabase();
        var tenant = "stale-" + Guid.NewGuid().ToString("N");
        var camera = GuardMailWindow.CameraKey(tenant, "front", "person");
        var counter = GuardMailWindow.TenantKey(tenant, "person");
        RedisKey[] Keys(string eventId) => new RedisKey[] { camera, counter, GuardMailWindow.EventKey(tenant, eventId) };
        RedisValue[] Args(string token) => new RedisValue[] { 200, GuardMailWindow.TenantCameraCap, 20000, 0, token };
        try {
            Assert.Equal(1, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys("a"), Args("token-a")));
            await Task.Delay(500);
            Assert.Equal(1, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys("b"), Args("token-b")));
            Assert.Equal(0, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReleaseScript, new RedisKey[] { camera, counter }, new RedisValue[] { "token-a" }));
            var owned = (string?)await db.StringGetAsync(camera);
            Assert.NotNull(owned);
            Assert.StartsWith("token-b|", owned);
            Assert.Equal(0, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys("c"), Args("token-c")));
        } finally {
            await db.KeyDeleteAsync(new RedisKey[] { camera, counter, (RedisKey)(counter + ":owner"), GuardMailWindow.EventKey(tenant, "a"), GuardMailWindow.EventKey(tenant, "b"), GuardMailWindow.EventKey(tenant, "c") });
        }
    }

    [IsolatedRedisFact]
    public async Task ExpiredReservationCannotDecrementANewerTenantWindow() {
        var options = ConfigurationOptions.Parse(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
        options.AbortOnConnectFail = false;
        using var redis = await ConnectionMultiplexer.ConnectAsync(options);
        var db = redis.GetDatabase();
        var tenant = "window-" + Guid.NewGuid().ToString("N");
        var camera = GuardMailWindow.CameraKey(tenant, "gate", "motion");
        var counter = GuardMailWindow.TenantKey(tenant, "motion");
        RedisKey[] Keys(string eventId) => new RedisKey[] { camera, counter, GuardMailWindow.EventKey(tenant, eventId) };
        RedisValue[] Args(string token) => new RedisValue[] { 200, GuardMailWindow.TenantCameraCap, 20000, 0, token };
        try {
            Assert.Equal(1, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys("old"), Args("old-token")));
            await Task.Delay(500);
            Assert.Equal(1, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReserveScript, Keys("new"), Args("new-token")));
            Assert.Equal(1, (long)await db.StringGetAsync(counter));
            Assert.Equal(0, (long)await db.ScriptEvaluateAsync(GuardMailWindow.ReleaseScript, new RedisKey[] { camera, counter }, new RedisValue[] { "old-token" }));
            Assert.Equal(1, (long)await db.StringGetAsync(counter));
            Assert.StartsWith("new-token|", (string?)await db.StringGetAsync(camera));
        } finally {
            await db.KeyDeleteAsync(new RedisKey[] { camera, counter, (RedisKey)(counter + ":owner"), GuardMailWindow.EventKey(tenant, "old"), GuardMailWindow.EventKey(tenant, "new") });
        }
    }
}
