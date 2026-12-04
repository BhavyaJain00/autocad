using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Recovery;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Recovery;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools.Edit;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Recovery tools: create_checkpoint, list_checkpoints, restore_checkpoint (marks in the copilot's undo history, see
/// <see cref="CheckpointService"/>) and get_resume_info (the crash-recovery job journal, see <see cref="RecoveryJournal"/>).
/// Compile-verified only (the handlers need Revit).
/// </summary>
public sealed partial class ToolRegistry
{
    /// <summary>The recovery tools' definitions (pure; also used by tests).</summary>
    public static IReadOnlyList<ToolDefinition> RecoveryDefinitions() =>
    [
        new()
        {
            Name = RecoveryTools.CreateCheckpoint,
            Title = "Create checkpoint",
            Risk = ToolRisk.Write,
            Description =
                "Set a named checkpoint in the chat's model that restore_checkpoint can go back to, before a big or risky change (\"before first floor\"). " +
                "Revit cannot save a copy of an open model, so a checkpoint is a mark in Revit's Undo list: restore_checkpoint undoes the copilot's own calls " +
                "made after it, only while the model stays open in this Revit session and only if the user changed nothing since. When the model is saved " +
                "and has no unsaved changes, a copy of its .rvt file is also kept in the copilot's folder (the user can open it later). Nothing in the model " +
                "changes; the same name replaces the older checkpoint. Returns the name, the copilot calls so far and the model's element count.",
            InputSchema = Schema.Object(
                Schema.Req("name", Schema.String("Short name, e.g. \"walls done\" or \"before first floor\".", minLength: 1, maxLength: CheckpointNames.MaxLength))),
        },
        new()
        {
            Name = RecoveryTools.ListCheckpoints,
            Title = "List checkpoints",
            Risk = ToolRisk.Read,
            Description =
                "List the checkpoints of the chat's model, newest first: name, time, element count, copilot calls made after it, whether the user changed " +
                "the model since, whether restore_checkpoint can still go back to it, and the saved .rvt copy if any (copies from earlier Revit sessions too, " +
                "which only the user can open).",
            InputSchema = Schema.Object(),
        },
        new()
        {
            Name = RecoveryTools.RestoreCheckpoint,
            Title = "Restore checkpoint",
            Risk = ToolRisk.Destructive,
            Description =
                "Put the chat's model back to a checkpoint (the user approves first) by undoing, one by one with Revit's Undo, every copilot call made after " +
                "it; then checks the model's elements against the checkpoint. It refuses when the user changed the model after the checkpoint (that work would " +
                "be lost): then use undo (stops at the user's change) or fix things with modify_elements / delete_elements. Works only while the model stays " +
                "open in this Revit session, and on the model shown in Revit. Returns the calls undone and whether the model matches the checkpoint.",
            InputSchema = Schema.Object(
                Schema.Req("name", Schema.String("The checkpoint's name (list_checkpoints).", minLength: 1, maxLength: CheckpointNames.MaxLength))),
        },
        new()
        {
            Name = RecoveryTools.GetResumeInfo,
            Title = "Get resume info",
            Risk = ToolRisk.Read,
            Description =
                "What an unfinished modelling job on the chat's model had done and what remains, from the copilot's job journal (kept while working: the " +
                "plan's tasks from update_plan and every model-changing call with its steps). Use it when the user asks to continue or resume, or after Revit " +
                "or the AI stopped in the middle of a job. Returns the tasks done and remaining, the call that did not finish, the checkpoints, and what to do " +
                "next; or that there is nothing to resume.",
            InputSchema = Schema.Object(),
        },
    ];

    static partial void AddRecoveryTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        foreach (var definition in RecoveryDefinitions())
        {
            tools.Add(new ToolSpec(definition, definition.Name switch
            {
                RecoveryTools.CreateCheckpoint => RecoveryCreateCheckpointAsync,
                RecoveryTools.ListCheckpoints => RecoveryListCheckpointsAsync,
                RecoveryTools.RestoreCheckpoint => RecoveryRestoreCheckpointAsync,
                _ => RecoveryGetResumeInfoAsync,
            }));
        }
    }

    private static Task<ToolResult> RecoveryCreateCheckpointAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken) =>
        CheckpointService.CreateAsync(context, CopilotJson.TryGetString(arguments["name"]) ?? string.Empty, cancellationToken);

    private static Task<ToolResult> RecoveryListCheckpointsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken) =>
        CheckpointService.ListAsync(context, cancellationToken);

    private static Task<ToolResult> RecoveryRestoreCheckpointAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken) =>
        CheckpointService.RestoreAsync(context, CopilotJson.TryGetString(arguments["name"]) ?? string.Empty, cancellationToken);

    private static async Task<ToolResult> RecoveryGetResumeInfoAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        // Both flow on this thread only (not into the API context): capture them here.
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        var session = RecoveryContext.SessionId;
        var (id, title, drawing) = await context.InvokeAsync(
            app =>
            {
                var document = EditSupport.Resolve(app, drawingId);
                return (DrawingDirectory.IdOf(document), DrawingDirectory.Title(document), RecoveryJournal.DrawingOf(document));
            },
            cancellationToken).ConfigureAwait(false);

        RecoveryJournal.CleanOnce();
        var jobs = await Task.Run(() => RecoveryJournal.Store.FindUnfinished(drawing, otherSessionsOnly: false), cancellationToken).ConfigureAwait(false);
        var checkpoints = new JsonArray(CheckpointService.NamesOf(id).Take(10).Select(n => (JsonNode?)n).ToArray());
        if (jobs.Count == 0)
        {
            return ToolResult.Ok(
                $"Nothing to resume on {title}: the copilot's journal has no unfinished job for this model.",
                new JsonObject { ["found"] = false, ["model"] = title, ["checkpoints"] = checkpoints });
        }

        var job = jobs.FirstOrDefault(j => session is not null && string.Equals(j.Session, JobJournalStore.SafeKey(session), StringComparison.OrdinalIgnoreCase)) ?? jobs[0];
        var advice = RecoveryAdvice(job);
        var data = job.ToJson();
        data["found"] = true;
        data["advice"] = advice;
        data["checkpoints"] = checkpoints;
        data["otherUnfinishedJobs"] = jobs.Count - 1;
        data["thisConversation"] = session is not null && string.Equals(job.Session, JobJournalStore.SafeKey(session), StringComparison.OrdinalIgnoreCase);
        return ToolResult.Ok(job.Summarize() + " " + advice, data);
    }

    // What the AI should do next (Revit wording: every copilot call is one all-or-nothing undo step).
    private static string RecoveryAdvice(ResumeInfo job)
    {
        var text = new StringBuilder("Before continuing, look at the model (get_model_info, list_elements, capture_view): ");
        text.Append(job.Reason == ResumeReason.SameSession
            ? "the AI stopped part-way, so some tasks may be partly done. "
            : "Revit closed while the job was in progress, so changes after the user's last save may be missing. ");
        text.Append("Every copilot call is one undo step, all or nothing: a call that did not finish left nothing behind. ");
        if (job.Interrupted?.Checkpoint is { Length: > 0 } checkpoint)
        {
            text.Append(CultureInfo.InvariantCulture, $"Checkpoint '{checkpoint}' was set before it (list_checkpoints shows whether it can still be restored). ");
        }

        text.Append("Then tell the user in one line what is left, call update_plan with the full list (finished tasks as completed), and continue with the remaining tasks.");
        return text.ToString();
    }
}
