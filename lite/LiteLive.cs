using System.Text.Json;

namespace HomeSentinel.Lite;

public sealed record LiveSession(string Id, string Offer, string? Answer);

public readonly record struct LiveOutcome(int Status, object? Body);

// One camera has one session. The 24-second value is a lease renewed by the owner.
// The camera answer replaces the SDP and keeps the remaining lease.
public sealed class LiteLive
{
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(24);
    readonly object gate = new();
    readonly Dictionary<string, (string Json, long ExpiresMs)> rows = new();
    public Func<long> NowMs { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static bool ValidSdp(string s) =>
        s.Length <= 40000 && s.StartsWith("v=0", StringComparison.Ordinal) && s.Contains("m=video ", StringComparison.Ordinal)
        && !s.Contains("m=audio ", StringComparison.Ordinal) && !s.Contains("m=application ", StringComparison.Ordinal);

    public long? RemainingMs(string key)
    {
        lock (gate)
        {
            if (!rows.TryGetValue(key, out var row) || row.ExpiresMs <= NowMs()) return null;
            return row.ExpiresMs - NowMs();
        }
    }

    public LiveOutcome Owner(string key, string? id, string? sdp, bool stop, object ice)
    {
        if (id is null && sdp is null) return new(200, new { ice });
        if (sdp is not null && !ValidSdp(sdp)) return new(400, null);
        return Exchange(key, id, sdp, stop, owner: true, ice);
    }

    public LiveOutcome Device(string key, string? id, string? sdp, object ice)
    {
        if (sdp is not null && !ValidSdp(sdp)) return new(400, null);
        return Exchange(key, id, sdp, stop: false, owner: false, ice);
    }

    LiveOutcome Exchange(string key, string? id, string? sdp, bool stop, bool owner, object ice)
    {
        lock (gate)
        {
            var raw = Read(key);
            var current = string.IsNullOrEmpty(raw) ? null : JsonSerializer.Deserialize<LiveSession>(raw);
            if (owner)
            {
                if (sdp is not null)
                {
                    var next = new LiveSession(Guid.NewGuid().ToString("N"), sdp, null);
                    rows[key] = (JsonSerializer.Serialize(next), NowMs() + (long)Lease.TotalMilliseconds);
                    return new(200, new { id = next.Id, sdp = next.Answer });
                }
                if (current is null || current.Id != id) return new(404, null);
                if (stop)
                {
                    rows.Remove(key);
                    return new(204, null);
                }
                rows[key] = (raw!, NowMs() + (long)Lease.TotalMilliseconds);
                return new(200, new { id = current.Id, sdp = current.Answer });
            }
            if (current is null) return new(200, new { });
            if (sdp is not null)
            {
                if (current.Id != id) return new(409, null);
                var next = current with { Answer = sdp };
                var expires = rows[key].ExpiresMs;
                rows[key] = (JsonSerializer.Serialize(next), expires);
                return new(200, new { id = next.Id, sdp = next.Offer, ice });
            }
            return new(200, new { id = current.Id, sdp = current.Offer, ice });
        }
    }

    string? Read(string key)
    {
        if (!rows.TryGetValue(key, out var row) || row.ExpiresMs <= NowMs())
        {
            rows.Remove(key);
            return null;
        }
        return row.Json;
    }
}
