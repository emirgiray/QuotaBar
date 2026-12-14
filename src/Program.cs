using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: DisableRuntimeMarshalling]

namespace QuotaBar;

internal static partial class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--dump")) return Dump();

        using var mutex = new Mutex(true, @"Local\QuotaBar.SingleInstance", out var first);
        if (!first) return 0; // already running in the tray
        return TrayApp.Run(showOnStart: args.Contains("--show"));
    }

    /// <summary>
    /// `QuotaBar.exe --dump` prints what the app sees (no tokens) — handy for debugging and bug reports.
    /// </summary>
    static int Dump()
    {
        AttachConsole(-1);
        var results = TrayApp.FetchAllAsync().GetAwaiter().GetResult();
        using var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        foreach (var r in results)
        {
            stdout.WriteLine($"[{r.Name}] plan={r.Plan ?? "-"}{(r.Error != null ? "  error=" + r.Error : "")}{(r.Note != null ? "  note=" + r.Note : "")}");
            foreach (var w in r.Windows)
                stdout.WriteLine($"  {w.Label,-22} {w.RemainingPercent,5:0}% left   {Util.ResetText(w)}");
        }
        return 0;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int AttachConsole(int pid);
}
