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
        readonly int _timeoutMs;
        readonly object _lock = new object();
        MonitorSnapshot _last;
        Task _building;

        public MonitorService() : this(Providers.Create()) { }

        public MonitorService(IAvevaProvider provider, int timeoutMs = DefaultTimeoutMs)
        {
            _provider = provider;
            _timeoutMs = timeoutMs;
        }

        public object State()
        {
            Task<MonitorSnapshot> build;
            lock (_lock)
            {
                if (_building != null && !_building.IsCompleted) return Stale();
                build = Task.Run(() =>
                {
                    MonitorSnapshot snapshot = Build();
                    lock (_lock) { _last = snapshot; }   // a build that finishes late still refreshes the cache
                    return snapshot;
                });
                _building = build;
            }

            try
            {
                if (build.Wait(_timeoutMs)) return build.Result.CopyWithStale(false);
            }
            catch (Exception)
            {
                // the build failed: fall through to the stale snapshot
            }
            return Stale();
        }

        object Stale()
        {
            lock (_lock)
            {
                MonitorSnapshot last = _last ?? new MonitorSnapshot
                {
                    Mode = ReadOnlyMode.IsOn ? "read-only" : "edit",
                    Session = new MonitorSession(),
                    ServerTimeUtc = DateTime.UtcNow.ToString("o")
                };
                return last.CopyWithStale(true);
            }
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
