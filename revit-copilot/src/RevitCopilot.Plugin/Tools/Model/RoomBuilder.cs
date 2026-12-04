using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>
/// create_elements items "room" (a room placed at a point; reports its area and whether it is enclosed) and
/// "room_separator" (room separation lines that close or split rooms where there is no wall).
/// </summary>
internal static class RoomBuilder
{
    /// <summary>A named room at a point inside walls or separators.</summary>
    public static ItemOutcome BuildRoom(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var level = session.LevelOf(item);
        var at = item.RequirePoint("at");
        var name = item.RequireText("name");
        var room = doc.Create.NewRoom(level, new UV(at.X, at.Y))
            ?? throw item.Error($"Revit did not place a room at {RevitUnits.PointInput(at)} on '{level.Name}'.");
        session.Created(room.Id);
        room.Name = name;
        if (item.Text("number") is { } number)
        {
            room.Number = number;
        }

        doc.Regenerate();
        var area = room.Area;
        var enclosed = area > 1e-6;
        if (!enclosed)
        {
            session.Note($"room '{name}' at {RevitUnits.PointInput(at)} is NOT enclosed (area 0): the walls or room separators around it do not close, or the point is outside them. Close the boundary (walls or a room_separator); the room stays and gets its area when the boundary closes.");
        }

        var summary = new JsonObject
        {
            ["name"] = name,
            ["number"] = room.Number,
            ["level"] = level.Name,
            ["at"] = RevitUnits.Point(at),
            ["enclosed"] = enclosed,
            ["area"] = ModelSession.Area(area),
        };
        if (enclosed)
        {
            summary["perimeter"] = RevitUnits.Length(room.Perimeter);
        }

        return new ItemOutcome([room.Id], summary);
    }

    /// <summary>Room separation lines along from - to or through points, on the level's floor plan.</summary>
    public static ItemOutcome BuildSeparator(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var level = session.LevelOf(item);
        var view = session.PlanViewOf(level)
            ?? throw item.Error($"room separators need a floor plan view of level '{level.Name}', and it has none. Create one first (create_views, or a level item with plan_views).");
        var (points, closed, field) = AnnotationBuilder.Path(item);
        var array = new CurveArray();
        var length = 0.0;
        foreach (var line in ModelSession.Segments(item, field, points, closed, ModelSession.Z(level)))
        {
            array.Append(line);
            length += line.Length;
        }

        var plane = SketchPlane.Create(doc, level.Id);
        var created = doc.Create.NewRoomBoundaryLines(plane, array, view)
            ?? throw item.Error("Revit did not create the room separation lines.");
        var ids = new List<ElementId>();
        foreach (ModelCurve curve in created)
        {
            session.Created(curve.Id);
            ids.Add(curve.Id);
        }

        var summary = new JsonObject
        {
            ["level"] = level.Name,
            ["lines"] = ids.Count,
            ["length"] = RevitUnits.Length(length),
            ["bbox"] = ModelSession.Box(points),
        };
        return new ItemOutcome(ids, summary);
    }
}
