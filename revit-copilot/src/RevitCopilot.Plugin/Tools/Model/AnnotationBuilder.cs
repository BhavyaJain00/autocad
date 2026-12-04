using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>
/// create_elements items "model_line" (3D lines on a level's plane), "detail_line" (2D lines in a plan or drafting
/// view) and "text_note" (text in a plan or drafting view, type found or created by paper size).
/// </summary>
internal static class AnnotationBuilder
{
    /// <summary>Longest text shown back in a summary.</summary>
    private const int SummaryTextLength = 80;

    /// <summary>
    /// The item's path: from - to, or points (+ closed; a repeated closing point is dropped). Field is the name used
    /// in error messages.
    /// </summary>
    public static (List<XYZ> Points, bool Closed, string Field) Path(ItemArgs item)
    {
        if (!item.Has("points"))
        {
            return ([item.RequirePoint("from"), item.RequirePoint("to")], false, "to");
        }

        var closed = item.Bool("closed") ?? false;
        var points = item.Points("points");
        return (closed ? ModelSession.OpenPolygon(points) : [.. points], closed, "points");
    }

    /// <summary>Model lines on the level's plane.</summary>
    public static ItemOutcome BuildModelLines(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var level = session.LevelOf(item);
        var (points, closed, field) = Path(item);
        var plane = SketchPlane.Create(doc, level.Id);
        var ids = new List<ElementId>();
        var length = 0.0;
        foreach (var line in ModelSession.Segments(item, field, points, closed, ModelSession.Z(level)))
        {
            var curve = doc.Create.NewModelCurve(line, plane)
                ?? throw item.Error("Revit did not create the model line.");
            session.Created(curve.Id);
            ids.Add(curve.Id);
            length += line.Length;
        }

        return new ItemOutcome(ids, LineSummary(ids.Count, length, points, "level", level.Name));
    }

    /// <summary>Detail lines in a plan or drafting view (default: the active view).</summary>
    public static ItemOutcome BuildDetailLines(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var view = session.AnnotationView(item);
        var (points, closed, field) = Path(item);
        var z = ModelSession.OnView(view, XYZ.Zero).Z;
        var ids = new List<ElementId>();
        var length = 0.0;
        foreach (var line in ModelSession.Segments(item, field, points, closed, z))
        {
            var curve = doc.Create.NewDetailCurve(view, line)
                ?? throw item.Error($"Revit did not create the detail line in view '{view.Name}'.");
            session.Created(curve.Id);
            ids.Add(curve.Id);
            length += line.Length;
        }

        return new ItemOutcome(ids, LineSummary(ids.Count, length, points, "view", ModelSession.ViewLabel(view)));
    }

    /// <summary>A text note in a plan or drafting view (default: the active view).</summary>
    public static ItemOutcome BuildTextNote(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var view = session.AnnotationView(item);
        var at = item.RequirePoint("at");
        var text = item.RequireText("text");
        var type = TypeFinder.Text(session, item);
        var note = TextNote.Create(doc, view.Id, ModelSession.OnView(view, at), text, type.Id)
            ?? throw item.Error($"Revit did not create the text in view '{view.Name}'.");
        session.Created(note.Id);
        var summary = new JsonObject
        {
            ["text"] = text.Length <= SummaryTextLength ? text : text[..(SummaryTextLength - 3)] + "...",
            ["view"] = ModelSession.ViewLabel(view),
            ["at"] = RevitUnits.Point(at),
            ["textType"] = type.Name,
        };
        if (ModelSession.Read(type, BuiltInParameter.TEXT_SIZE) is { } size)
        {
            summary["size"] = TypeFinder.InchText(size);
        }

        return new ItemOutcome([note.Id], summary);
    }

    private static JsonObject LineSummary(int count, double length, List<XYZ> points, string whereKey, string where) => new()
    {
        ["lines"] = count,
        ["length"] = RevitUnits.Length(length),
        [whereKey] = where,
        ["bbox"] = ModelSession.Box(points),
    };
}
