using System.Net;
using Xunit;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeSentinel.Lite;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace HomeSentinel.Lite.Tests;

public sealed class FakeMail : IGuardMail
{
    public bool Ready { get; set; } = true;
    public int Sent;
    public bool Fail;
    public bool Busy;
    public Task Send(IReadOnlyList<string> recipients, string reason, string camera, byte[]? jpeg, CancellationToken stop, DateTimeOffset? capturedAt)
    {
        if (Busy) throw new LiteSmtpBusyException();
        if (Fail) throw new InvalidOperationException("smtp");
        Interlocked.Increment(ref Sent);
        return Task.CompletedTask;
    }
}

public sealed class LiteFactory : WebApplicationFactory<Program>
{
    public FakeMail Mail { get; } = new();
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "hs-lite-" + Guid.NewGuid().ToString("N"));
    static LiteFactory() => Environment.SetEnvironmentVariable("LITE_LOAD_ENV", "0");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(DataDir);
        builder.UseSetting("LITE_DATA", DataDir);
        builder.UseSetting("AUTH_SIGNING_KEY", new string('k', 48));
        builder.UseSetting("HOMESENTINEL_USER", "demo");
        builder.UseSetting("HOMESENTINEL_PASSWORD", "local-demo-change-me");
        builder.UseSetting("LITE_LOAD_ENV", "0");
        builder.ConfigureServices(services =>
        {
            var existing = services.Single(service => service.ServiceType == typeof(IGuardMail));
            services.Remove(existing);
            services.AddSingleton<IGuardMail>(Mail);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true); } catch { }
    }
}

public class LiteContractTests : IClassFixture<LiteFactory>
{
    readonly LiteFactory factory;
    public LiteContractTests(LiteFactory factory) => this.factory = factory;

    [Fact]
    public void AnswerKeepsTheRemainingLease()
    {
        var live = new LiteLive { NowMs = () => 1_000_000 };
        var offer = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\n";
        var created = live.Owner("front", null, offer, false, Array.Empty<object>());
        var id = ReadId(created.Body);
        var before = live.RemainingMs("front");
        live.NowMs = () => 1_005_000;
        var answer = "v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=answer\r\n";
        var replied = live.Device("front", id, answer, Array.Empty<object>());
        Assert.Equal(200, replied.Status);
        Assert.Equal(before - 5_000, live.RemainingMs("front"));
        live.NowMs = () => 1_006_000;
        var renewed = live.Owner("front", id, null, false, Array.Empty<object>());
        Assert.Equal(200, renewed.Status);
        Assert.Equal(24_000, live.RemainingMs("front"));
    }

    [Fact]
    public async Task PhoneContractMatchesTheCurrentApk()
    {
        var client = factory.CreateClient();
        var health = await client.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.Equal("ok", health.GetProperty("status").GetString());
        Assert.Equal("sqlite", health.GetProperty("database").GetString());

        var denied = await client.PostAsJsonAsync("/api/auth/login", new { username = "demo", password = "wrong-password-value" });
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "demo", password = "local-demo-change-me" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = await login.Content.ReadFromJsonAsync<JsonElement>();
        var access = session.GetProperty("accessToken").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);

        var saved = await client.PutAsJsonAsync("/api/guard/settings", new { recipientEmails = new[] { "owner@example.com" } });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var pairing = await client.PostAsync("/api/guard/devices/front/pairing", null);
        Assert.Equal(HttpStatusCode.OK, pairing.StatusCode);
        var pairBody = await pairing.Content.ReadFromJsonAsync<JsonElement>();
        var code = pairBody.GetProperty("code").GetString()!;
        Assert.Equal(48, code.Length);
        var deviceToken = DeviceToken();
        var claim = await client.PostAsJsonAsync("/api/guard/device/pair", new { code, deviceToken });
        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        var again = await client.PostAsJsonAsync("/api/guard/device/pair", new { code, deviceToken });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);

        var phone = factory.CreateClient();
        phone.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        var beat = await phone.PostAsJsonAsync("/api/guard/device/heartbeat", new { state = "watching", frameAgeSeconds = 1, torch = false, batteryPercent = 90 });
        Assert.Equal(HttpStatusCode.OK, beat.StatusCode);
        var night = await phone.GetFromJsonAsync<JsonElement>("/api/guard/device/night");
        Assert.Equal(JsonValueKind.Null, night.GetProperty("pulse").ValueKind);
        var signal = await phone.PostAsJsonAsync("/api/guard/device/signal", new { type = "vehicle_shifted" });
        Assert.Equal(HttpStatusCode.Accepted, signal.StatusCode);
        var seen = await phone.PostAsJsonAsync("/api/guard/device/signal", new { type = "person_seen" });
        Assert.Equal(HttpStatusCode.NoContent, seen.StatusCode);

        factory.Mail.Ready = false;
        var blocked = await PostJpeg(phone, Guid.NewGuid(), [0xFF, 0xD8, 0x00, 0xFF, 0xD9]);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        factory.Mail.Ready = true;
        factory.Mail.Sent = 0;
        var eventId = Guid.NewGuid();
        var jpeg = new byte[] { 0xFF, 0xD8, 0x11, 0xFF, 0xD9 };
        var sent = await PostJpeg(phone, eventId, jpeg);
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Equal(1, factory.Mail.Sent);
        var replay = await PostJpeg(phone, eventId, jpeg);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = await replay.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sent", replayBody.GetProperty("status").GetString());
        Assert.Equal(1, factory.Mail.Sent);
        var clash = await PostJpeg(phone, eventId, [0xFF, 0xD8, 0x22, 0xFF, 0xD9]);
        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);

        factory.Mail.Fail = true;
        var failedId = Guid.NewGuid();
        var failed = await PostJpeg(phone, failedId, jpeg, "person");
        var failedBody = await failed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
        Assert.Equal("unknown", failedBody.GetProperty("status").GetString());
        var failedAgain = await PostJpeg(phone, failedId, jpeg, "person");
        Assert.Equal(HttpStatusCode.OK, failedAgain.StatusCode);
        Assert.Equal(1, factory.Mail.Sent);
        factory.Mail.Fail = false;

        var ice = await client.PostAsJsonAsync("/api/guard/watch/front", new { });
        Assert.Equal(HttpStatusCode.OK, ice.StatusCode);
        var iceBody = await ice.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, iceBody.GetProperty("ice").ValueKind);
    }

    static async Task<HttpResponseMessage> PostJpeg(HttpClient phone, Guid eventId, byte[] jpeg, string reason = "test")
    {
        var content = new ByteArrayContent(jpeg);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/guard/device/photo?camera=front&reason=" + reason) { Content = content };
        request.Headers.Add("X-Guard-Event-ID", eventId.ToString("D"));
        request.Headers.Authorization = phone.DefaultRequestHeaders.Authorization;
        return await phone.SendAsync(request);
    }

    static string DeviceToken()
    {
        var raw = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    static string ReadId(object? body)
    {
        var json = JsonSerializer.Serialize(body);
        return JsonDocument.Parse(json).RootElement.GetProperty("id").GetString()!;
    }
}
