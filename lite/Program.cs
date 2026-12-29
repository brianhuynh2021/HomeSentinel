using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeSentinel.Lite;

if (Environment.GetEnvironmentVariable("LITE_LOAD_ENV") != "0") LoadDotEnv();

var builder = WebApplication.CreateBuilder(args);
string Pick(string name, string fallback = "")
{
    var configured = builder.Configuration[name];
    if (!string.IsNullOrWhiteSpace(configured)) return configured;
    var env = Environment.GetEnvironmentVariable(name);
    return string.IsNullOrWhiteSpace(env) ? fallback : env;
}
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
    builder.WebHost.UseUrls(Pick("LITE_URLS", "http://127.0.0.1:8090"));
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1_048_576);

var dataDir = Pick("LITE_DATA", Path.Combine(builder.Environment.ContentRootPath, "data"));
Directory.CreateDirectory(dataDir);
var databasePath = Path.Combine(dataDir, "homesentinel.db");
var configuredKey = Pick("AUTH_SIGNING_KEY");
var signingKey = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(configuredKey) ? SigningKey(dataDir) : configuredKey);
if (signingKey.Length < 32) throw new InvalidOperationException("AUTH_SIGNING_KEY must contain at least 32 bytes.");

var username = Pick("HOMESENTINEL_USER", "demo");
var password = Pick("HOMESENTINEL_PASSWORD", "local-demo-change-me");
if (username.Length is < 3 or > 64 || password.Length < 12)
    throw new InvalidOperationException("Set HOMESENTINEL_USER (3-64 chars) and HOMESENTINEL_PASSWORD (12+ chars) before starting.");

var store = new LiteStore(databasePath);
store.SeedOwner(username, password);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<IGuardMail>(new SmtpGuardMail());
builder.Services.AddSingleton(new LiteLive());
builder.Services.AddSingleton(new MemoryGate());
builder.Services.AddHostedService<SweepService>();

var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["Pragma"] = "no-cache";
    }
    await next();
});

string[] devicePaths =
[
    "/api/guard/device/status", "/api/guard/device/photo", "/api/guard/device/pair",
    "/api/guard/device/heartbeat", "/api/guard/device/live", "/api/guard/device/night",
    "/api/guard/device/signal"
];
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api") || context.Request.Path == "/api/health" || context.Request.Path == "/api/auth/login"
        || devicePaths.Contains(context.Request.Path.Value))
    {
        await next();
        return;
    }
    var header = context.Request.Headers.Authorization.ToString();
    if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || ReadJwt(header[7..], signingKey) is not { } principal)
    {
        context.Response.StatusCode = 401;
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return;
    }
    context.User = principal;
    await next();
});

app.MapGet("/api/health", (LiteStore db) =>
{
    try
    {
        if (!db.Ping()) return Results.Json(new { status = "degraded", database = "unavailable", quotaStore = "memory" }, statusCode: 503);
    }
    catch { return Results.Json(new { status = "degraded", database = "unavailable", quotaStore = "memory" }, statusCode: 503); }
    return Results.Ok(new { status = "ok", database = "sqlite", quotaStore = "memory" });
});

app.MapPost("/api/auth/login", async (LoginBody input, HttpContext ctx, LiteStore db, MemoryGate gate) =>
{
    var key = "login:" + (input.Username ?? "") + ":" + ctx.Connection.RemoteIpAddress;
    if (!gate.Allow(key, 20, TimeSpan.FromMinutes(5)))
    {
        ctx.Response.Headers.RetryAfter = "30";
        return Results.Json(new { message = "Đăng nhập quá nhiều lần. Hãy thử lại sau." }, statusCode: 429);
    }
    if (string.IsNullOrWhiteSpace(input.Username) || input.Username.Length > 64 || string.IsNullOrEmpty(input.Password) || input.Password.Length > 256)
        return Results.Unauthorized();
    LiteUser? user;
    try { user = await db.LoginAsync(input.Username, input.Password, ctx.RequestAborted); }
    catch (LiteBusyException)
    {
        ctx.Response.Headers.RetryAfter = "2";
        return Results.Json(new { message = "Máy chủ đang bận xác minh mật khẩu. Hãy thử lại sau." }, statusCode: 503);
    }
    if (user is null || input.TenantId is { Length: > 0 } tenant && tenant != user.TenantId) return Results.Unauthorized();
    var expires = DateTimeOffset.UtcNow.AddHours(12);
    return Results.Ok(new { accessToken = WriteJwt(user, expires, signingKey), tokenType = "Bearer", expiresAt = expires, user = new { userId = user.Id, username = user.Username, tenantId = user.TenantId, role = user.Role, authVersion = user.AuthVersion } });
});

app.MapGet("/api/auth/session", (HttpContext ctx) => Results.Ok(new
{
    authenticated = true,
    user = ctx.User.Identity?.Name,
    tenantId = ctx.User.FindFirst("tenant_id")?.Value,
    role = ctx.User.FindFirst(ClaimTypes.Role)?.Value
}));

app.MapGet("/api/guard/settings", (HttpContext ctx, LiteStore db, IGuardMail mail) =>
{
    var tenant = Tenant(ctx);
    return Results.Ok(new { recipientEmails = db.Emails(tenant), mailReady = mail.Ready });
});

app.MapPut("/api/guard/settings", (EmailBody input, HttpContext ctx, LiteStore db) =>
{
    if (!Owner(ctx)) return Results.StatusCode(403);
    var raw = input.RecipientEmails ?? [];
    if (raw.Length is < 1 or > 5) return Results.BadRequest(new { message = "Chọn từ 1 đến 5 email nhận cảnh báo." });
    var emails = raw.Select(value => value?.Trim() ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    if (emails.Any(email => !ValidEmail(email))) return Results.BadRequest(new { message = "Có địa chỉ email nhận cảnh báo không hợp lệ." });
    db.SetEmails(Tenant(ctx), emails);
    return Results.Ok(new { recipientEmails = emails });
});

app.MapPost("/api/guard/devices/{camera}/pairing", (string camera, HttpContext ctx, LiteStore db) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (!Owner(ctx)) return Results.StatusCode(403);
    if (camera is not ("front" or "gate" or "back")) return Results.BadRequest();
    var pairing = db.CreatePairing(Tenant(ctx), camera);
    return pairing is null ? Results.NotFound() : Results.Ok(new { code = pairing.Value.Code, expiresAt = pairing.Value.ExpiresAt });
});

app.MapDelete("/api/guard/devices/{camera}/pairing", (string camera, HttpContext ctx, LiteStore db) =>
{
    if (!Owner(ctx)) return Results.StatusCode(403);
    db.CancelPairing(Tenant(ctx), camera);
    return Results.NoContent();
});

app.MapDelete("/api/guard/devices/{camera}/token", (string camera, HttpContext ctx, LiteStore db) =>
{
    if (!Owner(ctx)) return Results.StatusCode(403);
    return db.RevokeDevice(Tenant(ctx), camera) ? Results.NoContent() : Results.NotFound();
});

app.MapGet("/api/guard/devices", (HttpContext ctx, LiteStore db) => Results.Ok(db.Devices(Tenant(ctx))));
app.MapGet("/api/guard/alerts", (HttpContext ctx, LiteStore db) => Results.Ok(db.Alerts(Tenant(ctx))));

app.MapPost("/api/guard/device/pair", (PairBody input, HttpContext ctx, LiteStore db) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (input.Code is null || input.DeviceToken is null) return Results.BadRequest();
    var device = db.Claim(input.Code, input.DeviceToken);
    return device is null
        ? Results.BadRequest(new { message = "Mã ghép nối đã dùng, hết hạn hoặc không hợp lệ." })
        : Results.Ok(new { cameraId = device.Value.CameraId });
});

app.MapGet("/api/guard/device/status", (string? camera, HttpContext ctx, LiteStore db, IGuardMail mail) =>
{
    var device = db.ResolveDevice(DeviceToken(ctx));
    if (device is null) return Results.Unauthorized();
    if (camera is not null && camera != device.Value.CameraId) return Results.StatusCode(403);
    return Results.Ok(new { cameraId = device.Value.CameraId, mailReady = mail.Ready, recipientConfigured = db.Emails(device.Value.TenantId).Length > 0 });
});

app.MapPost("/api/guard/device/heartbeat", (HeartbeatBody input, HttpContext ctx, LiteStore db) =>
{
    var device = db.ResolveDevice(DeviceToken(ctx));
    if (device is null) return Results.Unauthorized();
    if (!ValidHeartbeat(input)) return Results.BadRequest();
    db.Heartbeat(device.Value.TenantId, device.Value.CameraId, input.State!, input.FrameAgeSeconds, input.Torch, input.BatteryPercent, input.ReserveMinutes);
    return Results.Ok(new { received = true });
});

app.MapPost("/api/guard/device/photo", async (HttpContext ctx, LiteStore db, IGuardMail mail, MemoryGate gate) =>
{
    var device = db.ResolveDevice(DeviceToken(ctx));
    if (device is null) return Results.Unauthorized();
    if (ctx.Request.Query["camera"].ToString() != device.Value.CameraId) return Results.StatusCode(403);
    return await SendPhoto(ctx, db, mail, gate, device.Value.TenantId, device.Value.CameraId);
});

app.MapPost("/api/guard/device/signal", (SignalBody input, HttpContext ctx, LiteStore db, MemoryGate gate) =>
{
    var vehicle = input.Type is "person_near_vehicle" or "vehicle_missing" or "vehicle_shifted" or "vehicle_exited";
    if (!vehicle && input.Type is not ("person_seen" or "camera_obstructed" or "camera_moved")) return Results.BadRequest();
    var device = db.ResolveDevice(DeviceToken(ctx));
    if (device is null) return Results.Unauthorized();
    if (!gate.Allow("signal:" + device.Value.TenantId + ":" + device.Value.CameraId, 120, TimeSpan.FromMinutes(1)))
        return Results.StatusCode(429);
    db.AddAlert(device.Value.TenantId, device.Value.CameraId, input.Type!, AlertTitle(input.Type!));
    return vehicle ? Results.Json(new { accepted = true }, statusCode: 202) : Results.NoContent();
});

app.MapGet("/api/guard/device/night", (HttpContext ctx, LiteStore db) =>
{
    if (db.ResolveDevice(DeviceToken(ctx)) is null) return Results.Unauthorized();
    return Results.Ok(new { pulse = (string?)null });
});

app.MapPost("/api/guard/watch/{camera}", async (string camera, LiveBody msg, HttpContext ctx, LiteLive live) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (!Owner(ctx)) return Results.StatusCode(403);
    if (camera is not ("front" or "gate" or "back")) return Results.BadRequest();
    var outcome = live.Owner("hs:live:" + Tenant(ctx) + ":" + camera, msg.Id, msg.Sdp, msg.Stop, Ice());
    return ToResult(outcome);
});

app.MapPost("/api/guard/device/live", async (LiveBody msg, HttpContext ctx, LiteStore db, LiteLive live, MemoryGate gate) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    if (!gate.Allow("live:" + ctx.Connection.RemoteIpAddress, 60, TimeSpan.FromMinutes(1))) return Results.StatusCode(429);
    var device = db.ResolveDevice(DeviceToken(ctx));
    if (device is null) return Results.Unauthorized();
    var outcome = live.Device("hs:live:" + device.Value.TenantId + ":" + device.Value.CameraId, msg.Id, msg.Sdp, Ice());
    return ToResult(outcome);
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.Run();

static IResult ToResult(LiveOutcome outcome) => outcome.Status switch
{
    204 => Results.NoContent(),
    200 => Results.Ok(outcome.Body),
    400 => Results.BadRequest(),
    404 => Results.NotFound(),
    409 => Results.Conflict(),
    _ => Results.Json(outcome.Body, statusCode: outcome.Status)
};

static async Task<IResult> SendPhoto(HttpContext ctx, LiteStore db, IGuardMail mail, MemoryGate gate, string tenant, string camera)
{
    const int maxPhotoBytes = 350_000;
    var reason = ctx.Request.Query["reason"].ToString();
    var area = ctx.Request.Query["camera"].ToString();
    if (!(reason is "person" or "person_approaching" or "motion" or "camera_lost" or "test") || area is not ("front" or "gate" or "back"))
        return Results.BadRequest(new { message = "Loại cảnh báo hoặc khu vực không hợp lệ." });
    if (!mail.Ready) return Results.Json(new { message = "Chưa cấu hình SMTP cho chế độ canh phòng." }, statusCode: 503);
    var recipients = db.Emails(tenant);
    if (recipients.Length == 0) return Results.Json(new { message = "Chưa cài đặt email nhận cảnh báo." }, statusCode: 409);
    if (ctx.Request.ContentLength is > maxPhotoBytes) return Results.StatusCode(413);
    if (ctx.Request.ContentType is not ("image/jpeg" or "application/octet-stream"))
        return Results.BadRequest(new { message = "Ảnh phải là JPEG." });
    byte[] jpeg;
    using (var buffer = new MemoryStream())
    {
        var chunk = new byte[8192];
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maxPhotoBytes + 1 - (int)buffer.Length)), ctx.RequestAborted)) > 0)
        {
            await buffer.WriteAsync(chunk.AsMemory(0, read), ctx.RequestAborted);
            if (buffer.Length > maxPhotoBytes) return Results.StatusCode(413);
        }
        jpeg = buffer.ToArray();
    }
    if (jpeg.Length == 0 || !ValidJpeg(jpeg)) return Results.BadRequest(new { message = "Ảnh JPEG không hợp lệ hoặc quá lớn." });
    var eventId = ctx.Request.Headers["X-Guard-Event-ID"].ToString();
    DateTimeOffset? capturedAt = null;
    var capturedHeader = ctx.Request.Headers["X-Guard-Captured-At"].ToString();
    if (capturedHeader.Length > 0)
    {
        if (!DateTimeOffset.TryParse(capturedHeader, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            || parsed < DateTimeOffset.UtcNow.AddDays(-1) || parsed > DateTimeOffset.UtcNow.AddMinutes(5))
            return Results.BadRequest(new { message = "Thời gian chụp ảnh không hợp lệ hoặc quá hạn 24 giờ." });
        capturedAt = parsed.ToUniversalTime();
    }
    byte[]? digest = null;
    if (eventId.Length > 0)
    {
        if (!Guid.TryParseExact(eventId, "D", out _)) return Results.BadRequest(new { message = "Event ID không hợp lệ." });
        digest = SHA256.HashData(Encoding.UTF8.GetBytes(reason + ":" + area + ":" + capturedAt?.ToString("O")).Concat(jpeg).ToArray());
        var previous = db.Receipt(tenant, camera, eventId, digest);
        if (previous is not null) return ReceiptResult(previous);
    }
    var quotaReason = reason is "person" or "person_approaching" ? "person" : reason;
    var window = TimeSpan.FromSeconds(quotaReason == "person" ? 2 : 30);
    var cameraKey = GuardMailWindowName(tenant, area, quotaReason);
    var tenantKey = GuardMailCapName(tenant, quotaReason);
    try
    {
        IResult? gated = null;
        await LiteSmtpGate.Run(async _ =>
        {
            if (!gate.Reserve(cameraKey, tenantKey, 3, window, out var ticket))
            {
                ctx.Response.Headers.RetryAfter = quotaReason == "person" ? "2" : "30";
                gated = Results.Json(new { message = quotaReason == "person" ? "Cảnh báo người vừa được gửi; hãy đợi 2 giây." : "Cảnh báo cùng loại vừa được kích hoạt; hãy đợi 30 giây." }, statusCode: 429);
                return;
            }
            try
            {
                if (digest is not null)
                {
                    var previous = db.Reserve(tenant, camera, eventId, digest);
                    if (previous is not null) { gated = ReceiptResult(previous); return; }
                }
                await mail.Send(recipients, reason, area, jpeg, ctx.RequestAborted, capturedAt);
                if (digest is not null) db.Complete(tenant, camera, eventId, "sent");
                gated = Results.Ok(new { sent = true, status = "sent", hasPhoto = true, recipientCount = recipients.Length });
            }
            catch (LiteSmtpBusyException)
            {
                gate.Release(cameraKey, tenantKey, ticket);
                if (digest is not null) db.ReleaseSending(tenant, camera, eventId);
                throw;
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is SmtpException or OperationCanceledException or InvalidOperationException)
            {
                if (digest is not null)
                {
                    db.Complete(tenant, camera, eventId, "unknown");
                    gated = ReceiptResult(new LiteReceipt("unknown", true));
                    return;
                }
                gated = Results.Json(new { message = "Không gửi được email. Kiểm tra cấu hình SMTP và kết nối." }, statusCode: 502);
            }
        }, ctx.RequestAborted);
        return gated ?? Results.StatusCode(500);
    }
    catch (LiteSmtpBusyException)
    {
        ctx.Response.Headers.RetryAfter = "2";
        return Results.Json(new { message = "Hàng đợi gửi email đang đầy. Hãy thử lại." }, statusCode: 503);
    }
}

static IResult ReceiptResult(LiteReceipt receipt) => !receipt.SameContent
    ? Results.Conflict(new { message = "Event ID đã được dùng cho nội dung khác." })
    : Results.Json(new
    {
        sent = receipt.State == "sent",
        status = receipt.State,
        message = receipt.State == "unknown" ? "Không xác nhận được kết quả SMTP; không tự gửi lại để tránh email trùng." : null
    }, statusCode: receipt.State == "sending" ? 202 : 200);

static bool ValidHeartbeat(HeartbeatBody input) => input.State is "watching" or "waiting" or "stopped" or "error"
    && input.BatteryPercent is null or >= 0 and <= 100
    && (input.ReserveMinutes is null || input.State is "watching" or "waiting" && input.BatteryPercent is not null && input.ReserveMinutes is >= 0 and <= 10080)
    && input.FrameAgeSeconds is null or >= 0 and <= 86400
    && (input.State != "waiting" || input.FrameAgeSeconds is null)
    && (input.State != "watching" || input.FrameAgeSeconds is not null)
    && (input.State == "watching" || !input.Torch);

static string GuardMailWindowName(string tenant, string camera, string quotaReason) => "homesentinel:guard-mail:" + tenant + ":" + camera + ":" + quotaReason;
static string GuardMailCapName(string tenant, string quotaReason) => "homesentinel:guard-mail:" + tenant + ":cap:" + quotaReason;
static bool ValidJpeg(byte[] bytes) => bytes.Length is >= 4 and <= 350_000 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[^2] == 0xff && bytes[^1] == 0xd9;

static bool ValidEmail(string email) => email.Length is > 3 and <= 254 && !email.Any(char.IsWhiteSpace) && !email.Contains(',') && !email.Contains(';')
    && MailAddress.TryCreate(email, out var address) && address.Address == email;

static string AlertTitle(string type) => type switch
{
    "person_near_vehicle" => "Có người gần xe",
    "vehicle_missing" => "Mất dấu xe",
    "vehicle_shifted" => "Vị trí xe thay đổi",
    "vehicle_exited" => "Xe ra ngoài vùng canh",
    "camera_moved" => "Góc điện thoại thay đổi",
    "camera_obstructed" => "Khung hình tối đen",
    _ => "Camera ghi nhận người"
};

static object Ice()
{
    var url = Environment.GetEnvironmentVariable("LIVE_ICE_URL");
    if (string.IsNullOrEmpty(url)) return Array.Empty<object>();
    return new[] { new { urls = url, username = Environment.GetEnvironmentVariable("LIVE_ICE_USER") ?? "", credential = Environment.GetEnvironmentVariable("LIVE_ICE_PASSWORD") ?? "" } };
}

static string DeviceToken(HttpContext ctx)
{
    var auth = ctx.Request.Headers.Authorization.ToString();
    return auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : ctx.Request.Headers["X-Guard-Token"].ToString();
}

static string Tenant(HttpContext ctx) => ctx.User.FindFirst("tenant_id")!.Value;
static bool Owner(HttpContext ctx) => ctx.User.FindFirst(ClaimTypes.Role)?.Value == "owner";

static string WriteJwt(LiteUser user, DateTimeOffset expires, byte[] key)
{
    var header = Encode(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));
    var payload = Encode(JsonSerializer.SerializeToUtf8Bytes(new { iss = "homesentinel", aud = "homesentinel-api", sub = user.Id, username = user.Username, tenant_id = user.TenantId, role = user.Role, ver = user.AuthVersion, exp = expires.ToUnixTimeSeconds() }));
    var input = header + "." + payload;
    var signature = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(input));
    return input + "." + Encode(signature);
}

static ClaimsPrincipal? ReadJwt(string token, byte[] key)
{
    try
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        using var head = JsonDocument.Parse(Decode(parts[0]));
        if (head.RootElement.GetProperty("alg").GetString() != "HS256") return null;
        var signed = parts[0] + "." + parts[1];
        var actual = Decode(parts[2]);
        var expected = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(signed));
        if (!CryptographicOperations.FixedTimeEquals(actual, expected)) return null;
        using var doc = JsonDocument.Parse(Decode(parts[1]));
        var root = doc.RootElement;
        if (root.GetProperty("iss").GetString() != "homesentinel" || root.GetProperty("aud").GetString() != "homesentinel-api") return null;
        var exp = root.GetProperty("exp").GetInt64();
        if (exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, root.GetProperty("sub").GetString()!),
            new Claim(ClaimTypes.Name, root.GetProperty("username").GetString()!),
            new Claim("tenant_id", root.GetProperty("tenant_id").GetString()!),
            new Claim(ClaimTypes.Role, root.GetProperty("role").GetString()!)
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }
    catch { return null; }
}

static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
static byte[] Decode(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));

static string SigningKey(string dataDir)
{
    var configured = Environment.GetEnvironmentVariable("AUTH_SIGNING_KEY");
    if (!string.IsNullOrWhiteSpace(configured)) return configured;
    var path = Path.Combine(dataDir, "signing.key");
    if (!File.Exists(path)) File.WriteAllText(path, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    return File.ReadAllText(path).Trim();
}

static void LoadDotEnv()
{
    foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        var dir = new DirectoryInfo(start);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, ".env");
            if (!File.Exists(file)) continue;
            foreach (var raw in File.ReadAllLines(file))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim().Trim('"');
                if (Environment.GetEnvironmentVariable(key) is null) Environment.SetEnvironmentVariable(key, value);
            }
            return;
        }
    }
}

public partial class Program;

public interface IGuardMail
{
    bool Ready { get; }
    Task Send(IReadOnlyList<string> recipients, string reason, string camera, byte[]? jpeg, CancellationToken stop, DateTimeOffset? capturedAt);
}

public sealed class LiteSmtpBusyException : Exception;

static class LiteSmtpGate
{
    const int SmtpTimeoutMs = 15_000;
    static readonly int concurrency = Read("SMTP_MAX_CONCURRENCY", 2, 1, 4);
    static readonly int queue = Read("SMTP_QUEUE_CAPACITY", 4, 0, 32);
    static readonly int waitMs = ReadWait();
    static readonly SemaphoreSlim slots = new(concurrency, concurrency);
    static int waiting;
    static int Read(string name, int fallback, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!int.TryParse(raw, out var value) || value < min || value > max) throw new InvalidOperationException(name + " must be an integer from " + min + " to " + max + ".");
        return value;
    }
    static int ReadWait()
    {
        var wait = Read("SMTP_QUEUE_WAIT_MS", 2000, 0, 4000);
        if (wait + SmtpTimeoutMs >= 20_000) throw new InvalidOperationException("SMTP_QUEUE_WAIT_MS plus the 15 second SMTP timeout must stay below the 20 second sending reservation.");
        return wait;
    }
    public static async Task Run(Func<CancellationToken, Task> send, CancellationToken stop)
    {
        if (Interlocked.Increment(ref waiting) > concurrency + queue)
        {
            Interlocked.Decrement(ref waiting);
            throw new LiteSmtpBusyException();
        }
        var acquired = false;
        try
        {
            acquired = await slots.WaitAsync(waitMs, stop);
            if (!acquired) throw new LiteSmtpBusyException();
            await send(stop);
        }
        finally
        {
            if (acquired) slots.Release();
            Interlocked.Decrement(ref waiting);
        }
    }
}

public sealed class SmtpGuardMail : IGuardMail
{
    readonly string host = Environment.GetEnvironmentVariable("GUARD_SMTP_HOST") ?? "";
    readonly string user = Environment.GetEnvironmentVariable("GUARD_SMTP_USER") ?? "";
    readonly string password = Environment.GetEnvironmentVariable("GUARD_SMTP_PASSWORD") ?? "";
    readonly string from = Environment.GetEnvironmentVariable("GUARD_SMTP_FROM") ?? "";
    readonly int port = int.TryParse(Environment.GetEnvironmentVariable("GUARD_SMTP_PORT"), out var parsed) ? parsed : 587;
    public bool Ready => !string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(password) && MailAddress.TryCreate(from, out _) && port is > 0 and <= 65535;
    public Task Send(IReadOnlyList<string> recipients, string reason, string camera, byte[]? jpeg, CancellationToken stop, DateTimeOffset? capturedAt) =>
        SendOnce(recipients, reason, camera, jpeg, stop, capturedAt);
    async Task SendOnce(IReadOnlyList<string> recipients, string reason, string camera, byte[]? jpeg, CancellationToken stop, DateTimeOffset? capturedAt)
    {
        using var message = new MailMessage
        {
            From = new MailAddress(from),
            Subject = reason == "test" ? "HomeSentinel: ảnh thử từ điện thoại" : reason == "person" ? "HomeSentinel: phát hiện người" : "HomeSentinel: cảnh báo từ điện thoại",
            Body = reason == "test"
                ? "Đây là ảnh thử kết nối, không phải cảnh báo phát hiện người."
                : $"Chế độ canh phòng ghi nhận cảnh báo tại khu vực {camera} lúc {(capturedAt ?? DateTimeOffset.UtcNow).ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm:ss} (giờ Việt Nam)."
        };
        foreach (var recipient in recipients) message.Bcc.Add(new MailAddress(recipient));
        if (jpeg is not null) message.Attachments.Add(new Attachment(new MemoryStream(jpeg), "guard-photo.jpg", "image/jpeg"));
        using var smtp = new SmtpClient(host, port) { EnableSsl = true, Credentials = new NetworkCredential(user, password), DeliveryMethod = SmtpDeliveryMethod.Network };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await smtp.SendMailAsync(message, timeout.Token);
    }
}

public sealed class MemoryGate
{
    readonly object gate = new();
    readonly Dictionary<string, Queue<long>> windows = new();
    readonly Dictionary<string, long> onceUntil = new();

    public bool Allow(string key, int limit, TimeSpan window)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var span = (long)window.TotalMilliseconds;
        lock (gate)
        {
            if (!windows.TryGetValue(key, out var queue)) windows[key] = queue = new();
            while (queue.Count > 0 && queue.Peek() <= now - span) queue.Dequeue();
            if (queue.Count >= limit) return false;
            queue.Enqueue(now);
            return true;
        }
    }

    readonly Dictionary<string, long> cameraTickets = new();
    public bool Reserve(string cameraKey, string tenantKey, int cap, TimeSpan ttl, out long ticket)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var span = (long)ttl.TotalMilliseconds;
        lock (gate)
        {
            ticket = 0;
            if (onceUntil.TryGetValue(cameraKey, out var until) && until > now) return false;
            if (!windows.TryGetValue(tenantKey, out var queue)) windows[tenantKey] = queue = new();
            while (queue.Count > 0 && queue.Peek() <= now - span) queue.Dequeue();
            if (queue.Count >= cap) return false;
            ticket = now;
            cameraTickets[cameraKey] = ticket;
            onceUntil[cameraKey] = now + span;
            queue.Enqueue(now);
            return true;
        }
    }
    public void Release(string cameraKey, string tenantKey, long ticket)
    {
        lock (gate)
        {
            if (cameraTickets.TryGetValue(cameraKey, out var current) && current == ticket)
            {
                cameraTickets.Remove(cameraKey);
                onceUntil.Remove(cameraKey);
            }
            if (!windows.TryGetValue(tenantKey, out var queue) || queue.Count == 0) return;
            var kept = new Queue<long>();
            var removed = false;
            while (queue.Count > 0)
            {
                var item = queue.Dequeue();
                if (!removed && item == ticket) { removed = true; continue; }
                kept.Enqueue(item);
            }
            windows[tenantKey] = kept;
        }
    }

    public bool Once(string key, TimeSpan ttl)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (gate)
        {
            if (onceUntil.TryGetValue(key, out var until) && until > now) return false;
            onceUntil[key] = now + (long)ttl.TotalMilliseconds;
            return true;
        }
    }
}

sealed class SweepService(LiteStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { store.Sweep(); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { Console.Error.WriteLine("Lite sweep failed: " + ex.GetType().Name); }
        }
    }
}

sealed record LoginBody(string? Username, string? Password, string? TenantId);
sealed record EmailBody(string?[]? RecipientEmails);
sealed record PairBody(string? Code, string? DeviceToken);
sealed record HeartbeatBody(string? State, int? FrameAgeSeconds, bool Torch, int? BatteryPercent, int? ReserveMinutes);
sealed record SignalBody(string? Type);
sealed record LiveBody(string? Id, string? Sdp, bool Stop);
