using System.Runtime.CompilerServices;
using System.Text;

namespace Nexus.Tests
{
    // .NET (Core) only knows UTF-8/UTF-16/ASCII/Latin-1 until the code-page provider is registered; the add-in runs
    // on .NET Framework, where cp1252 is built in. Registered before any test runs.
    internal static class CodePages
    {
        [ModuleInitializer]
        internal static void Register()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
    }
}
