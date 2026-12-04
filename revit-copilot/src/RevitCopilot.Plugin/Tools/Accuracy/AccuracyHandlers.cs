using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core;
using RevitCopilot.Core.Accuracy;
using RevitCopilot.Core.Recovery;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Accuracy;

/// <summary>
/// validate_plan (Core's pure checks with the user's rules; the accepted plan is saved per model) and check_model (one
/// level of the model against that plan: <see cref="ModelSnapshotReader"/> reads, <see cref="ModelChecker"/> judges).
/// </summary>
internal static class AccuracyHandlers
{
    /// <summary>The key of a model's plan file: its path, or (never saved) the Revit process and the model's title.</summary>
    public static string PlanKey(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return CheckpointStore.DrawingKey(string.IsNullOrEmpty(document.PathName)
            ? $"unsaved-{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}-{document.Title}"
            : document.PathName);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // validate_plan
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>validate_plan.</summary>
    public static async Task<ToolResult> ValidatePlanAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(arguments);
        var (validation, coreResult, rules) = AccuracyTools.ValidatePlan(arguments, AccuracyTools.RuleLines(AppPaths.Knowledge));
        if (!coreResult.Success)
        {
            return coreResult;
        }

        var result = coreResult with
        {
            Message = validation.IsReady
                ? string.Create(CultureInfo.InvariantCulture, $"Plan OK: 0 errors, {validation.Warnings} warning{Plural(validation.Warnings)}. Fix or mention the warnings, show the user data.summary (room table, areas) and ask \"Shall I build this?\". Build exactly these numbers (plot corner 0,0 = project 0,0 on every level) and run check_model after each stage.")
                : string.Create(CultureInfo.InvariantCulture, $"NOT READY: {validation.Errors} error{Plural(validation.Errors)} ({validation.Warnings} warning{Plural(validation.Warnings)}). Do not build yet: fix every error in the plan (sizes, walls, doors) and call validate_plan again."),
        };
        if (!validation.IsReady || !new ToolArguments(arguments).GetBool("save", fallback: true) || arguments["plan"] is not JsonObject plan)
        {
            return result;
        }

        string key, title;
        try
        {
            (key, title) = await context.ReadAsync(document => (PlanKey(document), DrawingDirectory.Title(document)), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RevitBusyException || (ex is ToolException && ex is not DrawingNotActiveException))
        {
            // The validation itself is pure: keep its result, only the saving for check_model is lost.
            return result with { Message = result.Message + " (Not saved for check_model: " + ex.Message + " Call validate_plan again once the model is open and Revit is idle.)" };
        }

        string file;
        try
        {
            file = PlanStore.CreateDefault().Save(key, title, plan, Environment.ProcessId, rules.Vastu, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.Warn("The plan could not be saved.", ex);
            return result with { Message = result.Message + " (The plan could not be saved for check_model: " + ex.Message + ")" };
        }

        context.Log($"Plan '{validation.Plan?.Name}' saved for {title}: {file}");
        var data = result.Data is JsonObject d ? (JsonObject)d.DeepClone() : [];
        data["savedFor"] = title;
        return result with { Message = result.Message + $" Saved for check_model on {title}.", Data = data };
    }

    // ---------------------------------------------------------------------------------------------------------------
    // check_model
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>check_model.</summary>
    public static async Task<ToolResult> CheckModelAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var args = new ToolArguments(arguments);
        var stage = args.GetStringOrNull("stage") ?? "all";
        if (!AccuracyDefinitions.Stages.Contains(stage))
        {
            throw new ToolException($"stage '{stage}' is unknown; use one of {string.Join(", ", AccuracyDefinitions.Stages)}.");
        }

        var max = (int)Math.Clamp(args.GetLong("max_findings", AccuracyDefinitions.DefaultMaxFindings), 5, 200);
        Pt? origin = null;
        if (args.GetStringOrNull("origin") is { } originText && !string.IsNullOrWhiteSpace(originText))
        {
            origin = PlanParser.Point(originText)
                ?? throw new ToolException($"origin '{originText}' is not a point; write \"x,y\" in feet-inches, e.g. \"60',0\".");
        }

        var model = await context.ReadAsync(ModelInfo.Of, cancellationToken).ConfigureAwait(false);
        var (key, title) = (model.Key, model.Title);
        var store = PlanStore.CreateDefault();
        var stored = store.Load(key);
        var note = string.Empty;
        string? planFrom = null;
        if (stored is null)
        {
            stored = FallbackPlan(store, model)
                ?? throw new ToolException($"No validated plan is saved for {title}. Call validate_plan with the plan first (it must have no errors); check_model compares the model with it.");
            planFrom = stored.Drawing;
            note = $" (Using the plan validated earlier in this Revit session for the unsaved model {stored.Drawing}.)";
        }

        var parsed = PlanParser.Parse(stored.Plan);
        var plan = parsed.Plan
            ?? throw new ToolException("The saved plan can no longer be read (" + string.Join(" ", parsed.Errors.Take(3)) + "); call validate_plan again.");
        if (plan.Floors.Count == 0)
        {
            throw new ToolException("The saved plan has no floors; call validate_plan again with the floors.");
        }

        var floorText = args.GetStringOrNull("floor");
        var level = args.Node("level");
        var snapshot = await context.ReadAsync(document => ModelSnapshotReader.Read(document, plan, floorText, level, origin), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var report = ModelChecker.Check(plan, snapshot.Floor, snapshot.Origin, snapshot, stage);
        var shown = report.Findings.Take(max).ToList();
        var data = new JsonObject
        {
            ["floor"] = snapshot.Floor.Name,
            ["level"] = snapshot.LevelName,
            ["levelId"] = snapshot.LevelId,
            ["pairing"] = snapshot.Pairing,
            ["origin"] = snapshot.Origin.Input(),
            ["stage"] = stage,
            ["plan"] = stored.Plan["name"]?.ToString() ?? "House plan",
            ["planSaved"] = stored.SavedUtc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
            ["errors"] = report.Errors,
            ["warnings"] = report.Warnings,
            ["findings"] = new JsonArray([.. shown.Select(f => (JsonNode)f.Text())]),
        };
        if (planFrom is not null)
        {
            data["planFrom"] = planFrom;
        }

        if (report.Findings.Count > shown.Count)
        {
            data["moreFindings"] = string.Create(CultureInfo.InvariantCulture, $"{report.Findings.Count - shown.Count} more not shown: fix these first and run check_model again (or raise max_findings).");
        }

        if (report.Rooms.Count > 0)
        {
            data["rooms"] = report.Rooms;
        }

        if (report.OpeningsByWall.Count > 0)
        {
            data["openingsByWall"] = report.OpeningsByWall;
        }

        if (snapshot.FloorHeight is { } height)
        {
            data["floorToFloor"] = $"{Inch.Text(height)} ({snapshot.LevelName} to {snapshot.NextLevelName})";
        }

        data["read"] = report.Read;
        var where = $"{snapshot.Floor.Name} on level {snapshot.LevelName}";
        var scope = stage == "all" ? string.Empty : $" (stage {stage})";
        var message = report.Errors > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{where}{scope}: {report.Errors} error{Plural(report.Errors)}, {report.Warnings} warning{Plural(report.Warnings)}. Fix the errors (each finding says where and how), then run check_model again.")
            : report.Warnings > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{where}{scope} matches the plan: 0 errors, {report.Warnings} warning{Plural(report.Warnings)} (fix or mention them).")
                : $"{where}{scope} matches the plan: 0 errors, 0 warnings.";
        context.Log($"check_model {snapshot.Floor.Name} / {snapshot.LevelName} ({stage}) on {title}: {report.Errors} errors, {report.Warnings} warnings.");
        return ToolResult.Ok(message + note, data);
    }

    private static string Plural(int count) => count == 1 ? string.Empty : "s";

    /// <summary>
    /// The plan of an unsaved model that was then saved under a name (its plan key changed from the unsaved key to the
    /// path), or null. Taken only when it is safe: the plan was saved for an unsaved model by this Revit process since it
    /// started, that unsaved model is no longer open, and the plan is for this model (same title) or this is the only
    /// open project. Otherwise another model's or an old session's plan would be checked against this model.
    /// </summary>
    private static StoredPlan? FallbackPlan(PlanStore store, ModelInfo model)
    {
        var pid = Environment.ProcessId;
        if (store.LatestOfProcess(pid) is not { } latest)
        {
            return null;
        }

        var unsavedKey = CheckpointStore.DrawingKey($"unsaved-{pid.ToString(CultureInfo.InvariantCulture)}-{latest.Drawing}");
        if (!string.Equals(Path.GetFileNameWithoutExtension(latest.File), unsavedKey, StringComparison.OrdinalIgnoreCase)
            || model.UnsavedTitles.Contains(latest.Drawing))
        {
            return null;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            if (latest.SavedUtc < new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }

        var sameName = string.Equals(latest.Drawing, model.Title, StringComparison.OrdinalIgnoreCase)
            || string.Equals(latest.Drawing, Path.GetFileNameWithoutExtension(model.Title), StringComparison.OrdinalIgnoreCase);
        return sameName || model.OpenProjects == 1 ? latest : null;
    }

    /// <summary>What check_model needs to know about the model and the other open models (read in the API context).</summary>
    private sealed record ModelInfo(string Key, string Title, HashSet<string> UnsavedTitles, int OpenProjects)
    {
        public static ModelInfo Of(Document document)
        {
            var unsaved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projects = 0;
            foreach (Document open in document.Application.Documents)
            {
                if (open.IsLinked || open.IsFamilyDocument)
                {
                    continue;
                }

                projects++;
                if (string.IsNullOrEmpty(open.PathName))
                {
                    unsaved.Add(open.Title);
                }
            }

            return new ModelInfo(PlanKey(document), DrawingDirectory.Title(document), unsaved, projects);
        }
    }
}
