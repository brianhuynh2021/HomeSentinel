using System.Net;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

record QuotaDecision(bool Allowed, int RetryAfterSeconds, int Limit, int Remaining);

sealed class DistributedQuota(IConnectionMultiplexer redis, IConfiguration configuration) {
 const string IncrementScript = "local n=redis.call('INCR',KEYS[1]); if n==1 then redis.call('PEXPIRE',KEYS[1],ARGV[1]); end; return n";
 readonly IDatabase database = redis.GetDatabase();
 readonly int apiLimit = ReadLimit(configuration["API_REQUESTS_PER_MINUTE"], 600, 100_000);
 readonly int loginLimit = ReadLimit(configuration["AUTH_LOGIN_ATTEMPTS_PER_MINUTE"], 10, 100);
 readonly bool trustProxyHeaders = bool.TryParse(configuration["TRUST_PROXY_HEADERS"], out var trust) && trust;
 static int ReadLimit(string? value, int fallback, int maximum) => int.TryParse(value, out var configured) ? Math.Clamp(configured, 1, maximum) : fallback;

 public Task<QuotaDecision> ConsumeTenantAsync(string tenant) => ConsumeAsync("api-tenant", tenant, apiLimit);

 public async Task<QuotaDecision> ConsumeLoginAsync(string? username, string clientIp) {
  // Independent keys avoid Redis Cluster cross-slot scripts while enforcing both account and source-IP limits.
  var ip = await ConsumeAsync("login-ip", clientIp, loginLimit);
  var normalized = (username??"").Trim();normalized=normalized[..Math.Min(normalized.Length,64)].ToLowerInvariant();
  var user = await ConsumeAsync("login-user", normalized, loginLimit);
  var allowed = ip.Allowed && user.Allowed;
  return new(allowed, allowed ? 0 : Math.Max(ip.Allowed ? 0 : ip.RetryAfterSeconds, user.Allowed ? 0 : user.RetryAfterSeconds), loginLimit, Math.Min(ip.Remaining,user.Remaining));
 }

 public string ClientIp(HttpContext context) {
  if (trustProxyHeaders && IPAddress.TryParse(context.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim(), out var forwarded)) return forwarded.ToString();
  return context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
 }

 static string Hash(string partition) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(partition))).ToLowerInvariant();

 async Task<QuotaDecision> ConsumeAsync(string policy, string partition, int limit) {
  const int windowSeconds = 60;
  var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
  var bucket = now / windowSeconds;
  var remainingWindowMs = (windowSeconds - now % windowSeconds) * 1000;
  var key = $"homesentinel:quota:v1:{policy}:{Hash(partition)}:{bucket}";
  var count = (long)await database.ScriptEvaluateAsync(IncrementScript, [key], [remainingWindowMs]);
  var allowed = count <= limit;
  var retryAfter = allowed ? 0 : (int)Math.Max(1, (remainingWindowMs + 999) / 1000);
  return new(allowed, retryAfter, limit, Math.Max(0,limit-(int)Math.Min(count,limit)));
 }
}
