using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Edit;

/// <summary>
/// The body of modify_elements: move, copy, rotate, mirror, change_type, flip_hand, flip_facing, join, unjoin,
/// attach_top and detach_top, run one after the other inside ONE write (one undo step, all or nothing), with a
/// <see cref="WriteScope.Checkpoint"/> after each so the user sees every step in Watch mode. API context only.
/// </summary>
internal static class ModifyOperations
{
    /// <summary>Most operations per call.</summary>
    public const int MaxOperations = 50;

    /// <summary>Most ids per operation.</summary>
    public const int MaxIds = 500;

    /// <summary>Most copies per copy operation.</summary>
    public const int MaxCopies = 50;

    /// <summary>The operation names.</summary>
    public static readonly string[] Names =
        ["move", "copy", "rotate", "mirror", "change_type", "flip_hand", "flip_facing", "join", "unjoin", "attach_top", "detach_top"];

    /// <summary>What the operations did.</summary>
    public sealed class Outcome
    {
        /// <summary>Elements created (copies, mirrored copies).</summary>
        public List<long> Created { get; } = [];

        /// <summary>Elements changed.</summary>
        public List<long> Modified { get; } = [];

        /// <summary>Elements that no longer exist (replaced by Revit when their type changed).</summary>
        public List<long> Deleted { get; } = [];

        /// <summary>One summary per operation.</summary>
        public JsonArray Operations { get; } = [];

        /// <summary>Notes (things skipped because they were already so).</summary>
        public List<string> Notes { get; } = [];
    }

    /// <summary>Runs every operation in <paramref name="operations"/> on the scope's document.</summary>
    /// <exception cref="ToolException">An operation is invalid or Revit refused it (everything is rolled back).</exception>
    public static Outcome Run(WriteScope scope, JsonArray operations)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(operations);
        var outcome = new Outcome();
        var document = scope.Document;
        for (var i = 0; i < operations.Count; i++)
        {
            var where = string.Create(CultureInfo.InvariantCulture, $"operations[{i}]");
            if (operations[i] is not JsonObject operation)
            {
                throw new ToolException($"{where}: expected an object {{op, ids, ...}}.");
            }

            var op = CopilotJson.TryGetString(operation["op"])?.Trim().ToLowerInvariant() ?? string.Empty;
            var elements = EditSupport.Elements(document, operation["ids"], where + ".ids");
            JsonObject summary;
            try
            {
                summary = op switch
                {
                    "move" => Move(document, elements, operation, where, outcome),
                    "copy" => Copy(scope, elements, operation, where, outcome),
                    "rotate" => Rotate(document, elements, operation, where, outcome),
                    "mirror" => Mirror(document, elements, operation, where, outcome),
                    "change_type" => ChangeType(document, elements, operation, where, outcome),
                    "flip_hand" => Flip(elements, hand: true, where, outcome),
                    "flip_facing" => Flip(elements, hand: false, where, outcome),
                    "join" => Join(document, elements, join: true, where, outcome),
                    "unjoin" => Join(document, elements, join: false, where, outcome),
                    "attach_top" => Attach(document, elements, operation, attach: true, where, outcome),
                    "detach_top" => Attach(document, elements, operation, attach: false, where, outcome),
                    _ => throw new ToolException($"{where}.op: '{op}' is not an operation. Use one of: {string.Join(", ", Names)}."),
                };
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                throw new ToolException($"{where} ({op}): Revit refused it: {ex.Message} Nothing was changed.");
            }

            summary["op"] = op;
            outcome.Operations.Add(summary);
            scope.Checkpoint();
        }

        return outcome;
    }

    private static JsonObject Move(Document document, List<Element> elements, JsonObject operation, string where, Outcome outcome)
    {
        var by = Offset(operation, where);
        RequireUnpinned(elements, where, "moved");
        ElementTransformUtils.MoveElements(document, EditSupport.Ids(elements), by);
        AddModified(outcome, elements);
        return new JsonObject
        {
            ["ids"] = Ids(elements),
            ["by"] = RevitUnits.Point(by),
        };
    }

    private static JsonObject Copy(WriteScope scope, List<Element> elements, JsonObject operation, string where, Outcome outcome)
    {
        var by = Offset(operation, where);
        var count = 1;
        if (operation["count"] is { } countNode)
        {
            if (!CopilotJson.TryGetDouble(countNode, out var value) || value < 1 || value > MaxCopies || Math.Abs(value - Math.Round(value)) > 1e-9)
            {
                throw new ToolException($"{where}.count: give a whole number of copies from 1 to {MaxCopies}.");
            }

            count = (int)Math.Round(value);
        }

        RequireCopyableHosts(elements, by, where);
        var created = new JsonArray();
        var ids = EditSupport.Ids(elements);
        for (var k = 1; k <= count; k++)
        {
            var copies = ElementTransformUtils.CopyElements(scope.Document, ids, by.Multiply(k));
            var set = new JsonArray();
            foreach (var id in copies)
            {
                outcome.Created.Add(id.Value);
                set.Add(RevitIds.Text(id));
            }

            created.Add(set);
            if (k < count)
            {
                scope.Checkpoint();
            }
        }

        return new JsonObject
        {
            ["ids"] = Ids(elements),
            ["by"] = RevitUnits.Point(by),
            ["count"] = count,
            ["createdPerCopy"] = created,
        };
    }

    private static JsonObject Rotate(Document document, List<Element> elements, JsonObject operation, string where, Outcome outcome)
    {
        if (!CopilotJson.TryGetDouble(operation["angle"], out var degrees) || Math.Abs(degrees) < 1e-9)
        {
            throw new ToolException($"{where}.angle: give the rotation in degrees (counter-clockwise from +X, e.g. 90 or -45).");
        }

        RequireUnpinned(elements, where, "rotated");
        var center = operation["center"] is { } centerNode
            ? RevitUnits.ParsePoint(centerNode, where + ".center")
            : Center(elements) ?? throw new ToolException($"{where}.center: these elements have no extent to find their centre; give center \"x,y\".");
        var axis = Line.CreateBound(new XYZ(center.X, center.Y, 0), new XYZ(center.X, center.Y, 1));
        ElementTransformUtils.RotateElements(document, EditSupport.Ids(elements), axis, degrees * Math.PI / 180.0);
        AddModified(outcome, elements);
        return new JsonObject
        {
            ["ids"] = Ids(elements),
            ["angle"] = degrees,
            ["center"] = RevitUnits.Point(new XYZ(center.X, center.Y, 0)),
        };
    }

    private static JsonObject Mirror(Document document, List<Element> elements, JsonObject operation, string where, Outcome outcome)
    {
        if (operation["axis"] is not JsonObject axis || axis["from"] is not { } fromNode || axis["to"] is not { } toNode)
        {
            throw new ToolException($"{where}.axis: give the mirror line as {{\"from\": \"x,y\", \"to\": \"x,y\"}} (plan points; the mirror plane is vertical through it).");
        }

        var from = RevitUnits.ParsePoint(fromNode, where + ".axis.from");
        var to = RevitUnits.ParsePoint(toNode, where + ".axis.to");
        var direction = new XYZ(to.X - from.X, to.Y - from.Y, 0);
        if (direction.GetLength() < 1e-6)
        {
            throw new ToolException($"{where}.axis: 'from' and 'to' are the same point; give two different points on the mirror line.");
        }

        var copy = CopilotJson.TryGetBool(operation["copy"], out var flag) && flag;
        if (!copy)
        {
            RequireUnpinned(elements, where, "mirrored");
        }

        var ids = EditSupport.Ids(elements);
        if (!ElementTransformUtils.CanMirrorElements(document, ids))
        {
            throw new ToolException($"{where}: Revit cannot mirror these elements (some element types, e.g. levels in some views or pinned/hosted-only parts, cannot be mirrored). Nothing was changed.");
        }

        var normal = new XYZ(-direction.Y, direction.X, 0).Normalize();
        var plane = Plane.CreateByNormalAndOrigin(normal, new XYZ(from.X, from.Y, 0));
        var created = ElementTransformUtils.MirrorElements(document, ids, plane, copy);
        var createdIds = new JsonArray();
        foreach (var id in created)
        {
            outcome.Created.Add(id.Value);
            createdIds.Add(RevitIds.Text(id));
        }

        if (!copy)
        {
            AddModified(outcome, elements);
        }

        return new JsonObject
        {
            ["ids"] = Ids(elements),
            ["axis"] = new JsonObject { ["from"] = RevitUnits.Point(new XYZ(from.X, from.Y, 0)), ["to"] = RevitUnits.Point(new XYZ(to.X, to.Y, 0)) },
            ["copy"] = copy,
            ["created"] = createdIds,
        };
    }

    private static JsonObject ChangeType(Document document, List<Element> elements, JsonObject operation, string where, Outcome outcome)
    {
        var wanted = operation["type"] ?? throw new ToolException($"{where}.type: give the new type by name (\"Basic Wall: Generic - 9\\\"\" or just its type name) or id.");
        var changed = new JsonArray();

        // Read before changing: in rare cases (curtain panel <-> wall) Revit replaces the element and the old one is invalid.
        var requested = Ids(elements);
        foreach (var element in elements)
        {
            if (!element.CanHaveTypeAssigned())
            {
                throw new ToolException($"{where}: {EditSupport.Describe(element)} has no type that can be changed.");
            }

            var valid = element.GetValidTypes().Select(document.GetElement).OfType<ElementType>().ToList();
            var type = EditSupport.FindByNameOrId(valid, wanted)
                ?? throw new ToolException(
                    $"{where}.type: '{EditSupport.Show(wanted)}' is not a valid type for {EditSupport.Describe(element)}. Valid types: " +
                    $"{EditSupport.ListForMessage(valid.Select(EditSupport.TypeLabel))}. To get a new size, call create_types first, then change_type to it.");
            if (element.GetTypeId() == type.Id)
            {
                outcome.Notes.Add($"{EditSupport.Describe(element)} already has type '{EditSupport.TypeLabel(type)}'.");
                continue;
            }

            var id = element.Id;
            var result = element.ChangeTypeId(type.Id);
            var newId = result is not null && result != ElementId.InvalidElementId && result != id ? result : id;
            if (newId != id)
            {
                outcome.Created.Add(newId.Value);
                outcome.Deleted.Add(id.Value);
                outcome.Notes.Add($"Element {RevitIds.Text(id)} was replaced by {RevitIds.Text(newId)} when its type changed.");
            }
            else
            {
                outcome.Modified.Add(id.Value);
            }

            changed.Add(new JsonObject { ["id"] = RevitIds.Text(newId), ["type"] = EditSupport.TypeLabel(type), ["typeId"] = RevitIds.Text(type.Id) });
        }

        return new JsonObject { ["ids"] = requested, ["changed"] = changed };
    }

    private static JsonObject Flip(List<Element> elements, bool hand, string where, Outcome outcome)
    {
        var flipped = new JsonArray();
        foreach (var element in elements)
        {
            switch (element)
            {
                case FamilyInstance instance when hand && instance.CanFlipHand:
                    instance.flipHand();
                    flipped.Add(new JsonObject { ["id"] = RevitIds.Text(instance.Id), ["handFlipped"] = instance.HandFlipped });
                    break;
                case FamilyInstance instance when !hand && instance.CanFlipFacing:
                    instance.flipFacing();
                    flipped.Add(new JsonObject { ["id"] = RevitIds.Text(instance.Id), ["facingFlipped"] = instance.FacingFlipped });
                    break;
                case Wall wall when !hand:
                    wall.Flip();
                    flipped.Add(new JsonObject { ["id"] = RevitIds.Text(wall.Id), ["flipped"] = wall.Flipped });
                    break;
                default:
                    throw new ToolException(hand
                        ? $"{where}: {EditSupport.Describe(element)} cannot be flipped left/right (flip_hand works on doors, windows and components with flip controls)."
                        : $"{where}: {EditSupport.Describe(element)} cannot be flipped in/out (flip_facing works on doors, windows, components with flip controls and walls).");
            }

            outcome.Modified.Add(element.Id.Value);
        }

        return new JsonObject { ["ids"] = Ids(elements), ["flipped"] = flipped };
    }

    private static JsonObject Join(Document document, List<Element> elements, bool join, string where, Outcome outcome)
    {
        if (elements.Count < 2)
        {
            throw new ToolException($"{where}.ids: give at least two ids: the first is {(join ? "joined with" : "unjoined from")} each of the others.");
        }

        var first = elements[0];
        var done = new JsonArray();
        foreach (var other in elements.Skip(1))
        {
            var joined = JoinGeometryUtils.AreElementsJoined(document, first, other);
            if (join == joined)
            {
                outcome.Notes.Add($"{EditSupport.Describe(first)} and {EditSupport.Describe(other)} were {(join ? "already joined" : "not joined")}.");
                continue;
            }

            try
            {
                if (join)
                {
                    JoinGeometryUtils.JoinGeometry(document, first, other);
                }
                else
                {
                    JoinGeometryUtils.UnjoinGeometry(document, first, other);
                }
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new ToolException($"{where}: {EditSupport.Describe(first)} and {EditSupport.Describe(other)} cannot be {(join ? "joined" : "unjoined")} ({ex.Message}). Join works between solids that touch or overlap (walls, floors, columns, beams, roofs). Nothing was changed.");
            }

            outcome.Modified.Add(other.Id.Value);
            done.Add(RevitIds.Text(other.Id));
        }

        outcome.Modified.Add(first.Id.Value);
        return new JsonObject { ["id"] = RevitIds.Text(first.Id), [join ? "joinedWith" : "unjoinedFrom"] = done };
    }

    private static JsonObject Attach(Document document, List<Element> elements, JsonObject operation, bool attach, string where, Outcome outcome)
    {
        var target = RevitIds.Get(document, operation["target"], where + ".target");
        if (attach && !Wall.IsValidTargetAttachment(document, target.Id))
        {
            throw new ToolException($"{where}.target: {EditSupport.Describe(target)} cannot take wall attachments; give a roof, floor, ceiling or wall id.");
        }

        var done = new JsonArray();
        foreach (var element in elements)
        {
            if (element is not Wall wall)
            {
                throw new ToolException($"{where}: {EditSupport.Describe(element)} is not a wall; only walls attach their top to a roof, floor or ceiling.");
            }

            var attached = wall.GetAttachmentIds(AttachmentLocation.Top).Contains(target.Id);
            if (attach == attached)
            {
                outcome.Notes.Add($"{EditSupport.Describe(wall)} was {(attach ? "already attached to" : "not attached to")} {EditSupport.Describe(target)}.");
                continue;
            }

            if (attach)
            {
                wall.AddAttachment(target.Id, AttachmentLocation.Top);
            }
            else
            {
                wall.RemoveAttachment(target.Id, AttachmentLocation.Top);
            }

            outcome.Modified.Add(wall.Id.Value);
            done.Add(RevitIds.Text(wall.Id));
        }

        return new JsonObject { ["target"] = RevitIds.Text(target.Id), [attach ? "attached" : "detached"] = done };
    }

    // "by": the offset "dx,dy[,dz]" (lengths with units).
    private static XYZ Offset(JsonObject operation, string where)
    {
        var node = operation["by"] ?? throw new ToolException($"{where}.by: give the offset \"dx,dy\" or \"dx,dy,dz\", e.g. \"10',0\" (10 ft east) or \"0,-4'6\\\"\".");
        var by = RevitUnits.ParsePoint(node, where + ".by");
        if (by.GetLength() < 1e-6)
        {
            throw new ToolException($"{where}.by: the offset is zero; give a distance such as \"10',0\".");
        }

        return by;
    }

    // CopyElements by a translation does not rehost: a door/window (or other hosted instance) copied off its host keeps the
    // old host. Allowed: the host is copied too, or the copy stays in the host (along a straight wall; level for others).
    private static void RequireCopyableHosts(List<Element> elements, XYZ by, string where)
    {
        var ids = elements.Select(e => e.Id).ToHashSet();
        var problems = new List<string>();
        foreach (var instance in elements.OfType<FamilyInstance>())
        {
            if (instance.Host is not { } host || host is Level || ids.Contains(host.Id))
            {
                continue;
            }

            var level = Math.Abs(by.Z) < 1e-6;
            var stays = host is Wall wall
                ? level && wall.Location is LocationCurve { Curve: Line line } && Math.Abs(line.Direction.X * by.Y - line.Direction.Y * by.X) < 1e-6 * Math.Max(1, by.GetLength())
                : level;
            if (!stays)
            {
                problems.Add($"{EditSupport.Describe(instance)} (hosted by {EditSupport.Describe(host)})");
            }
        }

        if (problems.Count > 0)
        {
            throw new ToolException($"{where}: {string.Join(", ", problems.Take(5))}{(problems.Count > 5 ? ", ..." : string.Empty)} cannot be copied off {(problems.Count == 1 ? "its host" : "their hosts")} (Revit's copy does not rehost). Copy the host wall together with them, or place new doors/windows on the target wall with create_elements.");
        }
    }

    private static void RequireUnpinned(List<Element> elements, string where, string verb)
    {
        var pinned = elements.Where(e => e.Pinned).Select(EditSupport.Describe).ToList();
        if (pinned.Count > 0)
        {
            throw new ToolException($"{where}: {string.Join(", ", pinned)} {(pinned.Count == 1 ? "is" : "are")} pinned in Revit and cannot be {verb}. Ask the user whether to unpin {(pinned.Count == 1 ? "it" : "them")} (select, then Unpin); do not unpin yourself.");
        }
    }

    // Centre of the elements' plan extents (bounding boxes, else location points).
    private static XYZ? Center(List<Element> elements)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        var any = false;
        foreach (var element in elements)
        {
            if (element.get_BoundingBox(null) is { } box)
            {
                minX = Math.Min(minX, box.Min.X);
                minY = Math.Min(minY, box.Min.Y);
                maxX = Math.Max(maxX, box.Max.X);
                maxY = Math.Max(maxY, box.Max.Y);
                any = true;
            }
            else if (element.Location is LocationPoint point)
            {
                minX = Math.Min(minX, point.Point.X);
                minY = Math.Min(minY, point.Point.Y);
                maxX = Math.Max(maxX, point.Point.X);
                maxY = Math.Max(maxY, point.Point.Y);
                any = true;
            }
        }

        return any ? new XYZ((minX + maxX) / 2, (minY + maxY) / 2, 0) : null;
    }

    private static void AddModified(Outcome outcome, List<Element> elements) => outcome.Modified.AddRange(elements.Select(e => e.Id.Value));

    private static JsonArray Ids(List<Element> elements) => [.. elements.Select(e => (JsonNode)RevitIds.Text(e.Id))];
}
