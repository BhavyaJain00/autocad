namespace AcadCopilot.Core.Drafting;

/// <summary>
/// How one wait of the drafting engine ended: after an input was typed (<see cref="InputSettle.Decide"/>), or after a
/// step's last input while the command was still active (<see cref="InputSettle.DecideSettle"/>). Logged per step and
/// per run_commands call (<see cref="WaitStats"/>) so slow typing can be traced to the rule that ended each wait.
/// </summary>
public enum WaitExit
{
    /// <summary>The command ended: AutoCAD is back at the Command prompt.</summary>
    Ended,

    /// <summary>AutoCAD started a new prompt after the input (an Editor.PromptingForXxx event) and stayed quiet.</summary>
    PromptEvent,

    /// <summary>The command line shows another prompt than before the input (Internal.Utils.GetCommandPromptString).</summary>
    NewPrompt,

    /// <summary>LASTPROMPT ends with ':' and is new (the echo of an Enter, "Select objects:").</summary>
    LastPrompt,

    /// <summary>No prompt evidence, but the input was taken (AutoCAD reacted, nothing queued) and nothing changed for a while.</summary>
    Quiet,

    /// <summary>AutoCAD reacted but never looked settled: the input counted as taken after <see cref="InputSettle.FallbackMs"/>.</summary>
    Fallback,

    /// <summary>No reaction at all, nothing queued for <see cref="InputSettle.NoEvidenceMs"/>.</summary>
    NoEvidence,

    /// <summary>No reaction at all and the queue state unknown (IsInputPending unavailable): <see cref="InputSettle.BlindMs"/>.</summary>
    NoEvidenceBlind,

    /// <summary>After the last input: the command waits at a new prompt.</summary>
    SettleWaiting,

    /// <summary>After the last input: no prompt evidence, nothing queued and nothing changed for a while.</summary>
    SettleQuiet,

    /// <summary>After the last input: still undecided after <see cref="InputSettle.SettleTimeoutMs"/>.</summary>
    SettleTimeout,

    /// <summary>AutoCAD did not take the input within the input timeout.</summary>
    Timeout,

    /// <summary>A dialog box opened.</summary>
    Dialog,

    /// <summary>The in-place text editor opened.</summary>
    TextEditor,

    /// <summary>The call was stopped (Stop in the panel).</summary>
    Cancelled,

    /// <summary>The user pressed Esc in AutoCAD.</summary>
    UserCancelled,

    /// <summary>AutoCAD cancelled the command without an Esc.</summary>
    CancelledByAutoCad,

    /// <summary>The command guard vetoed a command.</summary>
    Vetoed,

    /// <summary>Another drawing became active.</summary>
    DrawingChanged,
}

/// <summary>What the drafting engine observed at one poll (every 30 ms) while waiting for AutoCAD to take an input.</summary>
public readonly record struct WaitSignals
{
    /// <summary>Milliseconds since the input was typed.</summary>
    public long ElapsedMs { get; init; }

    /// <summary>Milliseconds since anything observed last changed (events, LASTPROMPT, command line, CMDACTIVE, history, queue).</summary>
    public long QuietMs { get; init; }

    /// <summary>AutoCAD reacted to the input: an event, or LASTPROMPT, the command line, CMDACTIVE or the history changed.</summary>
    public bool Reacted { get; init; }

    /// <summary>No new event since the previous poll (always false on the first poll after the reaction).</summary>
    public bool Quiet { get; init; }

    /// <summary>Typed input still queued (Internal.Utils.IsInputPending); null when unknown.</summary>
    public bool? InputPending { get; init; }

    /// <summary>An ordinary or transparent command (or a dialog) is active (CMDACTIVE &amp; 11).</summary>
    public bool CommandActive { get; init; }

    /// <summary>A prompt event (Editor.PromptingForXxx) started after the input was typed.</summary>
    public bool NewPromptEvent { get; init; }

    /// <summary>The prompt the command line shows now (Internal.Utils.GetCommandPromptString), null when unavailable.</summary>
    public string? CommandLinePrompt { get; init; }

    /// <summary>The prompt the command line showed when the input was typed.</summary>
    public string? CommandLinePromptBefore { get; init; }

    /// <summary>LASTPROMPT now. In AutoCAD 2027 this is the last history line (usually the echo of an answer), not the active prompt.</summary>
    public string? LastPrompt { get; init; }

    /// <summary>LASTPROMPT or the history changed since the input was typed, or a prompt event arrived.</summary>
    public bool LastPromptFresh { get; init; }

    /// <summary>A heavy command (HATCH, ZOOM, COPY of many objects...): quiet periods must be longer.</summary>
    public bool Heavy { get; init; }
}

/// <summary>What the drafting engine observed at one poll after a step's last input, with the command still active.</summary>
public readonly record struct SettleSignals
{
    /// <summary>Milliseconds since the settle wait began.</summary>
    public long ElapsedMs { get; init; }

    /// <summary>Milliseconds since anything observed last changed.</summary>
    public long QuietMs { get; init; }

    /// <summary>Consecutive polls without new events (the first poll counts as one when nothing happened).</summary>
    public int QuietPolls { get; init; }

    /// <summary>Typed input still queued; null when unknown.</summary>
    public bool? InputPending { get; init; }

    /// <summary>An ordinary or transparent command (or a dialog) is active.</summary>
    public bool CommandActive { get; init; }

    /// <summary>
    /// The command reached a new prompt after the last typed input: a prompt event after it, or the command line shows
    /// another prompt than when it was typed.
    /// </summary>
    public bool PromptSeen { get; init; }

    /// <summary>LASTPROMPT ends with ':' (the older signal; in AutoCAD 2027 only after an Enter echo).</summary>
    public bool LastPromptIsPrompt { get; init; }

    /// <summary>A heavy command: quiet periods must be longer.</summary>
    public bool Heavy { get; init; }
}

/// <summary>
/// The rules that decide when AutoCAD has taken a typed input (pure, unit-tested; the drafting engine polls every 30 ms
/// and feeds what it sees). Background, from the per-step reports of real runs in AutoCAD 2027: LASTPROMPT holds the
/// last line of the command-line HISTORY, i.e. the echo of the previous answer ("Command: SETVAR", "Specify first
/// point: 0,0", "1 found"), never the prompt AutoCAD is waiting at. The older rule "settled = LASTPROMPT ends with ':'"
/// therefore never held while a command waited for more input, and every such input waited for the 2 s fallback
/// (steps took 2000 ms per input plus ~120 ms). The rules now accept, in this order, with nothing queued and one poll
/// without new events:
/// <list type="number">
/// <item>the command ended (CMDACTIVE back to 0): <see cref="WaitExit.Ended"/>;</item>
/// <item>a new prompt event (Editor.PromptingForXxx) after the input: AutoCAD began a new getXxx and waits in it
/// (our polls run on AutoCAD's main thread, so they only run while AutoCAD pumps messages): <see cref="WaitExit.PromptEvent"/>;</item>
/// <item>the command line shows another prompt than when the input was typed (not "Command:", which CMDACTIVE must
/// confirm): <see cref="WaitExit.NewPrompt"/>;</item>
/// <item>LASTPROMPT ends with ':' and is new (kept from the older rule): <see cref="WaitExit.LastPrompt"/>;</item>
/// <item>without prompt evidence: AutoCAD reacted, the queue is known empty and nothing changed for
/// <see cref="QuietMs"/> (<see cref="HeavyQuietMs"/> for heavy commands): <see cref="WaitExit.Quiet"/>. The ARC race of
/// the first real runs (an ARC still drawing for a moment after its last value) ends far sooner than that.</item>
/// </list>
/// The 2 s fallback and the no-reaction rules stay as they were.
/// </summary>
public static class InputSettle
{
    /// <summary>With a reaction but no settled state, the input counts as taken after this many ms.</summary>
    public const int FallbackMs = 2000;

    /// <summary>Quiet period that counts as "taken" without prompt evidence.</summary>
    public const int QuietMs = 400;

    /// <summary>Quiet period without prompt evidence for heavy commands (they may pump messages while regenerating).</summary>
    public const int HeavyQuietMs = 1200;

    /// <summary>Without any reaction: taken once nothing is queued for this many ms.</summary>
    public const int NoEvidenceMs = 400;

    /// <summary>Without any reaction and IsInputPending unavailable: taken after this many ms.</summary>
    public const int BlindMs = 1200;

    /// <summary>After the last input: quiet period that counts as settled without prompt evidence.</summary>
    public const int SettleQuietMs = 1000;

    /// <summary>After the last input of a heavy command: quiet period without prompt evidence.</summary>
    public const int HeavySettleQuietMs = 2000;

    /// <summary>After the last input: give up waiting after this many ms (the command is judged as it is).</summary>
    public const int SettleTimeoutMs = 3000;

    /// <summary>
    /// How the wait after a typed input ends at this poll, or null to keep waiting. Only the "taken" exits are decided
    /// here; dialogs, cancels and timeouts are the engine's.
    /// </summary>
    public static WaitExit? Decide(WaitSignals signals)
    {
        if (!signals.Reacted)
        {
            if (signals.InputPending == false && signals.ElapsedMs >= NoEvidenceMs)
            {
                return WaitExit.NoEvidence;
            }

            if (signals.InputPending is null && signals.ElapsedMs >= BlindMs)
            {
                return WaitExit.NoEvidenceBlind;
            }

            return null;
        }

        if (signals.Quiet && signals.InputPending != true)
        {
            if (!signals.CommandActive)
            {
                return WaitExit.Ended;
            }

            if (signals.NewPromptEvent)
            {
                return WaitExit.PromptEvent;
            }

            if (IsNewPrompt(signals.CommandLinePrompt, signals.CommandLinePromptBefore))
            {
                return WaitExit.NewPrompt;
            }

            if (CommandLineText.IsSettled(true, true, signals.InputPending, true, signals.LastPromptFresh ? signals.LastPrompt : null))
            {
                return WaitExit.LastPrompt;
            }

            if (signals.InputPending == false && signals.QuietMs >= (signals.Heavy ? HeavyQuietMs : QuietMs))
            {
                return WaitExit.Quiet;
            }
        }

        return signals.ElapsedMs >= FallbackMs ? WaitExit.Fallback : null;
    }

    /// <summary>
    /// How the wait after a step's last input (command still active) ends at this poll, or null to keep waiting. It
    /// keeps the engine from judging "left waiting" (and pressing Enter or Esc) while AutoCAD still works on the last
    /// value; every exit lets the engine go on.
    /// </summary>
    public static WaitExit? DecideSettle(SettleSignals signals)
    {
        if (!signals.CommandActive)
        {
            return WaitExit.Ended;
        }

        if (signals.InputPending != true && signals.QuietPolls >= 1 && signals.PromptSeen)
        {
            return WaitExit.SettleWaiting;
        }

        if (signals.InputPending != true && signals.QuietPolls >= 2 && signals.LastPromptIsPrompt)
        {
            return WaitExit.SettleWaiting;
        }

        if (signals.InputPending == false && signals.QuietPolls >= 1 && signals.QuietMs >= (signals.Heavy ? HeavySettleQuietMs : SettleQuietMs))
        {
            return WaitExit.SettleQuiet;
        }

        return signals.ElapsedMs >= SettleTimeoutMs ? WaitExit.SettleTimeout : null;
    }

    /// <summary>
    /// True when the command line shows a NEW prompt: <paramref name="now"/> is a prompt (ends with ':'), is not the
    /// idle "Command:" prompt (a command that is ending; CMDACTIVE decides that), and differs from
    /// <paramref name="before"/>, the prompt shown when the input was typed. The same prompt text again (LINE's
    /// "Specify next point") is not proof: AutoCAD may still be working with the old prompt on screen.
    /// </summary>
    public static bool IsNewPrompt(string? now, string? before)
    {
        var text = CommandLineText.Clean(now);
        return CommandLineText.IsPrompt(text)
            && !CommandLineText.IsCommandPrompt(text)
            && !string.Equals(text, CommandLineText.Clean(before), StringComparison.Ordinal);
    }
}
