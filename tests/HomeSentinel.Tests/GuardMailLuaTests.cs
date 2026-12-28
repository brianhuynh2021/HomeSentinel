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
}
