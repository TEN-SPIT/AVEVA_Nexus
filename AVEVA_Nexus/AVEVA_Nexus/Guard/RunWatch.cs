using System;
using System.Collections.Generic;
using System.Linq;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Logging;

namespace AVEVA_Nexus.Guard
{
    // Watches E3D claim/change events while a guarded script runs. A touch of a database that is not Write in the
    // run's snapshot (or of one the snapshot does not know, including "?") is a violation: it is recorded and
    // Nexus switches to read-only. Outside a Begin window nothing happens. Thread-safe; OnTouch never throws
    // (it is called from E3D's event thread). Pure logic: no Aveva.* references.
    public sealed class RunWatch
    {
        public static RunWatch Current = new RunWatch();

        const int MaxKept = 200;

        // The violations seen while one run was active; disposing it closes the window.
        public sealed class Window : IDisposable
        {
            internal RunWatch Owner;
            internal GuardState Snapshot;
            internal readonly List<Violation> Seen = new List<Violation>();

            public IList<Violation> Violations
            {
                get { lock (Owner._lock) { return Seen.ToList(); } }
            }

            public void Dispose()
            {
                lock (Owner._lock) { Owner._windows.Remove(this); }
            }
        }

        readonly object _lock = new object();
        readonly List<Violation> _all = new List<Violation>();
        // Open windows (overlapping or nested ones are all kept; one ending never closes another).
        readonly List<Window> _windows = new List<Window>();

        public Window Begin(GuardState snapshot)
        {
            var w = new Window { Owner = this, Snapshot = snapshot ?? new GuardState() };
            lock (_lock) { _windows.Add(w); }
            return w;
        }

        public IList<Violation> Pending()
        {
            lock (_lock) { return _all.Where(v => !v.Acknowledged).ToList(); }
        }

        public IList<Violation> All()
        {
            lock (_lock) { return _all.ToList(); }
        }

        public void Acknowledge()
        {
            lock (_lock) { foreach (var v in _all) v.Acknowledged = true; }
        }

        public void ResetForTests()
        {
            lock (_lock) { _all.Clear(); _windows.Clear(); }
        }

        public void OnTouch(string db, string kind)
        {
            try
            {
                bool violated = false;
                lock (_lock)
                {
                    if (_windows.Count == 0) return;
                    Violation v = null;
                    // Judged against every open window (fail closed when windows overlap).
                    foreach (var w in _windows)
                    {
                        if (db != null && w.Snapshot.Has(db) && w.Snapshot.Get(db) == DbState.Write) continue;
                        if (v == null)
                        {
                            v = new Violation
                            {
                                Utc = DateTime.UtcNow,
                                Db = db,
                                Kind = kind,
                                Detail = "A script touched (" + kind + ") an element in database " + (db ?? "?") +
                                         (db == "?" || db == null ? " (database unknown)" : ", which was not open for writing") + "."
                            };
                            _all.Add(v);
                            if (_all.Count > MaxKept) _all.RemoveRange(0, _all.Count - MaxKept);
                        }
                        w.Seen.Add(v);
                    }
                    violated = v != null;
                }
                if (violated) ReadOnlyMode.SetWritable(false);
            }
            catch (Exception ex)
            {
                try { NexusLogger.Error(ex); } catch { }
            }
        }
    }
}
