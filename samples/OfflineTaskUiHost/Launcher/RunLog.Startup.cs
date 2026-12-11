using System.Diagnostics;

namespace Node.Host;

internal static partial class RunLog
{
    // Generic local lifecycle diagnostics only. Never accepts request bodies, URLs or credentials.
    public static StartupTrace BeginStartup() => new();

    internal sealed class StartupTrace : IDisposable
    {
        private readonly object gate = new();
        private readonly string trace = Guid.NewGuid().ToString("N");
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private readonly System.Threading.Timer timer;
        private string stage = "entry", task = "unassigned";
        private long stageStarted;
        private bool closed;

        internal StartupTrace()
        {
            Log("INFO", "begin");
            Log("INFO", "stage-begin");
            timer = new System.Threading.Timer(_ => ReportWait(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }

        public void Step(string name)
        {
            lock (gate)
            {
                if (closed) return;
                Log("INFO", "stage-end");
                stage = Code(name); stageStarted = elapsed.ElapsedMilliseconds;
                Log("INFO", "stage-begin");
            }
        }

        public void AttachTask(string id)
        {
            lock (gate)
            {
                if (closed || !Guid.TryParse(id, out var parsed)) return;
                task = parsed.ToString("N"); Log("INFO", "task-bound");
            }
        }

        // Same callback as the low-frequency timer; callable by the offline logger fixture.
        private void ReportWait()
        {
            lock (gate) { if (!closed) Log("WARN", "waiting"); }
        }

        public void Complete() => Close("INFO", "completed");
        public void Cancelled() => Close("WARN", "cancelled");
        public void Blocked(string reason) => Close("WARN", "blocked", "reason=" + Code(reason));
        public void Failed(Exception error) => Close("ERROR", "failed",
            $"type={Code(error.GetType().Name)} hresult=0x{error.HResult:X8}");

        private void Close(string level, string action, string detail = "")
        {
            lock (gate)
            {
                if (closed) return;
                Log(level, "stage-end", "outcome=" + action);
                Log(level, action, detail);
                closed = true; timer.Dispose();
            }
        }

        private void Log(string level, string action, string detail = "")
            => Write(level, "startup", action,
                $"trace={trace} task={task} stage={stage} elapsedMs={elapsed.ElapsedMilliseconds} stageMs={elapsed.ElapsedMilliseconds - stageStarted}" +
                (detail.Length == 0 ? "" : " " + detail));

        private static string Code(string value)
            => !string.IsNullOrEmpty(value) && value.Length <= 64 &&
                value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? value : "unspecified";

        public void Dispose() => Close("WARN", "incomplete");
    }
}
