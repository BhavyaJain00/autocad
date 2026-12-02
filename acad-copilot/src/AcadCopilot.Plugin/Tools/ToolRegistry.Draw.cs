using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using AcadCopilot.Core.Drafting;
using AcadCopilot.Core.Recovery;
using AcadCopilot.Core.Tools;
using AcadCopilot.Plugin.Acad;
using AcadCopilot.Plugin.Drafting;
using AcadCopilot.Plugin.Recovery;
using Autodesk.AutoCAD.Geometry;

namespace AcadCopilot.Plugin.Tools;

/// <summary>
/// draw_entities: new objects created directly through the AutoCAD API (definition and every check in
/// AcadCopilot.Core: <see cref="DrawEntitiesTool"/>, <see cref="DrawEntitiesRequest"/>; the AutoCAD work in
/// <see cref="EntityWriter"/>). Registered right after run_commands in <c>AddDraftingTools</c>.
/// </summary>
public sealed partial class ToolRegistry
{
    // Parse and check everything in Core (feet-inches converted with the drawing's units) -> busy check -> checkpoint
    // (autoCheckpoint) -> one locked transaction on the main thread (EntityWriter) -> result with a handle per item.
    private static async Task<ToolResult> DrawEntitiesToolAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var total = Stopwatch.StartNew();
        var units = await context.ReadAsync((document, _) => ToolContext.GetUnits(document.Database), cancellationToken).ConfigureAwait(false);
        if (!DrawEntitiesRequest.TryParse(arguments, units, out var request, out var errors))
        {
            return ToolResult.Fail(
                string.Create(CultureInfo.InvariantCulture, $"Nothing was drawn: {errors.Count} problem(s) in the draw_entities arguments. Fix them all and call again."),
                errors);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var outcome = await context.InvokeAsync(
            async () =>
            {
                var document = AcadDispatcher.RequireActiveDocument();
                if (DraftingEngine.BusyReason(document, context.Dispatcher) is { } busy)
                {
                    return new DrawCallOutcome(null, null, "AutoCAD is busy: " + busy + " Nothing was drawn.");
                }

                string? checkpoint = null;
                string? checkpointProblem = null;
                if (request!.WantsCheckpoint)
                {
                    EntityWriter.Check(document, request); // no checkpoint for a call that would draw nothing
                    var (created, problem) = await CheckpointService.CreateAsync(
                        context.Dispatcher,
                        document,
                        CheckpointNames.ForRun(request.Title),
                        CheckpointOrigin.Auto,
                        request.Title).ConfigureAwait(true);
                    checkpoint = created?.Name;
                    checkpointProblem = problem;
                    document = AcadDispatcher.RequireActiveDocument();
                    if (DraftingEngine.BusyReason(document, context.Dispatcher) is { } busyAfter)
                    {
                        return new DrawCallOutcome(null, checkpoint, "AutoCAD is busy: " + busyAfter + " Nothing was drawn.");
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                var drawn = EntityWriter.Draw(document, request, context.Dispatcher);
                if (checkpointProblem is not null)
                {
                    drawn = drawn with { Warnings = [.. drawn.Warnings, "Checkpoint before this call: " + checkpointProblem + "."] };
                }

                return new DrawCallOutcome(drawn, checkpoint, null);
            },
            cancellationToken).ConfigureAwait(false);

        if (outcome.Drawn is not { } result)
        {
            return ToolResult.Fail(outcome.Problem ?? "Nothing was drawn.");
        }

        var data = new JsonObject
        {
            ["title"] = request!.Title,
            ["created"] = result.ItemIds.Count,
            ["byType"] = Counts(result.CountsByType),
            ["handles"] = new JsonArray([.. result.ItemIds.Select(id => (JsonNode)ToolContext.HandleOf(id))]),
            ["layers"] = new JsonArray([.. result.LayersUsed.Select(l => (JsonNode)l)]),
            ["layersCreated"] = new JsonArray([.. result.LayersCreated.Select(l => (JsonNode)l)]),
            ["space"] = "model",
            ["oneUndoStep"] = result.OneUndoStep,
            ["units"] = units.Describe(),
            ["elapsedMs"] = total.ElapsedMilliseconds,
        };
        if (result.Extents is { } box)
        {
            data["extents"] = new JsonObject
            {
                ["min"] = ToolContext.Point(new Point3d(box.MinX, box.MinY, 0), units),
                ["max"] = ToolContext.Point(new Point3d(box.MaxX, box.MaxY, 0), units),
            };
        }

        if (request.Origin != default)
        {
            data["origin"] = ToolContext.Point(new Point3d(request.Origin.X, request.Origin.Y, 0), units);
        }

        if (outcome.Checkpoint is { } name)
        {
            data["checkpoint"] = name;
        }

        var warnings = request.Warnings.Concat(result.Warnings).ToList();
        var types = string.Join(", ", result.CountsByType.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Key} {c.Value}")));
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Created {result.ItemIds.Count} object{(result.ItemIds.Count == 1 ? string.Empty : "s")} in {total.ElapsedMilliseconds} ms: {types}") +
            (result.LayersUsed.Count > 0 ? " on " + (result.LayersUsed.Count == 1 ? "layer " : "layers ") + string.Join(", ", result.LayersUsed) : string.Empty) +
            (result.LayersCreated.Count > 0 ? " (new: " + string.Join(", ", result.LayersCreated) + ")" : string.Empty) +
            (result.OneUndoStep ? ". One undo step." : ".") +
            (warnings.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $" {warnings.Count} note(s) in warnings.") : string.Empty);
        return ToolResult.Ok(message, data) with
        {
            CreatedIds = [.. result.ItemIds.Select(ToolContext.HandleValueOf)],
            Warnings = warnings,
        };
    }

    private sealed record DrawCallOutcome(DrawnEntities? Drawn, string? Checkpoint, string? Problem);

    private static JsonObject Counts(IReadOnlyDictionary<string, int> counts)
    {
        var node = new JsonObject();
        foreach (var (type, count) in counts)
        {
            node[type] = count;
        }

        return node;
    }
}
