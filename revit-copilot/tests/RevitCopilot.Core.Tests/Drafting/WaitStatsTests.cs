using System.Text.RegularExpressions;
using RevitCopilot.Core.Drafting;

namespace RevitCopilot.Core.Tests.Drafting;

public sealed class WaitStatsTests
{
    // The patterns scripts\copilot-log.ps1 parses addin.log with (keep in sync).
    private static readonly Regex StepRx = new(
        @"^run_commands '(?<title>.*)' step (?<i>\d+)/(?<n>\d+) (?<body>.*): (?<status>Finished|LeftWaiting|Cancelled|Failed|NotRun|Completed) in (?<ms>\d+) ms(?<rest>.*)$");

    private static readonly Regex WaitsRx = new(
        @"^run_commands '(?<title>.*)' waits: (?<n>\d+) in (?<wms>\d+) ms of (?<ms>\d+) ms total(?:; (?<paths>.*?))?\.$");

    private static readonly Regex PathRx = new(@"(?<name>[a-z0-9-]+) (?<count>\d+) avg (?<avg>\d+) ms");

    private static readonly Regex StageStartRx = new(@"^run_commands '(?<title>.*)': (?<n>\d+) steps, (?<mode>\w+) mode\.$");

    private static readonly Regex StageEndRx = new(
        @"^run_commands '(?<title>.*)': (?<outcome>Completed|Stopped|Cancelled|Failed), (?<run>\d+)/(?<total>\d+) steps, (?<c>\d+) created, (?<m>\d+) modified, (?<e>\d+) erased in (?<ms>\d+) ms");

    [Fact]
    public void Describe_lists_the_most_frequent_exits_first_with_their_average()
    {
        var stats = new WaitStats();
        stats.Add(WaitExit.Ended, 80);
        stats.Add(WaitExit.PromptEvent, 40);
        stats.Add(WaitExit.PromptEvent, 50);
        stats.Add(WaitExit.Fallback, 2010);

        Assert.Equal(4, stats.Count);
        Assert.Equal(2180, stats.TotalMs);
        Assert.Equal(2, stats.CountOf(WaitExit.PromptEvent));
        Assert.Equal(90, stats.MillisecondsOf(WaitExit.PromptEvent));
        Assert.Equal(2010, stats.FallbackMs);
        Assert.Equal("prompt-event 2 avg 45 ms, ended 1 avg 80 ms, fallback-2s 1 avg 2010 ms", stats.Describe());
        Assert.Equal("; waits 4 in 2180 ms: prompt-event 2 avg 45 ms, ended 1 avg 80 ms, fallback-2s 1 avg 2010 ms", stats.DescribeForStep());
    }

    [Fact]
    public void Empty_stats_add_nothing_to_the_step_line()
    {
        var stats = new WaitStats();
        Assert.Equal(string.Empty, stats.Describe());
        Assert.Equal(string.Empty, stats.DescribeForStep());
        Assert.Equal("run_commands 'Walls' waits: 0 in 0 ms of 15 ms total.", stats.DescribeForRun("Walls", 15));
    }

    [Fact]
    public void Add_merges_and_Clear_forgets()
    {
        var step = new WaitStats();
        step.Add(WaitExit.Quiet, 430);
        step.Add(WaitExit.SettleTimeout, 3000);
        var run = new WaitStats();
        run.Add(WaitExit.Quiet, 410);
        run.Add(step);
        Assert.Equal(3, run.Count);
        Assert.Equal(3840, run.TotalMs);
        Assert.Equal(2, run.CountOf(WaitExit.Quiet));
        Assert.Equal(3000, run.FallbackMs);

        step.Clear();
        Assert.Equal(0, step.Count);
        Assert.Equal(0, step.TotalMs);
        Assert.Equal(0, step.CountOf(WaitExit.Quiet));
        Assert.Equal(3, run.Count);
    }

    [Fact]
    public void Every_exit_has_a_distinct_log_name()
    {
        var names = Enum.GetValues<WaitExit>().Select(WaitStats.Name).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
        Assert.All(names, n => Assert.Matches("^[a-z0-9-]+$", n));
    }

    [Fact]
    public void The_step_line_with_waits_still_matches_the_log_script()
    {
        var stats = new WaitStats();
        stats.Add(WaitExit.PromptEvent, 62);
        stats.Add(WaitExit.Ended, 95);
        var line = "run_commands 'Doors: frames' step 2/6 LINE 0,0 10,0 \"\": Finished in 312 ms, 1 input(s) rejected" + stats.DescribeForStep() + " (waiting at 'x: y').";

        var match = StepRx.Match(line);
        Assert.True(match.Success);
        Assert.Equal("Doors: frames", match.Groups["title"].Value);
        Assert.Equal("LINE 0,0 10,0 \"\"", match.Groups["body"].Value);
        Assert.Equal("Finished", match.Groups["status"].Value);
        Assert.Equal("312", match.Groups["ms"].Value);
        // Ties are listed in WaitExit order.
        Assert.Equal(", 1 input(s) rejected; waits 2 in 157 ms: ended 1 avg 95 ms, prompt-event 1 avg 62 ms (waiting at 'x: y').", match.Groups["rest"].Value);
    }

    [Fact]
    public void The_run_line_is_parsed_by_the_log_script_and_by_nothing_else()
    {
        var stats = new WaitStats();
        stats.Add(WaitExit.PromptEvent, 60);
        stats.Add(WaitExit.PromptEvent, 80);
        stats.Add(WaitExit.Fallback, 2000);
        var line = stats.DescribeForRun("Plinth beams + copy", 5230);
        Assert.Equal("run_commands 'Plinth beams + copy' waits: 3 in 2140 ms of 5230 ms total; prompt-event 2 avg 70 ms, fallback-2s 1 avg 2000 ms.", line);

        var match = WaitsRx.Match(line);
        Assert.True(match.Success);
        Assert.Equal("Plinth beams + copy", match.Groups["title"].Value);
        Assert.Equal("3", match.Groups["n"].Value);
        Assert.Equal("2140", match.Groups["wms"].Value);
        Assert.Equal("5230", match.Groups["ms"].Value);
        var paths = PathRx.Matches(match.Groups["paths"].Value).Select(m => (m.Groups["name"].Value, int.Parse(m.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture))).ToList();
        Assert.Equal([("prompt-event", 2), ("fallback-2s", 1)], paths);

        Assert.DoesNotMatch(StepRx, line);
        Assert.DoesNotMatch(StageStartRx, line);
        Assert.DoesNotMatch(StageEndRx, line);
    }
}
