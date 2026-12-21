using System;
using AVEVA_Nexus.Scripts;

namespace AVEVA_Nexus.Guard
{
    // Checks every element reference of a script against the per-database state. Pure logic.
    public static class ReferenceCheck
    {
        public const int MaxReferences = 200;

        // Returns null when the script may run, otherwise the refusal message.
        // dbOf(token): database name, null when the element does not exist (a new element: allowed), may throw.
        // Exceptions are NOT caught: a throwing dbOf, or PmlScan's RegexMatchTimeoutException on pathological
        // input, propagates and the caller treats any exception as a refusal (fail closed).
        public static string Evaluate(string script, Func<string, string> dbOf, GuardState state)
        {
            var refs = PmlScan.References(script);
            if (refs.Count > MaxReferences)
                return "The script references " + refs.Count + " distinct elements (limit " + MaxReferences + "). Split it into smaller scripts.";
            foreach (var token in refs)
            {
                var db = dbOf(token);
                if (db == null) continue;
                var st = state.Get(db);
                // ValueOnly is judged before Write, as read_dbs wins.
                if (st == DbState.ValueOnly)
                {
                    if (PmlScan.UsedForEditing(script, token))
                        return token + " is in database " + db + ", which is read-only for this session: it may be queried (e.g. PSPEC), not navigated to, included or assigned.";
                }
                else if (st != DbState.Write)
                {
                    return token + " is in database " + db + ", which is blocked for writing. Allow it first or avoid touching that element.";
                }
            }
            return null;
        }
    }
}
