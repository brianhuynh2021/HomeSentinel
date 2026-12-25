using Xunit;
using Microsoft.AspNetCore.Http;
using StackExchange.Redis;
using System.Text.Json;

public class LiveCameraTests {
    static JsonElement Body(IResult result) => JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value);
    const string Video = "v=0\r\nm=video 9 RTP/AVP 96";

    [Fact]
    public async Task LeaseIsScopedAndOldViewerCannotStopReplacement() {
        var store = new LiveCamera.LiveMemory();
        var key = new GuardDeviceIdentity(Guid.NewGuid().ToString(), "front");
        var offer = new LiveMessage(Sdp: Video);
        var id = Body(await LiveCamera.Exchange(store, key, offer, true)).GetProperty("Id").GetString();
        Assert.False(Body(await LiveCamera.Exchange(store, key with { TenantId = "other" }, new(), false)).TryGetProperty("sdp", out _));
        Assert.False(Body(await LiveCamera.Exchange(store, key with { CameraId = "back" }, new(), false)).TryGetProperty("sdp", out _));
        await LiveCamera.Exchange(store, key, new(id, Video), false);
        Assert.Equal(Video, Body(await LiveCamera.Exchange(store, key, new(id), true)).GetProperty("sdp").GetString());
        await LiveCamera.Exchange(store, key, offer, true);
        Assert.Equal(404, ((IStatusCodeHttpResult)await LiveCamera.Exchange(store, key, new(id, Stop: true), true)).StatusCode);
        Assert.Equal(409, ((IStatusCodeHttpResult)await LiveCamera.Exchange(store, key, new(id, Video), false)).StatusCode);
    }

    [Fact]
    public async Task OwnerRenewsLeaseAndCameraAnswerDoesNot() {
        long now = 1_000_000;
        var store = new LiveCamera.LiveMemory { NowMs = () => now };
        var home = new GuardDeviceIdentity("home-a", "front");
        var other = new GuardDeviceIdentity("home-b", "front");
        var lease = TimeSpan.FromMilliseconds(1000);
        var id = Body(await LiveCamera.Exchange(store, home, new LiveMessage(Sdp: Video), true, lease)).GetProperty("Id").GetString();
        var otherId = Body(await LiveCamera.Exchange(store, other, new LiveMessage(Sdp: Video), true, lease)).GetProperty("Id").GetString();
        Assert.NotEqual(id, otherId);
        now += 400;
        await LiveCamera.Exchange(store, home, new LiveMessage(id), true, lease);
        Assert.InRange(store.RemainingMs(LiveCamera.Key(home))!.Value, 900, 1000);
        Assert.InRange(store.RemainingMs(LiveCamera.Key(other))!.Value, 500, 600);
        now += 400;
        await LiveCamera.Exchange(store, home, new LiveMessage(id, Video), false, lease);
        Assert.InRange(store.RemainingMs(LiveCamera.Key(home))!.Value, 500, 600);
        Assert.InRange(store.RemainingMs(LiveCamera.Key(other))!.Value, 150, 250);
        now += 700;
        Assert.Null(store.RemainingMs(LiveCamera.Key(home)));
        Assert.False(Body(await LiveCamera.Exchange(store, home, new LiveMessage(), false)).TryGetProperty("sdp", out _));
    }

    [Fact]
    public async Task RevokedDeviceAndRedisOutageDoNotOpenOrExtendASession() {
        Assert.Equal(401, ((IStatusCodeHttpResult)LiveCamera.RejectRevoked(null)!).StatusCode);
        Assert.Null(LiveCamera.RejectRevoked(new GuardDeviceIdentity("house-a", "front")));
        var result = await LiveCamera.Run(() => Task.FromException<IResult>(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "redis unavailable")));
        Assert.Equal(503, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task RejectsNonVideoDescriptions() {
        var store = new LiveCamera.LiveMemory();
        var key = new GuardDeviceIdentity("home-a", "front");
        Assert.Equal(400, ((IStatusCodeHttpResult)await LiveCamera.Exchange(store, key, new LiveMessage(Sdp: "v=0\r\nm=audio 9 RTP/AVP 0"), true)).StatusCode);
    }

    [Theory]
    [InlineData("vehicle_missing", 2)]
    [InlineData("vehicle_exited", 3)]
    [InlineData("vehicle_shifted", 2)]
    public void VehicleRules(string kind, int level) {
        var rule = new HomeRule(true, true, true, true, 0, 0, 1);
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(level, new WarningWindow().Observe(kind, now, rule)!.Level);
        Assert.Null(new WarningWindow().Observe(kind, now, rule with { MotionEnabled = false, DepartureEnabled = false }));
        Assert.True(HomeSecurity.Valid(new("1", "front", kind, now, 0, null, "home")));
    }
}

sealed class LiveRedisFactAttribute : FactAttribute {
    public LiveRedisFactAttribute() {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TEST_REDIS_URL")))
            Skip = "Set TEST_REDIS_URL to an isolated Redis.";
    }
}

public class LiveCameraRedisTests {
    static JsonElement Body(IResult result) => JsonSerializer.SerializeToElement(((IValueHttpResult)result).Value);

    [LiveRedisFact]
    public async Task TwoClientsShareTheLeaseAndTheCameraDoesNotExtendIt() {
        var options = ConfigurationOptions.Parse(Environment.GetEnvironmentVariable("TEST_REDIS_URL")!);
        options.AbortOnConnectFail = false;
        using var first = await ConnectionMultiplexer.ConnectAsync(options);
        using var second = await ConnectionMultiplexer.ConnectAsync(options);
        var owner = new LiveCamera.RedisLiveBackend(first.GetDatabase());
        var camera = new LiveCamera.RedisLiveBackend(second.GetDatabase());
        var home = new GuardDeviceIdentity("redis-" + Guid.NewGuid().ToString("N"), "front");
        var other = home with { TenantId = home.TenantId + "-b" };
        const string video = "v=0\r\nm=video 9 RTP/AVP 96";
        try {
            var id = Body(await LiveCamera.Exchange(owner, home, new LiveMessage(Sdp: video), true, TimeSpan.FromSeconds(8))).GetProperty("Id").GetString();
            var before = await first.GetDatabase().KeyTimeToLiveAsync(LiveCamera.Key(home));
            await Task.Delay(1000);
            await LiveCamera.Exchange(camera, home, new LiveMessage(id, video), false);
            var after = await second.GetDatabase().KeyTimeToLiveAsync(LiveCamera.Key(home));
            Assert.NotNull(before);
            Assert.NotNull(after);
            Assert.True(after!.Value < before!.Value, "Camera answer refreshed the owner lease.");
            var otherId = Body(await LiveCamera.Exchange(owner, other, new LiveMessage(Sdp: video), true, TimeSpan.FromSeconds(8))).GetProperty("Id").GetString();
            Assert.NotEqual(id, otherId);
            Assert.Equal(video, Body(await LiveCamera.Exchange(camera, other, new LiveMessage(), false)).GetProperty("sdp").GetString());
            await LiveCamera.Exchange(owner, home, new LiveMessage(Sdp: video), true, TimeSpan.FromSeconds(8));
            Assert.Equal(409, ((IStatusCodeHttpResult)await LiveCamera.Exchange(camera, home, new LiveMessage(id, video), false)).StatusCode);
        } finally {
            await first.GetDatabase().KeyDeleteAsync(LiveCamera.Key(home));
            await first.GetDatabase().KeyDeleteAsync(LiveCamera.Key(other));
        }
    }
}
