using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using ac = Aveva.Core.Utilities.CommandLine;
using Aveva.Core.Database;

namespace AVEVA_Nexus.Integration
{
    public class AvevaProvider : IAvevaProvider
    {
        // Created lazily and only from code running inside AvevaGate: creating a Command is an E3D call, and
        // providers are built on every request (outside the lock) by the router's controllers.
        private ac.Command _getCommand;
        private ac.Command getCommand
        {
            get { return _getCommand ?? (_getCommand = ac.Command.CreateCommand("")); }
        }

        // Runs the lines as ONE temporary macro wrapped by PmlGuard, so a PML error is caught instead of opening
        // E3D's modal alert (which hung a graphical E3D). Returns false if a line failed; message is then the text
        // E3D gave for it (null if none could be read). Must be called inside AvevaGate.
        private bool RunGuarded(IList<string> lines, out string message)
        {
            message = null;
            string path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "nexus-" + Guid.NewGuid().ToString("N") + ".pmlmac");
            try
            {
                System.IO.File.WriteAllBytes(path, Scripts.PmlGuard.MacroBytes(lines));
                bool ran = ac.Command.CreateCommand("$M/" + path.Replace('\\', '/')).RunInPdms();
                if (!ran)
                {
                    // the macro itself could not run (not a PML error inside it)
                    ac.Command.OutputAndClearError();
                    return false;
                }

                bool failed = false;
                try { failed = getCommand.GetPMLVariableBoolean(Scripts.PmlGuard.FailedVariable.ToUpper()); }
                catch (Exception) { }
                if (failed)
                {
                    try
                    {
                        string text = getCommand.GetPMLVariableString(Scripts.PmlGuard.MessageVariable.ToUpper());
                        if (!string.IsNullOrWhiteSpace(text)) message = text.Trim();
                    }
                    catch (Exception) { }
                }
                return !failed;
            }
            finally
            {
                try { System.IO.File.Delete(path); } catch (Exception) { }
            }
        }

        private static string WithMessage(string text, string message)
        {
            return message == null ? text : text + " [E3D: " + message + "]";
        }

        // Runs a PML command. A failure is reported with the command itself plus E3D's message when available.
        public bool ExecuteCommand(string command)
        {
            return AvevaGate.Run(() =>
            {
                try
                {
                    string message;
                    if (!RunGuarded(new[] { command }, out message))
                    {
                        throw new NexusException(WithMessage("PML command failed: " + command, message), 400);
                    }
                    return true;
                }
                catch (NexusException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // the stack trace goes to the log only, never into the response
                    Logging.NexusLogger.Error(ex);
                    throw new NexusException(ex.Message);
                }
            });
        }

        public string GetStringVariable(string name)
        {
            return AvevaGate.Run(() =>
            {
                RequireVariable(name);
                return Guarded(() => getCommand.GetPMLVariableString(name.ToUpper()));
            });
        }

        public double GetRealVariable(string name)
        {
            return AvevaGate.Run(() =>
            {
                RequireVariable(name);
                return Guarded(() => getCommand.GetPMLVariableReal(name.ToUpper()));
            });
        }

        public bool GetBooleanVariable(string name)
        {
            return AvevaGate.Run(() =>
            {
                RequireVariable(name);
                return Guarded(() => getCommand.GetPMLVariableBoolean(name.ToUpper()));
            });
        }

        // Elements come back in PML order (GetStringArrayFromPML needs the "!!" prefix; verified on E3D 3.1).
        public object[] GetArrayVariable(string name)
        {
            return AvevaGate.Run(() =>
            {
                RequireVariable(name);
                return Guarded(() => ac.Command.GetStringArrayFromPML("!!" + name).Cast<object>().ToArray());
            });
        }

        public object GetAttribute(
            string dbref,
            string attribute)
        {
            return AvevaGate.Run<object>(() =>
            {
                // Same checks as ReadAttributes: an unknown name gives a null attribute (seen live), which
                // GetAsString would turn into a NullReferenceException and a 500.
                DbAttribute dbAttribute = DbAttribute.GetDbAttribute(attribute);
                if (dbAttribute == null)
                    throw new NexusException("Unknown attribute '" + attribute + "'", 400);
                DbElement dbElement = DbElement.GetElement(dbref);
                if (dbElement == null || !dbElement.IsValid)
                    throw new NexusException("Element " + dbref + " not found", 404);
                return dbElement.GetAsString(dbAttribute);
            });
        }

        // GetElementType("FOO") with an unknown name crashes the E3D session, so every type is mapped through the
        // list of real types first (cached; 1884 types on E3D 3.1). Clients may give the full name (EQUIPMENT) or
        // the short name (EQUI); the result is always the full name, or null if unknown. Called inside the gate.
        private static Query.TypeNameMap _typeMap;

        private static string CanonicalType(string type)
        {
            if (_typeMap == null)
            {
                _typeMap = new Query.TypeNameMap(DbElementType.GetAllElementTypes()
                    .Select(t => new KeyValuePair<string, string>(t.Name, ShortNameOf(t)))
                    .ToList());
            }
            return _typeMap.Canonical(type);
        }

        // NEEDS LIVE VERIFICATION: DbElementType.ShortName (not used elsewhere yet). Any failure -> no short name.
        private static string ShortNameOf(DbElementType type)
        {
            try { return type.ShortName; }
            catch (Exception) { return null; }
        }

        private static string RequireType(string type)
        {
            string canonical = CanonicalType(type);
            if (canonical == null)
            {
                throw new NexusException("Unknown element type '" + type + "'", 400);
            }
            return canonical;
        }

        // A validated reference (dbref "=123/45" or name "/NAME", see PmlInputValidator.ElementRef) to a valid
        // element, or null. Names go through the database API (MDB.FindElement), never into PML, so names with
        // quotes work. Called inside the gate.
        private static DbElement FindByRef(string reference)
        {
            try
            {
                return FindByRefStrict(reference);
            }
            catch (Exception)
            {
                return null;
            }
        }

        // Same lookup, but E3D failures propagate: null only when the lookup cleanly finds no valid element.
        private static DbElement FindByRefStrict(string reference)
        {
            if (string.IsNullOrEmpty(reference)) return null;
            DbElement element = reference.StartsWith("=")
                ? DbElement.GetElement(reference)
                : MDB.CurrentMDB.FindElement(reference);
            if ((element == null || !element.IsValid) && reference.StartsWith("/") && reference.Length > 1)
            {
                // NEEDS LIVE VERIFICATION: in case FindElement expects the name without its leading '/'
                element = MDB.CurrentMDB.FindElement(reference.Substring(1));
            }
            return element != null && element.IsValid ? element : null;
        }

        private static string TypeOf(DbElement element)
        {
            try { return element.GetElementType().Name; }
            catch (Exception) { return null; }
        }

        private static string NameOf(DbElement element)
        {
            try { return element.GetAsString(DbAttribute.GetDbAttribute("NAME")); }
            catch (Exception) { return null; }
        }

        public string ResolveRef(string reference)
        {
            return AvevaGate.Run(() =>
            {
                DbElement element = FindByRef(reference);
                return element == null ? null : RefOf(element);
            });
        }

        public ResolvedElement[] Resolve(IList<string> references)
        {
            return AvevaGate.Run(() => references.Select(reference =>
            {
                DbElement element = FindByRef(reference);
                return new ResolvedElement
                {
                    Name = reference,
                    Dbref = element == null ? null : RefOf(element),
                    Type = element == null ? null : TypeOf(element)
                };
            }).ToArray());
        }

        // The whole walk runs in ONE gate call (one hop to the interface thread in graphical sessions).
        public TreeResult GetTree(string dbref, int depth, string type, int limit)
        {
            return AvevaGate.Run(() =>
            {
                DbElement root = RequireElement(dbref);
                string wanted = type == null ? null : RequireType(type);

                var result = new TreeResult
                {
                    Root = new TreeNode { Dbref = RefOf(root), Type = TypeOf(root), Name = NameOf(root) }
                };
                result.Truncated = Query.TreeWalk.Walk<DbElement>(
                    root,
                    element => element.Members(),
                    element => wanted == null || string.Equals(TypeOf(element), wanted, StringComparison.OrdinalIgnoreCase),
                    depth,
                    limit,
                    (element, owner, level) => result.Items.Add(new TreeItem
                    {
                        Dbref = RefOf(element),
                        Type = TypeOf(element),
                        Name = NameOf(element),
                        Depth = level,
                        Owner = RefOf(owner)
                    }));
                return result;
            });
        }

        // A scope is a dbref ("=123/45") or a name ("/SITE-NAME"). Called inside the gate.
        private static bool ScopeExists(string scope)
        {
            try
            {
                DbElement element = scope.StartsWith("=")
                    ? DbElement.GetElement(scope)
                    : MDB.CurrentMDB.FindElement(scope);
                return element != null && element.IsValid;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public string[] CollectRefs(string type, string scope, string where)
        {
            return AvevaGate.Run(() =>
            {
                type = RequireType(type);

                // PML answers an unknown scope with an empty result, which callers read as "nothing here".
                if (scope != null && !ScopeExists(scope))
                {
                    throw new NexusException("Scope '" + scope + "' not found", 404);
                }

                string command = "var !!nexusQ collect all " + type
                    + (where != null ? " with (" + where + ")" : "")
                    + (scope != null ? " for " + scope : "");

                string collectMessage;
                if (!RunGuarded(new[] { command }, out collectMessage))
                {
                    throw new NexusException(WithMessage(
                        "PML collect failed (check the where condition and scope): " + command, collectMessage), 400);
                }

                string[] refs = ac.Command.GetStringArrayFromPML("!!nexusQ");

                // best-effort cleanup of the temporary global
                if (!ac.Command.CreateCommand("!!nexusQ.delete()").RunInPdms())
                {
                    ac.Command.OutputAndClearError();
                }
                return refs;
            });
        }

        public RunResult RunScript(IList<ScriptUnit> units, IList<string> returnVariables)
        {
            return AvevaGate.Run(() =>
            {
                var result = new RunResult();
                foreach (ScriptUnit unit in units)
                {
                    string message;
                    if (!RunGuarded(unit.Lines, out message))
                    {
                        result.Errors.Add(WithMessage(unit.IsBlock
                            ? "PML block failed (lines " + unit.FirstLine + "-" + unit.LastLine + "): " + unit.Lines[0]
                            : "PML command failed: " + unit.Lines[0], message));
                    }
                }
                foreach (string name in returnVariables)
                {
                    result.Values[name] = ReadGlobal(name);
                }
                result.Ok = result.Errors.Count == 0;
                return result;
            });
        }

        // Typed read of a global variable: arrays as string[], REAL as double, BOOLEAN as bool, the rest as text.
        // Undefined (or unreadable) variables give null.
        private object ReadGlobal(string name)
        {
            if (!VariableExists(name))
            {
                return null;
            }

            string kind = QueryText("!!nexusKind = !!" + name + ".objectType()", "NEXUSKIND");
            if (kind == "ARRAY")
            {
                return ac.Command.GetStringArrayFromPML("!!" + name);
            }

            string text = QueryText("!!nexusText = !!" + name + ".string()", "NEXUSTEXT");
            if (text == null)
            {
                return null;
            }
            switch (kind)
            {
                case "REAL":
                    double number;
                    return double.TryParse(text, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out number) ? (object)number : text;
                case "BOOLEAN":
                    return string.Equals(text, "TRUE", StringComparison.OrdinalIgnoreCase);
                default:
                    return text;
            }
        }

        private string QueryText(string command, string variable)
        {
            if (!ac.Command.CreateCommand(command).RunInPdms())
            {
                ac.Command.OutputAndClearError();
                return null;
            }
            return getCommand.GetPMLVariableString(variable);
        }

        // Module has no PML/API accessor; the TTY module process runs with "-modulename=Design", so it is read from
        // the command line. Version comes from the running executable. Each value is null if unavailable.
        public SessionInfo GetSessionInfo()
        {
            return AvevaGate.Run(() => new SessionInfo
            {
                Project = Safe(() => Project.CurrentProject.Code),
                Mdb = Safe(() => MDB.CurrentMDB.Name),
                User = Safe(() => Project.CurrentProject.UserName),
                Module = Safe(() =>
                {
                    var match = System.Text.RegularExpressions.Regex.Match(
                        Environment.CommandLine, @"-modulename=(\S+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    return match.Success ? match.Groups[1].Value : null;
                }),
                E3dVersion = Safe(() => System.Diagnostics.Process.GetCurrentProcess().MainModule.FileVersionInfo.ProductVersion)
            });
        }

        private static string Safe(Func<string> read)
        {
            try { return read(); }
            catch (Exception) { return null; }
        }

        public bool ElementExists(string dbref)
        {
            return AvevaGate.Run(() => DbElement.GetElement(dbref).IsValid);
        }

        private static DbElement RequireElement(string dbref)
        {
            DbElement element = DbElement.GetElement(dbref);
            if (!element.IsValid)
            {
                throw new NexusException("Element " + dbref + " not found", 404);
            }
            return element;
        }

        private static string RefOf(DbElement element)
        {
            return element.GetAsString(DbAttribute.GetDbAttribute("REF"));
        }

        public string[] GetChildRefs(string dbref, string type)
        {
            return AvevaGate.Run(() =>
            {
                DbElement element = RequireElement(dbref);
                if (type != null) type = RequireType(type);

                var refs = new List<string>();
                foreach (DbElement member in element.Members())
                {
                    if (type != null && !string.Equals(member.GetElementType().Name, type, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    refs.Add(RefOf(member));
                }
                return refs.ToArray();
            });
        }

        public string GetOwnerRef(string dbref)
        {
            return AvevaGate.Run(() =>
            {
                DbElement element = RequireElement(dbref);
                // WORLD has no owner: Owner is null or invalid, and reading REF of it throws (was a 500).
                try
                {
                    DbElement owner = element.Owner;
                    return owner == null || !owner.IsValid ? null : RefOf(owner);
                }
                catch (Exception)
                {
                    return null;
                }
            });
        }

        public string[] GetAttributeNames(string type)
        {
            return AvevaGate.Run(() =>
            {
                DbElementType elementType = DbElementType.GetElementType(RequireType(type));
                return elementType.SystemAttributes()
                    .Concat(elementType.GetAllUdas())
                    .Select(a => a.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            });
        }

        public Dictionary<string, object> ReadAttributes(string dbref, IList<string> attributes)
        {
            return AvevaGate.Run(() =>
            {
                var values = new Dictionary<string, object>();
                DbElement element = DbElement.GetElement(dbref);
                foreach (string name in attributes)
                {
                    object value = null;
                    try
                    {
                        DbAttribute attribute = DbAttribute.GetDbAttribute(name);
                        if (attribute != null && element.IsValid)
                        {
                            value = element.GetAsString(attribute);
                        }
                    }
                    catch (Exception)
                    {
                        value = null;
                    }
                    values[name] = value;
                }
                return values;
            });
        }

        // ---- guard seam: databases, parking, saving, claims, events ---------------------------------------------
        // API-based unless a member says PML. None of this could be run against a live E3D when it was written.

        private static Db[] CurrentDbs()
        {
            return MDB.CurrentMDB.GetDBArray() ?? new Db[0];
        }

        private static string DbNameOf(DbElement element)
        {
            Db db = element.Db;
            return db == null ? null : db.Name;
        }

        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public DbInfo[] ListDatabases()
        {
            return AvevaGate.Run(() => CurrentDbs().Select(db => new DbInfo
            {
                Name = db.Name,
                Type = db.Type.ToString(),
                Access = db.IsReadOnly ? "READ" : "WRITE",
                IsReadOnly = db.IsReadOnly,
                HasChanged = db.HasChangedThisSession
            }).ToArray());
        }

        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public string DbOf(string reference)
        {
            return AvevaGate.Run(() =>
            {
                // null ONLY for a clean "no such element"; any E3D failure throws (the guard must fail closed).
                DbElement element;
                try { element = FindByRefStrict(reference); }
                catch (NexusException) { throw; }
                catch (Exception ex)
                {
                    Logging.NexusLogger.Error(ex);
                    throw new NexusException("Cannot determine the database of " + reference + ": " + ex.Message, 500);
                }
                if (element == null) return null;
                string name;
                try { name = DbNameOf(element); }
                catch (Exception ex)
                {
                    Logging.NexusLogger.Error(ex);
                    throw new NexusException("Cannot determine the database of " + reference + ": " + ex.Message, 500);
                }
                if (string.IsNullOrEmpty(name))
                    throw new NexusException("Cannot determine the database of " + reference, 500);
                return name;
            });
        }

        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public string CurrentDb()
        {
            return AvevaGate.Run(() =>
            {
                try
                {
                    DbElement current = CurrentElement.Element;
                    return current == null || !current.IsValid ? null : DbNameOf(current);
                }
                catch (Exception)
                {
                    return null;
                }
            });
        }

        // PML route: the API has no verified way to move the current element to the WORLD.
        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public void ParkAtWorld()
        {
            AvevaGate.Run(() =>
            {
                string message;
                if (!RunGuarded(new[] { "/*" }, out message))
                    throw new NexusException(WithMessage("Cannot move to the WORLD", message), 400);
                return true;
            });
        }

        private static Db RequireDb(string name)
        {
            Db db = CurrentDbs().FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            if (db == null) throw new NexusException("Database '" + name + "' not found in the current MDB", 404);
            return db;
        }

        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public void SaveWork(string db)
        {
            AvevaGate.Run(() =>
            {
                Db target = RequireDb(db);
                bool saved;
                try { saved = MDB.CurrentMDB.SaveWork(new[] { target }, "Nexus"); }
                catch (Exception ex)
                {
                    Logging.NexusLogger.Error(ex);
                    throw new NexusException("Save failed: " + ex.Message, 400);
                }
                if (!saved)
                {
                    string errors = null;
                    try { errors = Convert.ToString(MDB.CurrentMDB.RetrieveErrors()); } catch (Exception) { }
                    throw new NexusException("Save failed" + (string.IsNullOrWhiteSpace(errors) ? "" : ": " + errors.Trim()), 400);
                }
                MDB.CurrentMDB.ReleaseAll();
                return true;
            });
        }

        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public void DiscardChanges(string db)
        {
            AvevaGate.Run(() =>
            {
                // Verified live: QuitWork alone returned true and the created elements survived. See DiscardSequence.
                Db target = RequireDb(db);
                Guard.DiscardSequence.Run(db,
                    () => MDB.CurrentMDB.QuitWork(new[] { target }),
                    () => MDB.CurrentMDB.GetWork(new[] { target }),
                    () => StillChanged(target, db));
                return true;
            });
        }

        // After a discard: the user's changes of that database if the API lists them, else the database's own flag.
        private static bool StillChanged(Db target, string db)
        {
            try
            {
                DbUserChanges changes = MDB.CurrentUserChanges;
                if (changes != null)
                    return ChangedElementsOf(changes).Any(e => string.Equals(DbNameOf(e), db, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                Logging.NexusLogger.Error(ex);
            }
            return target.HasChangedThisSession;
        }

        // PML route (Q CLAIMLIST): no API member lists this session's claims. The output format is unverified.
        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public string[] ClaimedRefs()
        {
            return AvevaGate.Run(() =>
            {
                string message;
                if (!RunGuarded(new[] { "var !!nexusClaims claimlist" }, out message))
                    throw new NexusException(WithMessage("Cannot list claims", message), 400);
                // Verified live: E3D can leave a STRING in the variable (no claims), and GetStringArrayFromPML then
                // runs !!x.size(), which raises a modal error dialog on every call (the panel polls this).
                // So ask for the type first and only use the array reader on a real ARRAY.
                string[] refs;
                string kind = QueryText("!!nexusKind = !!nexusClaims.objectType()", "NEXUSKIND");
                if (kind == "ARRAY")
                {
                    refs = ac.Command.GetStringArrayFromPML("!!nexusClaims");
                }
                else
                {
                    string text = QueryText("!!nexusText = !!nexusClaims.string()", "NEXUSTEXT") ?? "";
                    refs = text.Split(new[] { ' ', '\t', '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Where(t => t.StartsWith("=", StringComparison.Ordinal) || t.StartsWith("/", StringComparison.Ordinal))
                        .ToArray();
                }
                if (!ac.Command.CreateCommand("!!nexusClaims.delete()").RunInPdms()) ac.Command.OutputAndClearError();
                return refs;
            });
        }

        // MDB.CurrentUserChanges (creations, modifications, moves, member changes) filtered by database; null if
        // the API fails (no invented fallback).
        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public string[] ChangedElements(string db)
        {
            return AvevaGate.Run(() =>
            {
                try
                {
                    DbUserChanges changes = MDB.CurrentUserChanges;
                    if (changes == null) return null;
                    return ChangedElementsOf(changes)
                        .Where(e => string.Equals(DbNameOf(e), db, StringComparison.OrdinalIgnoreCase))
                        .Select(RefOf)
                        .Distinct()
                        .ToArray();
                }
                catch (Exception ex)
                {
                    Logging.NexusLogger.Error(ex);
                    return null;
                }
            });
        }

        private static IEnumerable<DbElement> ChangedElementsOf(DbUserChanges changes)
        {
            return (changes.GetCreations() ?? new DbElement[0])
                .Concat(changes.GetModified() ?? new DbElement[0])
                .Concat(changes.GetMoved() ?? new DbElement[0])
                .Concat(changes.GetMemberChanges() ?? new DbElement[0])
                .Where(e => e != null && e.IsValid);
        }

        // Database name for a touch event; null (reported as "?") when it cannot be resolved, even if E3D throws.
        private static string TouchedDb(DbElement element)
        {
            try { return DbNameOf(element); }
            catch (Exception) { return null; }
        }

        private static readonly object ListenerLock = new object();
        private static Action<string, string> _onTouch;
        private static Action _onMdbChanged;
        private static bool _claimSubscribed, _changesSubscribed, _mdbSubscribed;

        // True only after BOTH E3D events (claim and change) were subscribed.
        public bool TouchEventsActive
        {
            get { lock (ListenerLock) { return _claimSubscribed && _changesSubscribed; } }
        }

        // Subscribes once per process; later calls only replace the callback, and retry a subscription that failed
        // before (each event has its own flag, so a retry never adds a handler twice). It runs inside AvevaGate
        // (E3D's thread rules). TouchEventsActive is true only when both += succeeded; PmlService refuses writable
        // runs meanwhile. The handlers run on the thread E3D raised the event on and read the element directly,
        // NOT through AvevaGate: taking the gate there could deadlock a graphical session (the gate holder waits
        // for the interface thread, which waits for the gate).
        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public void SetTouchListener(Action<string, string> onTouch)
        {
            lock (ListenerLock)
            {
                _onTouch = onTouch;
                if (_claimSubscribed && _changesSubscribed) return;
            }
            AvevaGate.Run(() =>
            {
                lock (ListenerLock)
                {
                    if (!_claimSubscribed)
                    {
                        DatabaseService.Claim += (sender, e) =>
                        {
                            try
                            {
                                var callback = _onTouch;
                                if (callback == null) return;
                                // "?" when the database cannot be resolved: the run watch treats it as a violation (fail closed)
                                string db = e.Element == null ? null : TouchedDb(e.Element);
                                callback(db ?? "?", "claim");
                            }
                            catch (Exception ex) { Logging.NexusLogger.Error(ex); }
                        };
                        _claimSubscribed = true;
                    }
                    if (!_changesSubscribed)
                    {
                        DatabaseService.Changes += (sender, e) =>
                        {
                            try
                            {
                                var callback = _onTouch;
                                if (callback == null || e.ChangeList == null) return;
                                // "?" for an element whose database cannot be resolved (fail closed in the run watch)
                                foreach (string db in ChangedElementsOf(e.ChangeList).Select(el => TouchedDb(el) ?? "?").Distinct())
                                    callback(db, "change");
                            }
                            catch (Exception ex) { Logging.NexusLogger.Error(ex); }
                        };
                        _changesSubscribed = true;
                    }
                    return true;
                }
            });
        }

        // UNVERIFIED live in E3D 3.1 (Task 1/13 spike)
        public void SetMdbListener(Action onMdbChanged)
        {
            lock (ListenerLock)
            {
                _onMdbChanged = onMdbChanged;
                if (_mdbSubscribed) return;
                _mdbSubscribed = true;
            }
            EventHandler handler = (sender, e) =>
            {
                try { var callback = _onMdbChanged; if (callback != null) callback(); }
                catch (Exception ex) { Logging.NexusLogger.Error(ex); }
            };
            DatabaseService.MDBOpened += handler;
            DatabaseService.MDBClosed += handler;
        }

        private void RequireVariable(string name)
        {
            if (!VariableExists(name))
            {
                throw new VariableNotFoundException(name);
            }
        }

        private static T Guarded<T>(Func<T> read)
        {
            try
            {
                return read();
            }
            catch (Exception ex)
            {
                Logging.NexusLogger.Error(ex);
                throw new NexusException(ex.Message);
            }
        }

        private bool VariableExists(string name)
        {
            try
            {
                getCommand.CommandString =
                    $"!!varExist = object boolean()";
                getCommand.RunInPdms();

                getCommand.CommandString =
                    $"!!varExist = defined( !!{name} )";
                getCommand.RunInPdms();

                return getCommand.GetPMLVariableBoolean("VAREXIST");
            }
            catch
            {
                return false;
            }
        }
    }

    // Production default of the composition root (see Providers.cs): the real provider.
    public static partial class Providers
    {
        static partial void CreateDefault(ref IAvevaProvider provider)
        {
            provider = new AvevaProvider();
        }
    }
}
