using System.Net;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

record QuotaDecision(bool Allowed, int RetryAfterSeconds, int Limit, int Remaining);

sealed class DistributedQuota(IConnectionMultiplexer redis, IConfiguration configuration, Database source) {
 const string IncrementScript = "local n=redis.call('INCR',KEYS[1]); if n==1 then redis.call('PEXPIRE',KEYS[1],ARGV[1]); end; return n";
 const string AdvanceVersionScript = "local current=tonumber(redis.call('GET',KEYS[1])); local incoming=tonumber(ARGV[1]); if (not current) or incoming>current then redis.call('SET',KEYS[1],ARGV[1],'PX',ARGV[2]); else redis.call('PEXPIRE',KEYS[1],ARGV[2]); end; return redis.call('GET',KEYS[1])";
 const int AuthVersionCacheSeconds = 5;
 readonly IDatabase database = redis.GetDatabase();
 readonly int apiLimit = ReadLimit(configuration["API_REQUESTS_PER_MINUTE"], 600, 100_000);
 readonly int loginLimit = ReadLimit(configuration["AUTH_LOGIN_ATTEMPTS_PER_MINUTE"], 10, 100);
 readonly bool trustProxyHeaders = bool.TryParse(configuration["TRUST_PROXY_HEADERS"], out var trust) && trust;
 static int ReadLimit(string? value, int fallback, int maximum) => int.TryParse(value, out var configured) ? Math.Clamp(configured, 1, maximum) : fallback;

 public Task<QuotaDecision> ConsumeNightAsync(string ip) => ConsumeAsync("night-ip",ip,240);
 public Task<QuotaDecision> ConsumeCameraAsync(string clientIp) => ConsumeAsync("quick-camera-ip", clientIp, 90);
 public Task<QuotaDecision> ConsumeTenantAsync(string tenant) => ConsumeAsync("api-tenant", tenant, apiLimit);

 string AuthVersionKey(string userId) => $"homesentinel:auth-version:v1:{Hash(userId)}";

 public async Task<bool> IsAuthVersionCurrentAsync(string userId,int tokenVersion) {
  if(tokenVersion<0)return false;
  var key=AuthVersionKey(userId);
  var cached=await database.StringGetAsync(key);
  if(cached.HasValue)return int.TryParse(cached.ToString(),out var value)&&value==tokenVersion;
  var current=await source.TokenVersion(userId);
  if(current is null)return false;
  var inserted=await database.StringSetAsync(key,current.Value.ToString(),TimeSpan.FromSeconds(AuthVersionCacheSeconds),When.NotExists);
  if(inserted)return current.Value==tokenVersion;
  cached=await database.StringGetAsync(key);
  return cached.HasValue&&int.TryParse(cached.ToString(),out var latest)&&latest==tokenVersion;
 }

 public async Task PrimeAuthVersionAsync(string userId,int version) {
  await database.StringSetAsync(AuthVersionKey(userId),version.ToString(),TimeSpan.FromSeconds(AuthVersionCacheSeconds),When.NotExists);
 }

 public async Task AdvanceAuthVersionAsync(string userId,int version) {
  try { await database.ScriptEvaluateAsync(AdvanceVersionScript,[AuthVersionKey(userId)],[version,AuthVersionCacheSeconds*1000]); }
  catch(RedisException) { Observability.QuotaUnavailable(); }
 }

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
