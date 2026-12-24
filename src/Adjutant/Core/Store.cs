using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;

namespace Adjutant;

/// <summary>
/// All state is held in memory and written through to SQLite. A fleet's whole state is a few hundred
/// small documents, so reads cost a dictionary lookup and the database is only ever written to.
/// </summary>
public sealed class Store : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();

    public Collection<Project> Projects { get; }
    public Collection<Service> Services { get; }
    public Collection<FleetNode> Nodes { get; }
    public Collection<Deployment> Deployments { get; }
    public Collection<Incident> Incidents { get; }
    public Collection<Approval> Approvals { get; }
    public Collection<User> Users { get; }
    public Collection<ApiToken> Tokens { get; }
    public Collection<Certificate> Certificates { get; }
    public Collection<BackupRun> Backups { get; }
    private Collection<Settings> SettingsDoc { get; }

    public Settings Settings => SettingsDoc.Find("settings") ?? new Settings();
    public void Save(Settings s) => SettingsDoc.Put(s);

    public Store(string path)
    {
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1024; PRAGMA temp_store=MEMORY; PRAGMA auto_vacuum=INCREMENTAL;");
        Exec("""
            CREATE TABLE IF NOT EXISTS docs(kind TEXT NOT NULL, id TEXT NOT NULL, json TEXT NOT NULL, PRIMARY KEY(kind,id)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS activity(id INTEGER PRIMARY KEY, at INTEGER NOT NULL, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS series(key TEXT NOT NULL, res INTEGER NOT NULL, start INTEGER NOT NULL, data BLOB NOT NULL, PRIMARY KEY(key,res,start)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS sessions(hash TEXT PRIMARY KEY, user TEXT NOT NULL, expires INTEGER NOT NULL) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS kv(key TEXT PRIMARY KEY, value TEXT NOT NULL) WITHOUT ROWID;
            """);
        Projects = new(this, "project", J.Wire.Project, x => x.Id);
        Services = new(this, "service", J.Wire.Service, x => x.Id);
        Nodes = new(this, "node", J.Wire.FleetNode, x => x.Id);
        Deployments = new(this, "deployment", J.Wire.Deployment, x => x.Id);
        Incidents = new(this, "incident", J.Wire.Incident, x => x.Id);
        Approvals = new(this, "approval", J.Wire.Approval, x => x.Id);
        Users = new(this, "user", J.Wire.User, x => x.Id);
        Tokens = new(this, "token", J.Wire.ApiToken, x => x.Id);
        Certificates = new(this, "cert", J.Wire.Certificate, x => x.Id);
        Backups = new(this, "backup", J.Wire.BackupRun, x => x.Id);
        SettingsDoc = new(this, "settings", J.Wire.Settings, x => x.Id);
    }

    public sealed class Collection<T> where T : class
    {
        private readonly Store _store;
        private readonly string _kind;
        private readonly JsonTypeInfo<T> _info;
        private readonly Func<T, string> _key;
        private readonly ConcurrentDictionary<string, T> _items = new(StringComparer.Ordinal);

        internal Collection(Store store, string kind, JsonTypeInfo<T> info, Func<T, string> key)
        {
            (_store, _kind, _info, _key) = (store, kind, info, key);
            store.Query("SELECT json FROM docs WHERE kind=$1", r => { var v = JsonSerializer.Deserialize(r.GetString(0), info)!; _items[key(v)] = v; }, kind);
        }

        /// <summary>Raised after every change; null means deleted. Feeds the live UI channel.</summary>
        public event Action<string, T?>? Changed;

        public IEnumerable<T> All => _items.Values;
        public int Count => _items.Count;
        public T? Find(string id) => _items.GetValueOrDefault(id);
        public T Get(string id) => Find(id) ?? throw new Refusal($"No {_kind} with id '{id}'.", 404);

        public T Put(T value)
        {
            var id = _key(value);
            lock (_store._gate)
            {
                _store.ExecLocked("INSERT INTO docs(kind,id,json) VALUES($1,$2,$3) ON CONFLICT(kind,id) DO UPDATE SET json=excluded.json", _kind, id, JsonSerializer.Serialize(value, _info));
                _items[id] = value;
            }
            Changed?.Invoke(id, value);
            return value;
        }

        /// <summary>Atomic read-modify-write; returns null when the document is gone.</summary>
        public T? Edit(string id, Func<T, T> change)
        {
            T next;
            lock (_store._gate)
            {
                if (!_items.TryGetValue(id, out var cur)) return null;
                next = change(cur);
                if (ReferenceEquals(next, cur) || next.Equals(cur)) return cur;
                _store.ExecLocked("UPDATE docs SET json=$3 WHERE kind=$1 AND id=$2", _kind, id, JsonSerializer.Serialize(next, _info));
                _items[id] = next;
            }
            Changed?.Invoke(id, next);
            return next;
        }

        /// <summary>Updates memory only, for high-churn fields (last-seen) not worth a disk write.</summary>
        public void Touch(string id, Func<T, T> change) { lock (_store._gate) if (_items.TryGetValue(id, out var cur)) _items[id] = change(cur); }

        public bool Remove(string id)
        {
            bool gone;
            lock (_store._gate) { _store.ExecLocked("DELETE FROM docs WHERE kind=$1 AND id=$2", _kind, id); gone = _items.TryRemove(id, out _); }
            if (gone) Changed?.Invoke(id, null);
            return gone;
        }
    }

    // ── Activity ────────────────────────────────────────────────────────────

    public Activity AddActivity(Activity a)
    {
        lock (_gate)
        {
            ExecLocked("INSERT INTO activity(at,json) VALUES($1,$2)", a.At.ToUnixTimeSeconds(), J.Write(a, J.Wire.Activity));
            using var cmd = Command("SELECT last_insert_rowid()");
            return a with { Id = (long)cmd.ExecuteScalar()! };
        }
    }

    public List<Activity> RecentActivity(int count, long before = long.MaxValue)
    {
        var list = new List<Activity>();
        Query("SELECT id,json FROM activity WHERE id<$1 ORDER BY id DESC LIMIT $2", r => list.Add(JsonSerializer.Deserialize(r.GetString(1), J.Wire.Activity)! with { Id = r.GetInt64(0) }), before, count);
        return list;
    }

    // ── Metric series: fixed-size float records packed in blobs ─────────────

    public void PutSeries(IEnumerable<(string Key, int Res, long Start, byte[] Data)> rows)
    {
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            foreach (var (key, res, start, data) in rows)
                ExecLocked("INSERT INTO series(key,res,start,data) VALUES($1,$2,$3,$4) ON CONFLICT(key,res,start) DO UPDATE SET data=excluded.data", key, res, start, data);
            tx.Commit();
        }
    }

    public List<(long Start, byte[] Data)> GetSeries(string key, int res, long from)
    {
        var list = new List<(long, byte[])>();
        Query("SELECT start,data FROM series WHERE key=$1 AND res=$2 AND start>=$3 ORDER BY start", r => list.Add((r.GetInt64(0), (byte[])r.GetValue(1))), key, res, from);
        return list;
    }

    // ── Sessions and small values ───────────────────────────────────────────

    public void AddSession(string hash, string user, DateTimeOffset expires) => Exec("INSERT INTO sessions VALUES($1,$2,$3)", hash, user, expires.ToUnixTimeSeconds());
    public void DropSession(string hash) => Exec("DELETE FROM sessions WHERE hash=$1", hash);
    public void DropSessionsOf(string user) => Exec("DELETE FROM sessions WHERE user=$1", user);
    public string? SessionUser(string hash)
    {
        string? user = null;
        Query("SELECT user FROM sessions WHERE hash=$1 AND expires>$2", r => user = r.GetString(0), hash, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return user;
    }

    public string? GetValue(string key) { string? v = null; Query("SELECT value FROM kv WHERE key=$1", r => v = r.GetString(0), key); return v; }
    public void SetValue(string key, string value) => Exec("INSERT INTO kv VALUES($1,$2) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);

    public void DropValue(string key) => Exec("DELETE FROM kv WHERE key=$1", key);

    /// <summary>Daily trim so the database stays small on a small disk.</summary>
    public void Housekeep()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Exec("DELETE FROM sessions WHERE expires<$1", now);
        Exec("DELETE FROM activity WHERE id < (SELECT MAX(id) FROM activity) - 20000");
        Exec("DELETE FROM series WHERE res=60 AND start<$1", now - 3 * 86400);
        Exec("DELETE FROM series WHERE res=900 AND start<$1", now - 90 * 86400);
        Exec("PRAGMA incremental_vacuum(500); PRAGMA wal_checkpoint(TRUNCATE);");
    }

    /// <summary>A consistent copy while the server keeps running.</summary>
    public void SnapshotTo(string path) { File.Delete(path); Exec("VACUUM INTO $1", path); }

    // ── Plumbing ────────────────────────────────────────────────────────────

    private SqliteCommand Command(string sql, params object[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue($"${i + 1}", args[i]);
        return cmd;
    }

    private void ExecLocked(string sql, params object[] args) { using var cmd = Command(sql, args); cmd.ExecuteNonQuery(); }
    private void Exec(string sql, params object[] args) { lock (_gate) ExecLocked(sql, args); }
    private void Query(string sql, Action<SqliteDataReader> row, params object[] args)
    {
        lock (_gate)
        {
            using var cmd = Command(sql, args);
            using var r = cmd.ExecuteReader();
            while (r.Read()) row(r);
        }
    }

    public void Dispose() { lock (_gate) _db.Dispose(); }
}
