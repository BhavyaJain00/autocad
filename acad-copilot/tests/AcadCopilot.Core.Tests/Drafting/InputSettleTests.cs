using AcadCopilot.Core.Drafting;

namespace AcadCopilot.Core.Tests.Drafting;

public sealed class InputSettleTests
{
    // The state after typing "SETVAR" in AutoCAD 2027 (from a real run's transcript): LASTPROMPT shows the echo
    // "Command: SETVAR" (the last history line), AutoCAD asks "Enter variable name or [?] <LUNITS>:" in the command line.
    private static WaitSignals SetvarTyped(bool promptEvent = false, string? commandLine = null) => new()
    {
        ElapsedMs = 90,
        QuietMs = 30,
        Reacted = true,
        Quiet = true,
        InputPending = false,
        CommandActive = true,
        NewPromptEvent = promptEvent,
        CommandLinePrompt = commandLine,
        CommandLinePromptBefore = commandLine is null ? null : "Command:",
        LastPrompt = "Command: SETVAR",
        LastPromptFresh = true,
    };

    [Fact]
    public void The_echo_in_LASTPROMPT_alone_never_settled_so_every_input_waited_for_the_fallback()
    {
        // The old rule: LASTPROMPT must end with ':' while the command is active. In AutoCAD 2027 it shows the echo.
        Assert.False(CommandLineText.IsSettled(reacted: true, quiet: true, inputPending: false, commandActive: true, "Command: SETVAR"));

        // Without other evidence the new rules wait for a quiet period, not for 2 s...
        Assert.Null(InputSettle.Decide(SetvarTyped()));
        Assert.Equal(WaitExit.Quiet, InputSettle.Decide(SetvarTyped() with { QuietMs = InputSettle.QuietMs, ElapsedMs = 450 }));

        // ...and the 2 s fallback still ends a wait whose state never settles.
        Assert.Equal(WaitExit.Fallback, InputSettle.Decide(SetvarTyped() with { InputPending = true, ElapsedMs = InputSettle.FallbackMs }));
    }

    [Fact]
    public void A_new_prompt_event_after_the_input_settles_on_the_next_quiet_poll()
    {
        Assert.Equal(WaitExit.PromptEvent, InputSettle.Decide(SetvarTyped(promptEvent: true)));

        // Not while events are still arriving, nor while the input is still queued.
        Assert.Null(InputSettle.Decide(SetvarTyped(promptEvent: true) with { Quiet = false }));
        Assert.Null(InputSettle.Decide(SetvarTyped(promptEvent: true) with { InputPending = true }));

        // IsInputPending unavailable: the prompt event is enough.
        Assert.Equal(WaitExit.PromptEvent, InputSettle.Decide(SetvarTyped(promptEvent: true) with { InputPending = null }));
    }

    [Fact]
    public void A_different_prompt_in_the_command_line_settles()
    {
        Assert.Equal(WaitExit.NewPrompt, InputSettle.Decide(SetvarTyped(commandLine: "Enter variable name or [?] <LUNITS>:")));
    }

    [Fact]
    public void The_same_prompt_text_again_is_not_proof_without_a_prompt_event()
    {
        // LINE's "Specify next point" after a point: AutoCAD may still be working with the old prompt on screen.
        var line = new WaitSignals
        {
            ElapsedMs = 120,
            QuietMs = 60,
            Reacted = true,
            Quiet = true,
            InputPending = false,
            CommandActive = true,
            CommandLinePrompt = "Specify next point or [Undo]:",
            CommandLinePromptBefore = "Specify next point or [Undo]:",
            LastPrompt = "Specify next point or [Undo]: 10,0",
            LastPromptFresh = true,
        };
        Assert.Null(InputSettle.Decide(line));
        Assert.Equal(WaitExit.PromptEvent, InputSettle.Decide(line with { NewPromptEvent = true }));
        Assert.Equal(WaitExit.Quiet, InputSettle.Decide(line with { QuietMs = 400, ElapsedMs = 460 }));
    }

    [Fact]
    public void The_arc_race_is_not_settled_by_a_short_quiet_spell()
    {
        // The first real runs: the ARC's last value was typed and AutoCAD was still drawing it (command active, echo in
        // LASTPROMPT, nothing queued). A poll or two without events must not count as "waiting at a prompt".
        var drawing = new WaitSignals
        {
            ElapsedMs = 90,
            QuietMs = 60,
            Reacted = true,
            Quiet = true,
            InputPending = false,
            CommandActive = true,
            CommandLinePrompt = "Specify end point of arc (hold Ctrl to switch direction) or [Angle/chord Length]:",
            CommandLinePromptBefore = "Specify end point of arc (hold Ctrl to switch direction) or [Angle/chord Length]:",
            LastPrompt = "Specify end point of arc (hold Ctrl to switch direction) or [Angle/chord Length]: 178.5,99",
            LastPromptFresh = true,
        };
        Assert.Null(InputSettle.Decide(drawing));
        Assert.Equal(WaitExit.Ended, InputSettle.Decide(drawing with { CommandActive = false }));
    }

    [Fact]
    public void The_command_prompt_in_the_command_line_is_left_to_CMDACTIVE()
    {
        // A command that is ending may show "Command:" while CMDACTIVE still says active: not a new prompt to answer.
        var ending = SetvarTyped(commandLine: "Command:") with { CommandLinePromptBefore = "Enter new value for LUNITS <2>:" };
        Assert.Null(InputSettle.Decide(ending));
        Assert.Equal(WaitExit.Ended, InputSettle.Decide(ending with { CommandActive = false }));
    }

    [Fact]
    public void Heavy_commands_need_a_longer_quiet_period()
    {
        var hatch = SetvarTyped() with { Heavy = true, QuietMs = 500, ElapsedMs = 600 };
        Assert.Null(InputSettle.Decide(hatch));
        Assert.Equal(WaitExit.Quiet, InputSettle.Decide(hatch with { QuietMs = InputSettle.HeavyQuietMs, ElapsedMs = 1300 }));
    }

    [Fact]
    public void The_quiet_rule_needs_a_known_empty_queue()
    {
        Assert.Null(InputSettle.Decide(SetvarTyped() with { InputPending = null, QuietMs = 1500, ElapsedMs = 1600 }));
        Assert.Equal(WaitExit.Fallback, InputSettle.Decide(SetvarTyped() with { InputPending = null, QuietMs = 1900, ElapsedMs = 2000 }));
    }

    [Fact]
    public void The_older_LASTPROMPT_rule_still_settles_on_a_fresh_prompt_line()
    {
        // In AutoCAD 2027 LASTPROMPT ends with ':' after an Enter was echoed ("Select objects:").
        var enter = SetvarTyped() with { LastPrompt = "Select objects:" };
        Assert.Equal(WaitExit.LastPrompt, InputSettle.Decide(enter));
        Assert.Null(InputSettle.Decide(enter with { LastPromptFresh = false }));
    }

    [Fact]
    public void Without_any_reaction_the_queue_decides()
    {
        var none = new WaitSignals { ElapsedMs = 390, InputPending = false, CommandActive = true };
        Assert.Null(InputSettle.Decide(none));
        Assert.Equal(WaitExit.NoEvidence, InputSettle.Decide(none with { ElapsedMs = 400 }));
        Assert.Null(InputSettle.Decide(none with { ElapsedMs = 5000, InputPending = true }));
        Assert.Null(InputSettle.Decide(none with { ElapsedMs = 1100, InputPending = null }));
        Assert.Equal(WaitExit.NoEvidenceBlind, InputSettle.Decide(none with { ElapsedMs = 1200, InputPending = null }));
    }

    [Fact]
    public void Settle_after_the_last_input()
    {
        var waiting = new SettleSignals { CommandActive = true, QuietPolls = 1, InputPending = false, PromptSeen = true };
        Assert.Equal(WaitExit.SettleWaiting, InputSettle.DecideSettle(waiting));
        Assert.Null(InputSettle.DecideSettle(waiting with { InputPending = true }));
        Assert.Null(InputSettle.DecideSettle(waiting with { QuietPolls = 0 }));
        Assert.Equal(WaitExit.Ended, InputSettle.DecideSettle(waiting with { CommandActive = false, InputPending = true }));

        // The older LASTPROMPT signal needs two quiet polls.
        var lastPrompt = waiting with { PromptSeen = false, LastPromptIsPrompt = true };
        Assert.Null(InputSettle.DecideSettle(lastPrompt));
        Assert.Equal(WaitExit.SettleWaiting, InputSettle.DecideSettle(lastPrompt with { QuietPolls = 2 }));

        // No prompt evidence: a quiet second with nothing queued, else the 3 s limit.
        var unknown = waiting with { PromptSeen = false, QuietMs = 999, ElapsedMs = 999 };
        Assert.Null(InputSettle.DecideSettle(unknown));
        Assert.Equal(WaitExit.SettleQuiet, InputSettle.DecideSettle(unknown with { QuietMs = InputSettle.SettleQuietMs }));
        Assert.Null(InputSettle.DecideSettle(unknown with { QuietMs = 1500, Heavy = true }));
        Assert.Equal(WaitExit.SettleQuiet, InputSettle.DecideSettle(unknown with { QuietMs = InputSettle.HeavySettleQuietMs, Heavy = true }));
        Assert.Null(InputSettle.DecideSettle(unknown with { InputPending = null, QuietMs = 2500, ElapsedMs = 2500 }));
        Assert.Equal(WaitExit.SettleTimeout, InputSettle.DecideSettle(unknown with { InputPending = true, ElapsedMs = InputSettle.SettleTimeoutMs }));
    }

    [Theory]
    [InlineData("Specify first point:", "Command:", true)]
    [InlineData("Specify next point or [Close/Undo]:", "Specify next point or [Undo]:", true)]
    [InlineData("Specify first point:", null, true)]
    [InlineData("Specify next point or [Undo]:", "Specify next point or [Undo]:", false)]
    [InlineData("Specify next point or [Undo]:  ", " Specify next point  or [Undo]:", false)]
    [InlineData("Command:", "Specify next point or [Undo]:", false)]
    [InlineData("Specify first point: 0,0", "Specify first point:", false)]
    [InlineData("", "Specify first point:", false)]
    [InlineData(null, "Specify first point:", false)]
    public void IsNewPrompt(string? now, string? before, bool expected)
    {
        Assert.Equal(expected, InputSettle.IsNewPrompt(now, before));
    }

    [Theory]
    [InlineData("Specify first point:", "Specify first point:", "Command: LINE", "Specify first point:")]
    [InlineData(null, "Enter text:", "Specify rotation angle of text <0>: 0", "Enter text:")]
    [InlineData("", "  Enter text:  ", "Specify rotation angle of text <0>: 0", "Enter text:")]
    [InlineData(null, "Enter text", "Specify rotation angle of text <0>: 0", "Specify rotation angle of text <0>: 0")]
    [InlineData(null, null, " 1 found ", "1 found")]
    [InlineData("Specify height <0'-0 3/16\">: 6", null, "Select objects:", "Select objects:")]
    public void CurrentPrompt_prefers_the_command_line_then_the_prompt_event_then_LASTPROMPT(string? commandLine, string? started, string? lastPrompt, string expected)
    {
        Assert.Equal(expected, CommandLineText.CurrentPrompt(commandLine, started, lastPrompt));
    }

    [Fact]
    public void The_real_text_prompt_now_takes_spaces()
    {
        // TEXT's "ENTRANCE FOYER" was refused because the prompt seen was LASTPROMPT's echo of the rotation answer.
        Assert.False(CommandLineText.IsTextPrompt(CommandLineText.CurrentPrompt(null, null, "Specify rotation angle of text <0.00>: 0")));
        Assert.True(CommandLineText.IsTextPrompt(CommandLineText.CurrentPrompt("Enter text:", null, "Specify rotation angle of text <0.00>: 0")));
        Assert.True(CommandLineText.IsTextPrompt(CommandLineText.CurrentPrompt(null, "MText:", "Specify opposite corner or [Height/Justify]: 242,253")));
    }
}
