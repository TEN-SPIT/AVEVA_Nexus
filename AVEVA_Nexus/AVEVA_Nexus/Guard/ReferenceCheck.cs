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
                        return token + " is in database " + db + ", which is read-only for this session: it may be used as a value (e.g. PSPEC, SPREF), not navigated to, included or assigned.";
                }
                else if (st != DbState.Write)
                {
                    return token + " is in database " + db + ", which is blocked in this session. Only the person at E3D can open it: \"Permitir edici\u00f3n\" in the Nexus window "
                        + "(every database E3D does not hold read-only), or this database alone in the \"Permisos\" tab of the Nexus panel "
                        + "(Panel button of the NexusMCP form in E3D). Otherwise avoid that element.";
                }
            }
            return null;
        }
    }
}
