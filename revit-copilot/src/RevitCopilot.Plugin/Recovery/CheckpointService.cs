using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Recovery;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.Tools.Edit;

namespace RevitCopilot.Plugin.Recovery;

/// <summary>
/// Checkpoints of open Revit models (create_checkpoint, list_checkpoints, restore_checkpoint).
/// <para><b>Design.</b> Revit cannot save a copy of an open model without making the copy the model's file (SaveAs
/// retargets the document), and the copilot never saves or opens models. So a checkpoint is:</para>
/// <list type="number">
/// <item><b>A mark in the model's Undo list</b> (<see cref="UndoHistory"/>): the newest step at that moment. Restoring
/// undoes, one by one with Revit's own Undo (<see cref="CopilotUndo"/>), the copilot's calls made after the mark, then
/// compares the model's elements with the checkpoint's fingerprint. It refuses when the user changed the model since
/// (that work would be lost), and it only works while the model stays open in this Revit session.</item>
/// <item><b>A copy of the .rvt file</b>, only when the model is saved and has no unsaved changes (the file on disk IS that
/// moment): copied to %LOCALAPPDATA%\RevitCopilot\checkpoints\&lt;model&gt;_&lt;hash&gt;\ (<see cref="CheckpointStore"/>, at most
/// 20 per model, deleted after 7 days). The copilot never opens it; the user can (File &gt; Open).</item>
/// </list>
/// </summary>
internal static class CheckpointService
{
    /// <summary>Most checkpoints remembered per model.</summary>
    public const int MaxPerModel = 30;

    /// <summary>Models larger than this are not copied.</summary>
    public const long MaxCopyBytes = 300L * 1024 * 1024;

    // Guard's reason when the newest step is the checkpoint's: the restore is done, not stopped.
    private const string ReachedReason = "the checkpoint is reached";

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, List<Mark>> Marks = new(StringComparer.Ordinal);
    private static readonly Lazy<CheckpointStore> LazyStore = new(CheckpointStore.CreateDefault);

    /// <summary>The store of saved copies.</summary>
    public static CheckpointStore Store => LazyStore.Value;

    /// <summary>The checkpoint names of a model, newest first.</summary>
    public static IReadOnlyList<string> NamesOf(string drawingId)
    {
        lock (Gate)
        {
            return Marks.TryGetValue(drawingId, out var marks) ? [.. marks.OrderByDescending(m => m.CreatedUtc).Select(m => m.Name)] : [];
        }
    }

    /// <summary>create_checkpoint.</summary>
    public static async Task<ToolResult> CreateAsync(ToolContext context, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var clean = CheckpointNames.Normalize(name) ?? throw new ToolException("Give the checkpoint a short one-line name, e.g. \"walls done\".");
        if (!UndoHistory.IsAttached)
        {
            UndoHistory.Attach(context.Revisions);
        }

        var drawingId = RevitDispatcher.ExpectedDrawingId;
        var state = await context.InvokeAsync(
            app =>
            {
                var document = EditSupport.Resolve(app, drawingId);
                var id = DrawingDirectory.IdOf(document);
                return new ModelState(
                    id,
                    DrawingDirectory.Title(document),
                    string.IsNullOrEmpty(document.PathName) ? null : document.PathName,
                    document.IsModified,
                    document.IsWorkshared,
                    UndoHistory.Snapshot(id),
                    Fingerprint(document));
            },
            cancellationToken).ConfigureAwait(false);

        var created = DateTime.UtcNow;
        var (copy, copyNote) = await Task.Run(() => SaveCopy(state, clean, created), cancellationToken).ConfigureAwait(false);
        var copilotSteps = state.History.Undo.Where(s => s.ByCopilot).ToList();
        var mark = new Mark
        {
            Name = clean,
            CreatedUtc = created,
            ModelTitle = state.Title,
            TopSerial = state.History.Top?.Serial ?? 0,
            ClearedAt = state.History.ClearedAt,
            CopilotSteps = copilotSteps.Count,
            RecentSteps = [.. copilotSteps.TakeLast(5).Select(s => s.Title)],
            Fingerprint = state.Fingerprint,
            CopyPath = copy,
            CopyNote = copyNote,
        };
        lock (Gate)
        {
            if (!Marks.TryGetValue(state.DrawingId, out var marks))
            {
                marks = [];
                Marks[state.DrawingId] = marks;
            }

            marks.RemoveAll(m => string.Equals(m.Name, clean, StringComparison.OrdinalIgnoreCase));
            marks.Add(mark);
            if (marks.Count > MaxPerModel)
            {
                marks.RemoveRange(0, marks.Count - MaxPerModel);
            }
        }

        context.Log($"Checkpoint '{clean}' on {state.Title}: top step {mark.TopSerial}, {mark.CopilotSteps} copilot steps, {Describe(state.Fingerprint)}, copy {copy ?? "none (" + copyNote + ")"}.");
        var message = $"Checkpoint '{clean}' set on {state.Title} ({Describe(state.Fingerprint)}, after {mark.CopilotSteps} copilot call(s) in this session). " +
                      $"restore_checkpoint '{clean}' undoes the copilot's later calls (only while the user changes nothing in between). " +
                      (copy is not null ? $"A copy of the saved model was kept at {copy}." : $"No file copy: {copyNote}.");
        return ToolResult.Ok(message, Json(mark, state.History));
    }

    /// <summary>list_checkpoints.</summary>
    public static async Task<ToolResult> ListAsync(ToolContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        var (id, title, path) = await context.InvokeAsync(
            app =>
            {
                var document = EditSupport.Resolve(app, drawingId);
                return (DrawingDirectory.IdOf(document), DrawingDirectory.Title(document), string.IsNullOrEmpty(document.PathName) ? null : document.PathName);
            },
            cancellationToken).ConfigureAwait(false);
        var history = UndoHistory.Snapshot(id);
        List<Mark> marks;
        lock (Gate)
        {
            marks = Marks.TryGetValue(id, out var list) ? [.. list.OrderByDescending(m => m.CreatedUtc)] : [];
        }

        var items = new JsonArray();
        foreach (var mark in marks)
        {
            items.Add(Json(mark, history));
        }

        // Copies from earlier Revit sessions (their undo marks are gone): the user can open them.
        var older = new JsonArray();
        if (path is not null)
        {
            try
            {
                foreach (var stored in Store.List(CheckpointStore.DrawingKey(path)).OrderByDescending(c => c.CreatedUtc))
                {
                    if (marks.Any(m => string.Equals(m.CopyPath, stored.SnapshotFile, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    older.Add(new JsonObject
                    {
                        ["name"] = stored.Name,
                        ["createdUtc"] = stored.CreatedUtc.ToString("o", CultureInfo.InvariantCulture),
                        ["copy"] = stored.SnapshotFile,
                        ["restorable"] = false,
                        ["note"] = "From an earlier Revit session: only its saved copy is left (the user can open it with File > Open; the copilot never opens models).",
                    });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context.Warn("Could not read the saved checkpoint copies", ex);
            }
        }

        var data = new JsonObject { ["model"] = title, ["checkpoints"] = items, ["savedCopiesFromEarlierSessions"] = older };
        if (marks.Count == 0 && older.Count == 0)
        {
            return ToolResult.Ok($"No checkpoints for {title} yet. create_checkpoint sets one (before a big or risky change).", data);
        }

        var names = string.Join(", ", marks.Take(10).Select(m => $"'{m.Name}' ({(Evaluate(m, history).Restorable ? "restorable" : "not restorable")})"));
        var text = marks.Count > 0 ? $"{marks.Count} checkpoint(s) for {title}, newest first: {names}." : $"No checkpoints in this session for {title}.";
        if (older.Count > 0)
        {
            text += $" {older.Count} saved copy(ies) from earlier sessions (the user can open them).";
        }

        return ToolResult.Ok(text, data);
    }

    /// <summary>restore_checkpoint (already approved by the user: the tool is Destructive).</summary>
    public static async Task<ToolResult> RestoreAsync(ToolContext context, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var clean = CheckpointNames.Normalize(name) ?? throw new ToolException("Give the checkpoint's name (list_checkpoints).");
        var target = await CopilotUndo.TargetAsync(context, cancellationToken).ConfigureAwait(false);
        Mark? mark;
        lock (Gate)
        {
            mark = Marks.TryGetValue(target.DrawingId, out var marks)
                ? marks.LastOrDefault(m => string.Equals(m.Name, clean, StringComparison.OrdinalIgnoreCase))
                : null;
        }

        if (mark is null)
        {
            var path = await context.InvokeAsync(app => DrawingDirectory.Find(app, target.DrawingId)?.PathName, cancellationToken).ConfigureAwait(false);
            var copy = string.IsNullOrEmpty(path) ? null : await Task.Run(() => StoredCopy(path, clean), cancellationToken).ConfigureAwait(false);
            var known = NamesOf(target.DrawingId);
            return ToolResult.Fail(copy is not null
                ? $"Checkpoint '{clean}' is from an earlier Revit session: its undo history is gone, so it cannot be restored automatically. A copy of the model at that moment is at {copy}; the user can open it in Revit (File > Open) to compare or continue from it."
                : $"No checkpoint '{clean}' on {target.Title}. Checkpoints in this session: {EditSupport.ListForMessage(known)}. list_checkpoints shows them.");
        }

        var history = UndoHistory.Snapshot(target.DrawingId);
        var state = Evaluate(mark, history);
        var copyHint = mark.CopyPath is not null ? $" A copy of the model at the checkpoint is at {mark.CopyPath} (the user can open it with File > Open)." : string.Empty;
        if (!state.Reachable)
        {
            return ToolResult.Fail(
                $"Checkpoint '{mark.Name}' can no longer be reached with undo: the steps it was set after are not on Revit's Undo list any more (they were undone, or Revit's Undo list was cleared, e.g. by Synchronize). Nothing was changed.{copyHint}");
        }

        if (state.UserSteps.Count > 0)
        {
            return ToolResult.Fail(
                $"The user changed {target.Title} after checkpoint '{mark.Name}' ({string.Join(", ", state.UserSteps.Take(3).Select(s => s.Describe()))}{(state.UserSteps.Count > 3 ? ", ..." : string.Empty)}). " +
                "Restoring with undo would throw that work away too, so nothing was done. Instead: undo only the copilot's newer calls with undo (it stops at the user's change), " +
                $"or put things right with modify_elements / set_parameters / delete_elements. Tell the user.{copyHint}");
        }

        if (state.CopilotSteps.Count == 0)
        {
            return ToolResult.Ok($"{target.Title} is already at checkpoint '{mark.Name}': the copilot made no change after it.", Json(mark, history));
        }

        context.Log($"Restoring checkpoint '{mark.Name}': undoing {state.CopilotSteps.Count} copilot step(s).");
        var outcome = await CopilotUndo.UndoAsync(context, target, state.CopilotSteps.Count, h => Guard(mark, h), UndoHistory.MaxSteps, cancellationToken).ConfigureAwait(false);
        var reached = outcome.Steps.Count == state.CopilotSteps.Count ||
                      string.Equals(outcome.StoppedBecause, ReachedReason, StringComparison.Ordinal);
        var undone = new JsonArray(outcome.Steps.Select(s => (JsonNode?)s.Step.Title).ToArray());

        DrawingFingerprint? now = null;
        try
        {
            now = await context.InvokeAsync(app => Fingerprint(CopilotUndo.RequireActive(app, target)), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ToolException or RevitBusyException)
        {
            context.Warn("Could not compare the model with the checkpoint: " + ex.Message);
        }

        var data = new JsonObject
        {
            ["checkpoint"] = mark.Name,
            ["undone"] = undone,
            ["undoneCount"] = outcome.Steps.Count,
            ["planned"] = state.CopilotSteps.Count,
        };
        var warnings = new List<string>(outcome.Notes);
        if (now is not null)
        {
            var matches = now.EntityCount == mark.Fingerprint.EntityCount && now.HandleHash == mark.Fingerprint.HandleHash;
            data["matchesCheckpoint"] = matches;
            data["elementsNow"] = now.EntityCount;
            data["elementsAtCheckpoint"] = mark.Fingerprint.EntityCount;
            if (!matches && reached)
            {
                warnings.Add($"The model's elements differ from the checkpoint ({now.EntityCount} now, {mark.Fingerprint.EntityCount} then): check it (list_elements, capture_view) before continuing.");
            }
        }

        var deleted = outcome.Steps.SelectMany(s => s.Change.Deleted).Distinct().ToList();
        var restored = outcome.Steps.SelectMany(s => s.Change.Added).Distinct().ToList();
        if (reached)
        {
            var result = ToolResult.Ok(
                $"{target.Title} is back at checkpoint '{mark.Name}': undid {outcome.Steps.Count} copilot call(s) ({string.Join(", ", outcome.Steps.Select(s => "'" + s.Step.Title + "'"))}). " +
                "The user can bring them back with Revit's Redo (Ctrl+Y) until something new is changed.",
                data);
            return result with { DeletedIds = deleted, CreatedIds = restored, Warnings = warnings };
        }

        var partial = $"Restoring checkpoint '{mark.Name}' stopped after {outcome.Steps.Count} of {state.CopilotSteps.Count} undo step(s): {outcome.StoppedBecause ?? "it stopped at the per-call limit; call restore_checkpoint again to undo the rest."} " +
                      "The model is now between the checkpoint and where it was; check it (list_elements, capture_view) and tell the user.";
        var errors = new List<string> { partial };
        errors.AddRange(warnings);
        return ToolResult.Fail(partial, errors) with { Data = data, DeletedIds = deleted, CreatedIds = restored };
    }

    /// <summary>The model's fingerprint: its model and annotation elements (ids) and its levels. API context.</summary>
    public static DrawingFingerprint Fingerprint(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var ids = new List<long>();
        foreach (var element in new FilteredElementCollector(document).WhereElementIsNotElementType())
        {
            try
            {
                if (element.Category is { CategoryType: CategoryType.Model or CategoryType.Annotation })
                {
                    ids.Add(element.Id.Value);
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // An element without a readable category: not counted.
            }
        }

        var levels = new FilteredElementCollector(document).OfClass(typeof(Level)).GetElementCount();
        return DrawingFingerprint.Of(ids, levels);
    }

    private static string Describe(DrawingFingerprint fingerprint) =>
        string.Create(CultureInfo.InvariantCulture, $"{fingerprint.EntityCount} elements, {fingerprint.LayerCount} levels");

    // Before each undo of a restore: stop once the newest step is the checkpoint's (or older).
    private static string? Guard(Mark mark, UndoHistorySnapshot history)
    {
        var top = history.Top;
        if (top is null)
        {
            return mark.TopSerial == 0 ? ReachedReason : "Revit's Undo list no longer reaches the checkpoint";
        }

        if (top.Serial <= mark.TopSerial)
        {
            return ReachedReason;
        }

        return mark.TopSerial != 0 && history.Undo.All(s => s.Serial != mark.TopSerial)
            ? "Revit's Undo list no longer reaches the checkpoint"
            : null;
    }

    private static MarkState Evaluate(Mark mark, UndoHistorySnapshot history)
    {
        if (history.ClearedAt != mark.ClearedAt)
        {
            // Revit cleared the Undo list (Synchronize with Central, Reload Latest) after the checkpoint was set.
            return new MarkState(false, [], []);
        }

        var index = -1;
        if (mark.TopSerial != 0)
        {
            index = history.Undo.ToList().FindIndex(s => s.Serial == mark.TopSerial);
            if (index < 0)
            {
                return new MarkState(false, [], []);
            }
        }

        var above = history.Undo.Skip(index + 1).ToList();
        return new MarkState(true, [.. above.Where(s => s.ByCopilot)], [.. above.Where(s => !s.ByCopilot)]);
    }

    private static JsonObject Json(Mark mark, UndoHistorySnapshot history)
    {
        var state = Evaluate(mark, history);
        var node = new JsonObject
        {
            ["name"] = mark.Name,
            ["createdUtc"] = mark.CreatedUtc.ToString("o", CultureInfo.InvariantCulture),
            ["model"] = mark.ModelTitle,
            ["elements"] = mark.Fingerprint.EntityCount,
            ["levels"] = mark.Fingerprint.LayerCount,
            ["copilotCallsBefore"] = mark.CopilotSteps,
            ["lastCallsBefore"] = new JsonArray(mark.RecentSteps.Select(s => (JsonNode?)s).ToArray()),
            ["copilotCallsAfter"] = state.CopilotSteps.Count,
            ["userChangesAfter"] = state.UserSteps.Count,
            ["restorable"] = state.Restorable,
        };
        if (!state.Reachable)
        {
            node["note"] = "Its steps are no longer on Revit's Undo list (undone, or the list was cleared): it cannot be restored with undo.";
        }
        else if (state.UserSteps.Count > 0)
        {
            node["note"] = "The user changed the model after it: restoring would lose that work, so restore_checkpoint refuses.";
        }

        node["copy"] = mark.CopyPath;
        if (mark.CopyPath is null)
        {
            node["copyNote"] = mark.CopyNote;
        }

        return node;
    }

    // Copies the saved .rvt when the file on disk is exactly this moment (saved, no unsaved changes). Thread pool.
    private static (string? Copy, string Note) SaveCopy(ModelState state, string name, DateTime createdUtc)
    {
        if (state.Path is null)
        {
            return (null, "the model was never saved");
        }

        if (state.IsWorkshared)
        {
            return (null, "workshared models are not copied");
        }

        if (state.IsModified)
        {
            return (null, "the model has unsaved changes, so its file on disk is older than this moment");
        }

        try
        {
            var source = new FileInfo(state.Path);
            if (!source.Exists)
            {
                return (null, "the model's file was not found on disk");
            }

            if (source.Length > MaxCopyBytes)
            {
                return (null, "the model's file is too large to copy (over 300 MB)");
            }

            var key = CheckpointStore.DrawingKey(state.Path);
            var folder = AppPaths.Ensure(Store.FolderOf(key));
            var stem = createdUtc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + CheckpointNames.FileSafe(name);
            var destination = Path.Combine(folder, stem + ".rvt");
            for (var i = 2; File.Exists(destination); i++)
            {
                destination = Path.Combine(folder, stem + "-" + i.ToString(CultureInfo.InvariantCulture) + ".rvt");
            }

            File.Copy(state.Path, destination, overwrite: false);
            Store.Record(key, state.Path, new CheckpointInfo
            {
                Name = name,
                CreatedUtc = createdUtc,
                Fingerprint = state.Fingerprint,
                HasUndoMark = false,
                SnapshotFile = destination,
                Origin = CheckpointOrigin.Tool,
            });
            return (destination, string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            CopilotLog.Warn($"Checkpoint '{name}': copying {state.Path} failed", ex);
            return (null, "the model's file could not be copied (" + ex.Message + ")");
        }
    }

    // The newest saved copy of checkpoint <name> of the model saved at <path>. Thread pool.
    private static string? StoredCopy(string path, string name)
    {
        try
        {
            return Store.List(CheckpointStore.DrawingKey(path))
                .Where(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(c => c.CreatedUtc)
                .Select(c => c.SnapshotFile)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            CopilotLog.Warn("Could not look for a saved checkpoint copy", ex);
            return null;
        }
    }

    private sealed record ModelState(
        string DrawingId,
        string Title,
        string? Path,
        bool IsModified,
        bool IsWorkshared,
        UndoHistorySnapshot History,
        DrawingFingerprint Fingerprint);

    private sealed record MarkState(bool Reachable, IReadOnlyList<UndoStep> CopilotSteps, IReadOnlyList<UndoStep> UserSteps)
    {
        public bool Restorable => Reachable && UserSteps.Count == 0;
    }

    private sealed class Mark
    {
        public required string Name { get; init; }

        public required DateTime CreatedUtc { get; init; }

        public required string ModelTitle { get; init; }

        // Serial of the newest Undo step when the checkpoint was set (0 = the Undo list was empty).
        public required long TopSerial { get; init; }

        // UndoHistorySnapshot.ClearedAt when it was set: another value later = Revit cleared the Undo list since.
        public long ClearedAt { get; init; }

        public required int CopilotSteps { get; init; }

        public required IReadOnlyList<string> RecentSteps { get; init; }

        public required DrawingFingerprint Fingerprint { get; init; }

        public string? CopyPath { get; init; }

        public string? CopyNote { get; init; }
    }
}
