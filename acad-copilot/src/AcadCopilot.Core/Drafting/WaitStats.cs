using System.Globalization;
using System.Text;

namespace AcadCopilot.Core.Drafting;

/// <summary>
/// Counts how the drafting engine's waits for AutoCAD ended (<see cref="WaitExit"/>) and how long they took, for the
/// per-step and per-call lines in addin.log (scripts\copilot-log.ps1 shows and totals them). Not thread-safe: used on
/// AutoCAD's main thread only.
/// </summary>
public sealed class WaitStats
{
    private static readonly WaitExit[] AllExits = Enum.GetValues<WaitExit>();
    private readonly int[] _counts = new int[AllExits.Length];
    private readonly long[] _milliseconds = new long[AllExits.Length];

    /// <summary>Number of waits recorded.</summary>
    public int Count { get; private set; }

    /// <summary>Milliseconds spent in all recorded waits.</summary>
    public long TotalMs { get; private set; }

    /// <summary>Milliseconds spent in waits that ended on a fallback timer (<see cref="WaitExit.Fallback"/>, <see cref="WaitExit.SettleTimeout"/>).</summary>
    public long FallbackMs => MillisecondsOf(WaitExit.Fallback) + MillisecondsOf(WaitExit.SettleTimeout);

    /// <summary>The short name used in the log ("prompt-event", "fallback-2s"...).</summary>
    public static string Name(WaitExit exit) => exit switch
    {
        WaitExit.Ended => "ended",
        WaitExit.PromptEvent => "prompt-event",
        WaitExit.NewPrompt => "new-prompt",
        WaitExit.LastPrompt => "lastprompt",
        WaitExit.Quiet => "quiet",
        WaitExit.Fallback => "fallback-2s",
        WaitExit.NoEvidence => "no-evidence-400",
        WaitExit.NoEvidenceBlind => "no-evidence-1200",
        WaitExit.SettleWaiting => "settle-waiting",
        WaitExit.SettleQuiet => "settle-quiet",
        WaitExit.SettleTimeout => "settle-3s",
        WaitExit.Timeout => "timeout",
        WaitExit.Dialog => "dialog",
        WaitExit.TextEditor => "text-editor",
        WaitExit.Cancelled => "cancelled",
        WaitExit.UserCancelled => "user-esc",
        WaitExit.CancelledByAutoCad => "acad-cancel",
        WaitExit.Vetoed => "vetoed",
        WaitExit.DrawingChanged => "drawing-changed",
        _ => exit.ToString().ToLowerInvariant(),
    };

    /// <summary>Records one wait.</summary>
    public void Add(WaitExit exit, long elapsedMs)
    {
        var index = Array.IndexOf(AllExits, exit);
        if (index < 0)
        {
            return;
        }

        var ms = Math.Max(0, elapsedMs);
        _counts[index]++;
        _milliseconds[index] += ms;
        Count++;
        TotalMs += ms;
    }

    /// <summary>Adds every wait of <paramref name="other"/>.</summary>
    public void Add(WaitStats other)
    {
        ArgumentNullException.ThrowIfNull(other);
        for (var i = 0; i < AllExits.Length; i++)
        {
            _counts[i] += other._counts[i];
            _milliseconds[i] += other._milliseconds[i];
        }

        Count += other.Count;
        TotalMs += other.TotalMs;
    }

    /// <summary>Forgets every recorded wait.</summary>
    public void Clear()
    {
        Array.Clear(_counts);
        Array.Clear(_milliseconds);
        Count = 0;
        TotalMs = 0;
    }

    /// <summary>Number of waits that ended with <paramref name="exit"/>.</summary>
    public int CountOf(WaitExit exit)
    {
        var index = Array.IndexOf(AllExits, exit);
        return index < 0 ? 0 : _counts[index];
    }

    /// <summary>Milliseconds spent in waits that ended with <paramref name="exit"/>.</summary>
    public long MillisecondsOf(WaitExit exit)
    {
        var index = Array.IndexOf(AllExits, exit);
        return index < 0 ? 0 : _milliseconds[index];
    }

    /// <summary>
    /// The exits, most frequent first (ties in <see cref="WaitExit"/> order): "prompt-event 2 avg 45 ms, ended 1 avg 80 ms";
    /// empty when nothing was recorded.
    /// </summary>
    public string Describe()
    {
        var text = new StringBuilder();
        foreach (var index in Enumerable.Range(0, AllExits.Length).Where(i => _counts[i] > 0).OrderByDescending(i => _counts[i]).ThenBy(i => i))
        {
            if (text.Length > 0)
            {
                text.Append(", ");
            }

            text.Append(CultureInfo.InvariantCulture, $"{Name(AllExits[index])} {_counts[index]} avg {_milliseconds[index] / _counts[index]} ms");
        }

        return text.ToString();
    }

    /// <summary>
    /// The wait part of a step line: "; waits 3 in 170 ms: prompt-event 2 avg 45 ms, ended 1 avg 80 ms" (empty when
    /// nothing was recorded).
    /// </summary>
    public string DescribeForStep() =>
        Count == 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"; waits {Count} in {TotalMs} ms: {Describe()}");

    /// <summary>
    /// The per-call line: "run_commands 'Walls' waits: 12 in 900 ms of 2400 ms total; prompt-event 8 avg 60 ms, ended 4 avg 105 ms."
    /// </summary>
    public string DescribeForRun(string title, long totalMs) =>
        string.Create(CultureInfo.InvariantCulture, $"run_commands '{title}' waits: {Count} in {TotalMs} ms of {Math.Max(0, totalMs)} ms total") +
        (Count == 0 ? "." : "; " + Describe() + ".");
}
