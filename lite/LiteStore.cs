using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HomeSentinel.Lite;

public sealed record LiteUser(string Id, string Username, string TenantId, string Role, int AuthVersion);
public sealed record LiteReceipt(string State, bool SameContent);
public sealed class LiteBusyException : Exception;

public sealed class LiteStore : IDisposable
{
    readonly string connectionString;
    public LiteStore(string databasePath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        };
        connectionString = builder.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS tenants(id TEXT PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS users(
              id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE, password_hash TEXT NOT NULL,
              disabled INTEGER NOT NULL DEFAULT 0, token_version INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS memberships(
              user_id TEXT NOT NULL, tenant_id TEXT NOT NULL, role TEXT NOT NULL,
              PRIMARY KEY(user_id, tenant_id));
            CREATE TABLE IF NOT EXISTS cameras(
              tenant_id TEXT NOT NULL, camera_id TEXT NOT NULL, PRIMARY KEY(tenant_id, camera_id));
            CREATE TABLE IF NOT EXISTS pairings(
              tenant_id TEXT NOT NULL, camera_id TEXT NOT NULL, code_hash BLOB NOT NULL UNIQUE,
              expires_at TEXT NOT NULL, PRIMARY KEY(tenant_id, camera_id));
            CREATE TABLE IF NOT EXISTS devices(
              tenant_id TEXT NOT NULL, camera_id TEXT NOT NULL, token_hash BLOB NOT NULL,
              created_at TEXT NOT NULL, PRIMARY KEY(tenant_id, camera_id));
            CREATE TABLE IF NOT EXISTS device_live(
              tenant_id TEXT NOT NULL, camera_id TEXT NOT NULL, state TEXT NOT NULL,
              last_seen TEXT NOT NULL, last_frame TEXT, torch INTEGER NOT NULL,
              battery INTEGER, reserve_minutes INTEGER, PRIMARY KEY(tenant_id, camera_id));
            CREATE TABLE IF NOT EXISTS emails(
              tenant_id TEXT NOT NULL, address TEXT NOT NULL, PRIMARY KEY(tenant_id, address));
            CREATE TABLE IF NOT EXISTS receipts(
              tenant_id TEXT NOT NULL, camera_id TEXT NOT NULL, event_id TEXT NOT NULL,
              content_hash BLOB NOT NULL, state TEXT NOT NULL, created_at TEXT NOT NULL,
              PRIMARY KEY(tenant_id, camera_id, event_id));
            CREATE TABLE IF NOT EXISTS alerts(
              id TEXT PRIMARY KEY, tenant_id TEXT NOT NULL, camera_id TEXT NOT NULL,
              kind TEXT NOT NULL, title TEXT NOT NULL, created_at TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    public void SeedOwner(string username, string password)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        Exec(connection, tx, "INSERT INTO tenants(id,name) VALUES('local-demo','HomeSentinel') ON CONFLICT DO NOTHING");
        foreach (var camera in new[] { "front", "gate", "back" })
            Exec(connection, tx, "INSERT INTO cameras(tenant_id,camera_id) VALUES('local-demo',$c) ON CONFLICT DO NOTHING", ("$c", camera));
        using var exists = connection.CreateCommand();
        exists.Transaction = tx;
        exists.CommandText = "SELECT COUNT(*) FROM users WHERE username=$u";
        exists.Parameters.AddWithValue("$u", username);
        if (Convert.ToInt32(exists.ExecuteScalar()) == 0)
        {
            Exec(connection, tx,
                "INSERT INTO users(id,username,password_hash) VALUES('local-demo-owner',$u,$h)",
                ("$u", username), ("$h", PasswordHash(password)));
            Exec(connection, tx,
                "INSERT INTO memberships(user_id,tenant_id,role) VALUES('local-demo-owner','local-demo','owner')");
        }
        tx.Commit();
    }

    static readonly string DummyPasswordHash = PasswordHash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
    sealed record LoginRow(string Id, string Username, string Hash, string Tenant, string Role, int AuthVersion);
    public async Task<LiteUser?> LoginAsync(string username, string password, CancellationToken stop = default)
    {
        var row = ReadLogin(username);
        await LiteHashGate.EnterAsync(stop);
        bool ok;
        try { ok = await Task.Run(() => VerifyPassword(password, row?.Hash ?? DummyPasswordHash), stop); }
        finally { LiteHashGate.Exit(); }
        if (row is null || !ok) return null;
        var fresh = ReadLogin(username);
        if (fresh is null || !SameHash(fresh.Hash, row.Hash)) return null;
        return new(fresh.Id, fresh.Username, fresh.Tenant, fresh.Role, fresh.AuthVersion);
    }
    LoginRow? ReadLogin(string username)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT u.id,u.username,u.password_hash,m.tenant_id,m.role,u.token_version
            FROM users u JOIN memberships m ON m.user_id=u.id
            WHERE lower(u.username)=lower($u) AND u.disabled=0
            ORDER BY m.tenant_id LIMIT 1
            """;
        command.Parameters.AddWithValue("$u", username.Trim());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5));
    }
    static bool SameHash(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public bool Ping()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        return Convert.ToInt32(command.ExecuteScalar()) == 1;
    }

    public (string Code, DateTimeOffset ExpiresAt)? CreatePairing(string tenant, string camera)
    {
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO pairings(tenant_id,camera_id,code_hash,expires_at)
            SELECT $t,$c,$h,$e WHERE EXISTS(SELECT 1 FROM cameras WHERE tenant_id=$t AND camera_id=$c)
            ON CONFLICT(tenant_id,camera_id) DO UPDATE SET code_hash=excluded.code_hash, expires_at=excluded.expires_at
            """;
        command.Parameters.AddWithValue("$t", tenant);
        command.Parameters.AddWithValue("$c", camera);
        AddBlob(command, "$h", Hash(code));
        command.Parameters.AddWithValue("$e", expires.ToString("O"));
        return command.ExecuteNonQuery() == 1 ? (code, expires) : null;
    }

    public void CancelPairing(string tenant, string camera)
    {
        using var connection = Open();
        Exec(connection, null, "DELETE FROM pairings WHERE tenant_id=$t AND camera_id=$c", ("$t", tenant), ("$c", camera));
    }

    public (string TenantId, string CameraId)? Claim(string code, string token)
    {
        if (code.Length != 48 || token.Length != 43 || !code.All(Uri.IsHexDigit) || !token.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_'))
            return null;
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        string tenant, camera;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "DELETE FROM pairings WHERE code_hash=$h AND expires_at>$now RETURNING tenant_id,camera_id";
            AddBlob(command, "$h", Hash(code));
            command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return null;
            tenant = reader.GetString(0);
            camera = reader.GetString(1);
        }
        Exec(connection, tx, """
            INSERT INTO devices(tenant_id,camera_id,token_hash,created_at) VALUES($t,$c,$h,$at)
            ON CONFLICT(tenant_id,camera_id) DO UPDATE SET token_hash=excluded.token_hash, created_at=excluded.created_at
            """, ("$t", tenant), ("$c", camera), ("$h", Hash(token)), ("$at", DateTimeOffset.UtcNow.ToString("O")));
        Exec(connection, tx, "DELETE FROM device_live WHERE tenant_id=$t AND camera_id=$c", ("$t", tenant), ("$c", camera));
        tx.Commit();
        return (tenant, camera);
    }

    public (string TenantId, string CameraId)? ResolveDevice(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100) return null;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT tenant_id,camera_id FROM devices WHERE token_hash=$h";
        AddBlob(command, "$h", Hash(token));
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
    }

    public bool RevokeDevice(string tenant, string camera)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        Exec(connection, tx, "DELETE FROM pairings WHERE tenant_id=$t AND camera_id=$c", ("$t", tenant), ("$c", camera));
        Exec(connection, tx, "DELETE FROM device_live WHERE tenant_id=$t AND camera_id=$c", ("$t", tenant), ("$c", camera));
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "DELETE FROM devices WHERE tenant_id=$t AND camera_id=$c";
        command.Parameters.AddWithValue("$t", tenant);
        command.Parameters.AddWithValue("$c", camera);
        var removed = command.ExecuteNonQuery() == 1;
        tx.Commit();
        return removed;
    }

    public void Heartbeat(string tenant, string camera, string state, int? frameAgeSeconds, bool torch, int? battery, int? reserveMinutes)
    {
        var now = DateTimeOffset.UtcNow;
        string? frame = frameAgeSeconds is int age ? now.AddSeconds(-age).ToString("O") : null;
        using var connection = Open();
        Exec(connection, null, """
            INSERT INTO device_live(tenant_id,camera_id,state,last_seen,last_frame,torch,battery,reserve_minutes)
            VALUES($t,$c,$s,$seen,$frame,$torch,$battery,$reserve)
            ON CONFLICT(tenant_id,camera_id) DO UPDATE SET
              state=excluded.state, last_seen=excluded.last_seen, last_frame=excluded.last_frame,
              torch=excluded.torch, battery=excluded.battery, reserve_minutes=excluded.reserve_minutes
            """,
            ("$t", tenant), ("$c", camera), ("$s", state), ("$seen", now.ToString("O")),
            ("$frame", (object?)frame ?? DBNull.Value), ("$torch", torch ? 1 : 0),
            ("$battery", (object?)battery ?? DBNull.Value), ("$reserve", (object?)reserveMinutes ?? DBNull.Value));
    }

    public List<object> Devices(string tenant)
    {
        var now = DateTimeOffset.UtcNow;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.camera_id,l.state,l.last_seen,l.last_frame,l.torch,l.battery,l.reserve_minutes
            FROM devices d LEFT JOIN device_live l ON l.tenant_id=d.tenant_id AND l.camera_id=d.camera_id
            WHERE d.tenant_id=$t ORDER BY d.camera_id
            """;
        command.Parameters.AddWithValue("$t", tenant);
        var list = new List<object>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var state = reader.IsDBNull(1) ? "unreported" : reader.GetString(1);
            DateTimeOffset? seen = reader.IsDBNull(2) ? null : ParseTime(reader.GetString(2));
            DateTimeOffset? frame = reader.IsDBNull(3) ? null : ParseTime(reader.GetString(3));
            var online = seen is DateTimeOffset last && last > now.AddSeconds(-90)
                && (state == "waiting" || state == "watching" && frame is DateTimeOffset shot && shot > now.AddSeconds(-30));
            list.Add(new
            {
                cameraId = reader.GetString(0),
                state,
                lastSeen = seen,
                lastFrame = frame,
                torch = !reader.IsDBNull(4) && reader.GetInt32(4) == 1,
                batteryPercent = reader.IsDBNull(5) ? (int?)null : reader.GetInt32(5),
                online,
                reserveMinutes = reader.IsDBNull(6) ? (int?)null : reader.GetInt32(6)
            });
        }
        return list;
    }

    public string[] Emails(string tenant)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT address FROM emails WHERE tenant_id=$t ORDER BY address";
        command.Parameters.AddWithValue("$t", tenant);
        var list = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list.ToArray();
    }

    public void SetEmails(string tenant, string[] emails)
    {
        using var connection = Open();
        using var tx = connection.BeginTransaction();
        Exec(connection, tx, "DELETE FROM emails WHERE tenant_id=$t", ("$t", tenant));
        foreach (var email in emails)
            Exec(connection, tx, "INSERT INTO emails(tenant_id,address) VALUES($t,$a)", ("$t", tenant), ("$a", email));
        tx.Commit();
    }

    public LiteReceipt? Receipt(string tenant, string camera, string eventId, byte[] hash)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT state,content_hash,created_at FROM receipts WHERE tenant_id=$t AND camera_id=$c AND event_id=$id";
        command.Parameters.AddWithValue("$t", tenant);
        command.Parameters.AddWithValue("$c", camera);
        command.Parameters.AddWithValue("$id", eventId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var state = reader.GetString(0);
        var created = ParseTime(reader.GetString(2));
        if (state == "sending" && created < DateTimeOffset.UtcNow.AddSeconds(-45)) state = "unknown";
        var stored = (byte[])reader.GetValue(1);
        return new(state, CryptographicOperations.FixedTimeEquals(stored, hash));
    }

    public LiteReceipt? Reserve(string tenant, string camera, string eventId, byte[] hash)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO receipts(tenant_id,camera_id,event_id,content_hash,state,created_at)
            VALUES($t,$c,$id,$h,'sending',$at) ON CONFLICT DO NOTHING
            """;
        command.Parameters.AddWithValue("$t", tenant);
        command.Parameters.AddWithValue("$c", camera);
        command.Parameters.AddWithValue("$id", eventId);
        AddBlob(command, "$h", hash);
        command.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        if (command.ExecuteNonQuery() == 1) return null;
        return Receipt(tenant, camera, eventId, hash);
    }

    public void ReleaseSending(string tenant, string camera, string eventId)
    {
        using var connection = Open();
        Exec(connection, null, "DELETE FROM receipts WHERE tenant_id=$t AND camera_id=$c AND event_id=$id AND state='sending'",
            ("$t", tenant), ("$c", camera), ("$id", eventId));
    }
    public void Complete(string tenant, string camera, string eventId, string state)
    {
        using var connection = Open();
        Exec(connection, null, "UPDATE receipts SET state=$s WHERE tenant_id=$t AND camera_id=$c AND event_id=$id",
            ("$s", state), ("$t", tenant), ("$c", camera), ("$id", eventId));
    }

    public void AddAlert(string tenant, string camera, string kind, string title)
    {
        using var connection = Open();
        Exec(connection, null, "INSERT INTO alerts(id,tenant_id,camera_id,kind,title,created_at) VALUES($id,$t,$c,$k,$title,$at)",
            ("$id", Guid.NewGuid().ToString("N")), ("$t", tenant), ("$c", camera), ("$k", kind),
            ("$title", title), ("$at", DateTimeOffset.UtcNow.ToString("O")));
    }

    public List<object> Alerts(string tenant)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT camera_id,kind,title,created_at FROM alerts WHERE tenant_id=$t ORDER BY created_at DESC LIMIT 30";
        command.Parameters.AddWithValue("$t", tenant);
        var list = new List<object>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            list.Add(new { cameraId = reader.GetString(0), kind = reader.GetString(1), title = reader.GetString(2), createdAt = ParseTime(reader.GetString(3)) });
        return list;
    }

    public void Sweep()
    {
        var receipts = DateTimeOffset.UtcNow.AddDays(-7).ToString("O");
        var pairings = DateTimeOffset.UtcNow.AddDays(-1).ToString("O");
        using var connection = Open();
        Exec(connection, null, "DELETE FROM receipts WHERE created_at<$at", ("$at", receipts));
        Exec(connection, null, "DELETE FROM pairings WHERE expires_at<$at", ("$at", pairings));
    }

    public void Dispose() { }

    SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        command.ExecuteNonQuery();
        return connection;
    }

    static void Exec(SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object Value)[] args)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in args)
        {
            if (value is byte[] bytes) AddBlob(command, name, bytes);
            else command.Parameters.AddWithValue(name, value);
        }
        command.ExecuteNonQuery();
    }

    static void AddBlob(SqliteCommand command, string name, byte[] value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.SqliteType = SqliteType.Blob;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    public static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    public static string PasswordHash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA512, 64);
        return $"pbkdf2-sha512$600000${Encode(salt)}${Encode(hash)}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        try
        {
            var parts = stored.Split('$');
            if (parts.Length != 4 || parts[0] != "pbkdf2-sha512" || parts[1] != "600000") return false;
            var salt = Decode(parts[2]);
            var expected = Decode(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA512, 64);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch { return false; }
    }

    static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static byte[] Decode(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
    static DateTimeOffset ParseTime(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}

public sealed class AsyncGate : IDisposable
{
    readonly SemaphoreSlim slots;
    readonly int capacity;
    readonly TimeSpan wait;
    int waiting;
    public AsyncGate(int concurrency, int queueLimit, TimeSpan wait)
    {
        if (concurrency < 1 || queueLimit < 0 || wait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(concurrency));
        slots = new SemaphoreSlim(concurrency, concurrency);
        capacity = concurrency + queueLimit;
        this.wait = wait;
    }
    public async Task EnterAsync(CancellationToken stop)
    {
        if (Interlocked.Increment(ref waiting) > capacity)
        {
            Interlocked.Decrement(ref waiting);
            throw new LiteBusyException();
        }
        var acquired = false;
        try { acquired = await slots.WaitAsync(wait, stop); }
        catch
        {
            Interlocked.Decrement(ref waiting);
            throw;
        }
        if (!acquired)
        {
            Interlocked.Decrement(ref waiting);
            throw new LiteBusyException();
        }
    }
    public void Exit()
    {
        slots.Release();
        Interlocked.Decrement(ref waiting);
    }
    public void Dispose() => slots.Dispose();
}

static class LiteHashGate
{
    static readonly AsyncGate gate = new(1, 8, TimeSpan.FromSeconds(2));
    public static Task EnterAsync(CancellationToken stop) => gate.EnterAsync(stop);
    public static void Exit() => gate.Exit();
}
