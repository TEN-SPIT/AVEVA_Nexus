using System;
using System.Threading;
using System.Threading.Tasks;

namespace AVEVA_Nexus.Http
{
    // The gateway's accept loop, apart from HttpListener so it can be tested. A failed accept while the listener is
    // still listening used to be retried at once, forever: under load (seen on a 2-core CI runner) GetContextAsync
    // kept failing (I/O aborted, error 995), the loop spun at full speed, no request was ever accepted (a client
    // waited 100 s) and the receive buffers it allocated on every turn exhausted the 32-bit address space
    // (OutOfMemoryException in the tests that ran after). Now each failure in a row waits a little longer (up to
    // MaxDelayMs), which hands the next accept to another thread and bounds the cost; one success resets it.
    // Pure logic: no Aveva.* references (compiled by the unit-test runner).
    public static class AcceptLoop
    {
        public const int FirstDelayMs = 10;
        public const int MaxDelayMs = 1000;

        // Delay before the next accept after `failures` failures in a row (1, 2, ...): doubles, capped.
        public static int DelayAfter(int failures)
        {
            if (failures < 1) return 0;
            long delay = FirstDelayMs;
            for (int i = 1; i < failures && delay < MaxDelayMs; i++) delay *= 2;
            return (int)Math.Min(delay, MaxDelayMs);
        }

        public static async Task RunAsync<T>(
            Func<Task<T>> accept, Action<T> handle, Func<bool> stillListening, Action<Exception> report,
            CancellationToken stop, Func<int, CancellationToken, Task> delay = null)
        {
            delay = delay ?? Task.Delay;
            int failures = 0;
            while (!stop.IsCancellationRequested)
            {
                T item;
                try
                {
                    item = await accept().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    report?.Invoke(ex);
                    bool listening;
                    try { listening = stillListening(); }
                    catch (ObjectDisposedException) { listening = false; }
                    if (!listening) return;   // closed under us: do not spin on the error
                    failures++;
                    try { await delay(DelayAfter(failures), stop).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }
                failures = 0;
                handle(item);
            }
        }
    }
}
