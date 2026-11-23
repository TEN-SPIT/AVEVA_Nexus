using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Validation;
using Newtonsoft.Json;

namespace AVEVA_Nexus.Services
{
    public sealed class MonitorSession
    {
        [JsonProperty("project")] public string Project { get; set; }
        [JsonProperty("mdb")] public string Mdb { get; set; }
        [JsonProperty("user")] public string User { get; set; }
        [JsonProperty("module")] public string Module { get; set; }
        [JsonProperty("e3dVersion")] public string E3dVersion { get; set; }
        [JsonProperty("port")] public int? Port { get; set; }
    }

    public sealed class MonitorDatabase
    {
        [JsonProperty("name")] public string Name { get; set; }
        [JsonProperty("type")] public string Type { get; set; }
        [JsonProperty("access")] public string Access { get; set; }
        [JsonProperty("isReadOnly")] public bool IsReadOnly { get; set; }
        [JsonProperty("state")] public string State { get; set; }
        [JsonProperty("hasChanged")] public bool HasChanged { get; set; }
        [JsonProperty("changed")] public string[] Changed { get; set; }

        public MonitorDatabase Clone() { return (MonitorDatabase)MemberwiseClone(); }
    }

    // What the panel page shows (GET /api/Monitor/State).
    public sealed class MonitorSnapshot
    {
        [JsonProperty("stale")] public bool Stale { get; set; }
        [JsonProperty("mode")] public string Mode { get; set; }
        [JsonProperty("session")] public MonitorSession Session { get; set; }
        [JsonProperty("databases")] public List<MonitorDatabase> Databases { get; set; } = new List<MonitorDatabase>();
        [JsonProperty("claims")] public List<string> Claims { get; set; } = new List<string>();
        [JsonProperty("sessions")] public List<string> Sessions { get; set; } = new List<string>();
        [JsonProperty("activity")] public List<AuditEntry> Activity { get; set; } = new List<AuditEntry>();
        [JsonProperty("violations")] public List<Violation> Violations { get; set; } = new List<Violation>();
        [JsonProperty("serverTimeUtc")] public string ServerTimeUtc { get; set; }

        public MonitorSnapshot CopyWithStale(bool stale)
        {
            var copy = (MonitorSnapshot)MemberwiseClone();
            copy.Stale = stale;
            return copy;
        }
    }

    // Live monitoring snapshot. The provider is read on a worker with a timeout: a slow or failing E3D gives the last
    // good snapshot marked stale (an empty stale one before the first success), never an exception and never a wait
    // beyond the timeout. At most one build runs at a time. Pure logic: no Aveva.* references.
    public class MonitorService
    {
        public const int DefaultTimeoutMs = 1500;

        readonly IAvevaProvider _provider;
        int _timeoutMs;
        // Process-wide: the Router is built per HTTP request, so the cache and the in-flight build must outlive it.
        static readonly object _lock = new object();
        static MonitorSnapshot _last;
        static Task _building;
        static int _generation;
        static int _sharedTimeoutMs = DefaultTimeoutMs;

        // Timeout used by services created without an explicit one (the Router's). Tests lower it.
        public static int SharedTimeoutMs { get { return _sharedTimeoutMs; } set { _sharedTimeoutMs = value; } }

        // Clean slate for tests: forgets the cache and the in-flight build (its late result is discarded).
        public static void ResetForTests()
        {
            lock (_lock) { _generation++; _last = null; _building = null; _sharedTimeoutMs = DefaultTimeoutMs; }
        }

        // How long State() waits for a build (tests lower it only after the success path has run).
        public int TimeoutMs { get { return _timeoutMs > 0 ? _timeoutMs : _sharedTimeoutMs; } set { _timeoutMs = value; } }

        public MonitorService() : this(Providers.Create()) { }

        public MonitorService(IAvevaProvider provider, int timeoutMs = 0)
        {
            _provider = provider;
            _timeoutMs = timeoutMs;  // 0: use SharedTimeoutMs
        }

        public object State()
        {
            Task<MonitorSnapshot> build;
            lock (_lock)
            {
                if (_building != null && !_building.IsCompleted) return Stale();
                int generation = _generation;
                build = Task.Run(() =>
                {
                    MonitorSnapshot snapshot = Build();
                    lock (_lock) { if (generation == _generation) _last = snapshot; }   // a build that finishes late still refreshes the cache
                    return snapshot;
                });
                _building = build;
            }

            try
            {
                if (build.Wait(TimeoutMs)) return build.Result.CopyWithStale(false);
            }
            catch (Exception)
            {
                // the build failed: fall through to the stale snapshot
            }
            return Stale();
        }

        // Last good snapshot (or an empty one) with everything that lives in memory refreshed: mode, guard states,
        // violations, activity and time. Session, database list, claims and sessions are the stale part.
        object Stale()
        {
            MonitorSnapshot last;
            lock (_lock) { last = _last; }
            MonitorSnapshot copy = last == null ? new MonitorSnapshot { Session = new MonitorSession() } : last.CopyWithStale(true);
            copy.Stale = true;
            copy.Mode = ReadOnlyMode.IsOn ? "read-only" : "edit";
            copy.ServerTimeUtc = DateTime.UtcNow.ToString("o");
            copy.Activity = new List<AuditEntry>(AuditLog.Recent(50));
            copy.Violations = new List<Violation>(RunWatch.Current.All());
            var states = GuardState.Current.Snapshot().ToDictionary(kv => kv.Key, kv => kv.Value);
            copy.Databases = copy.Databases.Select(d =>
            {
                DbState st;
                var fresh = d.Clone();
                if (d.Name != null && states.TryGetValue(d.Name, out st)) fresh.State = st.ToString().ToLowerInvariant();
                return fresh;
            }).ToList();
            return copy;
        }
        MonitorSnapshot Build()
        {
            SessionInfo info = _provider.GetSessionInfo() ?? new SessionInfo();
            GuardState guard = GuardState.Current;
            var snapshot = new MonitorSnapshot
            {
                Mode = ReadOnlyMode.IsOn ? "read-only" : "edit",
                Session = new MonitorSession
                {
                    Project = info.Project, Mdb = info.Mdb, User = info.User, Module = info.Module,
                    E3dVersion = info.E3dVersion, Port = Port()
                },
                ServerTimeUtc = DateTime.UtcNow.ToString("o")
            };
            foreach (DbInfo db in _provider.ListDatabases() ?? new DbInfo[0])
            {
                snapshot.Databases.Add(new MonitorDatabase
                {
                    Name = db.Name, Type = db.Type, Access = db.Access, IsReadOnly = db.IsReadOnly,
                    State = guard.Get(db.Name).ToString().ToLowerInvariant(),
                    HasChanged = db.HasChanged,
                    Changed = _provider.ChangedElements(db.Name)
                });
            }
            snapshot.Claims.AddRange(_provider.ClaimedRefs() ?? new string[0]);
            // Only this session is known for now (no source for the others yet).
            snapshot.Sessions.Add(info.User + " (" + info.Module + ") " + info.Project + "/" + info.Mdb);
            snapshot.Activity.AddRange(AuditLog.Recent(50));
            snapshot.Violations.AddRange(RunWatch.Current.All());
            return snapshot;
        }

        static int? Port()
        {
            try { return RequestGuards.PortOfPrefix(SimpleHttpServer.Prefix); }
            catch (Exception) { return null; }
        }
    }
}
