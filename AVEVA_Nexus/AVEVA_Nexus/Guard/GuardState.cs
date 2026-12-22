using System;
using System.Collections.Generic;
using System.Linq;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Models;

namespace AVEVA_Nexus.Guard
{
    public enum DbState { Blocked, ValueOnly, Write }

    // Per-database write permission of the session. Thread-safe. Pure logic: no Aveva.* references.
    public sealed class GuardState
    {
        public static GuardState Current = new GuardState();

        readonly object _lock = new object();
        readonly Dictionary<string, DbState> _states = new Dictionary<string, DbState>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, DbState> _defaults = new Dictionary<string, DbState>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, bool> _readOnly = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _order = new List<string>();

        // The E3D API (DbType.ToString()) says "Catalogue"; "Catalog" is its alias and "CATA" the PML name. Specifications
        // live in catalogue databases too: E3D has no separate type for them.
        static readonly HashSet<string> CatalogueTypes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Catalogue", "Catalog", "CATA" };

        // ValueOnly for catalogue databases and for those E3D holds read-only (they can only be referenced), else Blocked.
        static DbState DefaultFor(DbInfo d)
        {
            return d.IsReadOnly || CatalogueTypes.Contains(d.Type ?? "") ? DbState.ValueOnly : DbState.Blocked;
        }

        public void Reset(IEnumerable<DbInfo> dbs)
        {
            lock (_lock)
            {
                _states.Clear(); _defaults.Clear(); _readOnly.Clear(); _order.Clear();
                foreach (var d in dbs ?? Enumerable.Empty<DbInfo>())
                {
                    if (d == null || string.IsNullOrEmpty(d.Name) || _states.ContainsKey(d.Name)) continue;
                    var st = DefaultFor(d);
                    _order.Add(d.Name);
                    _states[d.Name] = st;
                    _defaults[d.Name] = st;
                    _readOnly[d.Name] = d.IsReadOnly;
                }
            }
        }

        public DbState Get(string db)
        {
            lock (_lock)
            {
                DbState st;
                return db != null && _states.TryGetValue(db, out st) ? st : DbState.Blocked;
            }
        }

        public bool Has(string db)
        {
            lock (_lock) { return db != null && _states.ContainsKey(db); }
        }

        public void Set(string db, DbState state)
        {
            lock (_lock)
            {
                if (db == null || !_states.ContainsKey(db))
                    throw new NexusException("Unknown database: " + db, 409);
                if (state == DbState.Write && _readOnly[db])
                    throw new NexusException("Database " + db + " is read-only and cannot be set to Write.", 400);
                _states[db] = state;
            }
        }

        // Edit on the whole MDB: Write for every database that E3D does not hold read-only. Catalogues
        // included: Design holds them read-only, Paragon opens them to be edited. Returns how many are Write now.
        public int GrantWriteToAll()
        {
            lock (_lock)
            {
                int count = 0;
                foreach (var k in _order)
                {
                    if (_readOnly[k]) continue;
                    _states[k] = DbState.Write;
                    count++;
                }
                return count;
            }
        }

        // Back to the defaults: catalogue and read-only databases ValueOnly, the rest Blocked.
        public void PanicAll()
        {
            lock (_lock)
            {
                foreach (var k in _order) _states[k] = _defaults[k];
            }
        }

        public IList<KeyValuePair<string, DbState>> Snapshot()
        {
            lock (_lock)
            {
                return _order.Select(k => new KeyValuePair<string, DbState>(k, _states[k])).ToList();
            }
        }

        // Independent copy, so a run is not affected by changes made while it executes.
        public GuardState Clone()
        {
            var c = new GuardState();
            lock (_lock)
            {
                c._order.AddRange(_order);
                foreach (var k in _order)
                {
                    c._states[k] = _states[k];
                    c._defaults[k] = _defaults[k];
                    c._readOnly[k] = _readOnly[k];
                }
            }
            return c;
        }
    }
}
