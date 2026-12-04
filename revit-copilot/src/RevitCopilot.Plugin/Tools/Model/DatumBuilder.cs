using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>create_elements items "level" (with its floor and ceiling plan views) and "grid".</summary>
internal static class DatumBuilder
{
    /// <summary>A new level, by default with a floor plan and a ceiling plan named like it.</summary>
    public static ItemOutcome BuildLevel(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var name = item.RequireText("name");
        var elevation = item.RequireLength("elevation");
        var levels = session.Levels();
        if (levels.FirstOrDefault(l => TypeFinder.Key(l.Name) == TypeFinder.Key(name)) is { } existing)
        {
            throw item.FieldError("name", $"level '{existing.Name}' already exists (id {RevitIds.Text(existing.Id)}, elevation {RevitUnits.FeetInchText(existing.Elevation)}). Use it by name in level / top_level instead of creating it, or pick another name.");
        }

        if (levels.FirstOrDefault(l => Math.Abs(l.Elevation - elevation) < ModelSession.Tolerance) is { } same)
        {
            session.Note($"level '{same.Name}' is already at {RevitUnits.FeetInchText(elevation)}.");
        }

        var level = Level.Create(doc, elevation)
            ?? throw item.Error("Revit did not create the level.");
        try
        {
            level.Name = name;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw item.FieldError("name", $"Revit refused the name '{name}' ({ex.Message}). Avoid characters such as : {{ }} [ ] | ; < > ? ` ~.");
        }

        session.Created(level.Id);
        var views = new JsonArray();
        if (item.Bool("plan_views") ?? true)
        {
            var types = TypeFinder.Collect<ViewFamilyType>(doc);
            foreach (var (family, label) in new[] { (ViewFamily.FloorPlan, "floor plan"), (ViewFamily.CeilingPlan, "ceiling plan") })
            {
                var viewType = types.FirstOrDefault(t => t.ViewFamily == family);
                if (viewType is null)
                {
                    session.Note($"this model has no {label} view type, so no {label} was made for the level.");
                    continue;
                }

                var plan = ViewPlan.Create(doc, viewType.Id, level.Id);
                session.Created(plan.Id);
                if (!string.Equals(plan.Name, name, StringComparison.Ordinal))
                {
                    try
                    {
                        plan.Name = name;
                    }
                    catch (Autodesk.Revit.Exceptions.ApplicationException)
                    {
                        // Another view of this kind already has the name; keep Revit's.
                    }
                }

                views.Add(new JsonObject { ["id"] = RevitIds.Text(plan.Id), ["name"] = plan.Name, ["kind"] = label });
            }
        }

        var summary = new JsonObject
        {
            ["name"] = level.Name,
            ["elevation"] = RevitUnits.Length(level.Elevation),
        };
        if (views.Count > 0)
        {
            summary["views"] = views;
        }

        return new ItemOutcome([level.Id], summary);
    }

    /// <summary>A straight grid line, optionally named ("A", "1").</summary>
    public static ItemOutcome BuildGrid(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var from = item.RequirePoint("from");
        var to = item.RequirePoint("to");
        if (from.DistanceTo(to) < 0.01)
        {
            throw item.Error("from and to are the same point.");
        }

        var name = item.Text("name");
        if (name is not null)
        {
            var taken = TypeFinder.Collect<Grid>(doc).FirstOrDefault(g => TypeFinder.Key(g.Name) == TypeFinder.Key(name));
            if (taken is not null)
            {
                throw item.FieldError("name", $"grid '{taken.Name}' already exists (id {RevitIds.Text(taken.Id)}). Grid names must be unique: pick another name.");
            }
        }

        var grid = Grid.Create(doc, Line.CreateBound(from, to))
            ?? throw item.Error("Revit did not create the grid.");
        session.Created(grid.Id);
        if (name is not null)
        {
            try
            {
                grid.Name = name;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                throw item.FieldError("name", $"Revit refused the grid name '{name}' ({ex.Message}).");
            }
        }

        var summary = new JsonObject
        {
            ["name"] = grid.Name,
            ["from"] = RevitUnits.Point(from),
            ["to"] = RevitUnits.Point(to),
            ["length"] = RevitUnits.Length(from.DistanceTo(to)),
        };
        return new ItemOutcome([grid.Id], summary);
    }
}
