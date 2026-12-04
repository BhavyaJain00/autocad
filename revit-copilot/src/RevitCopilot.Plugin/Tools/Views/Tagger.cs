using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>What tag_elements did for one category.</summary>
/// <param name="Category">The category name.</param>
/// <param name="Tagged">Tags created.</param>
/// <param name="AlreadyTagged">Elements skipped because they already had a tag in the view.</param>
/// <param name="Failed">Elements Revit could not tag.</param>
/// <param name="Problem">Why the category could not be tagged (no tag family loaded ...), or null.</param>
internal sealed record TagOutcome(string Category, int Tagged, int AlreadyTagged, int Failed, string? Problem)
{
    /// <summary>The outcome for results.</summary>
    public JsonObject ToJson()
    {
        var result = new JsonObject { ["category"] = Category, ["tagged"] = Tagged };
        if (AlreadyTagged > 0)
        {
            result["alreadyTagged"] = AlreadyTagged;
        }

        if (Failed > 0)
        {
            result["failed"] = Failed;
        }

        if (Problem is not null)
        {
            result["problem"] = Problem;
        }

        return result;
    }
}

/// <summary>
/// Tags elements in a view (tag_elements, layout views): rooms with room tags at the room's location point, doors on the
/// room side, windows outside, walls at mid-length, other elements at their location. Inside a write only.
/// </summary>
internal static class Tagger
{
    /// <summary>Tags the elements of <paramref name="categories"/> visible in <paramref name="view"/>.</summary>
    /// <param name="view">A plan, elevation, section, or locked 3D view.</param>
    /// <param name="categories">Categories to tag.</param>
    /// <param name="only">When not null, tag only these elements.</param>
    /// <param name="untaggedOnly">Skip elements that already have a tag in this view.</param>
    /// <param name="leader">Tags with a leader.</param>
    /// <param name="created">Receives the new tag ids.</param>
    public static List<TagOutcome> Tag(View view, IReadOnlyList<Category> categories, IReadOnlyCollection<ElementId>? only, bool untaggedOnly, bool leader, List<ElementId> created)
    {
        var outcomes = new List<TagOutcome>();
        if (view is ViewSchedule or ViewSheet || view.ViewType is ViewType.DraftingView or ViewType.Legend)
        {
            throw new RevitCopilot.Core.Tools.ToolException($"'{view.Name}' is a {ViewLookup.TypeLabel(view.ViewType)}: tags go in plan, elevation or section views.");
        }

        if (view is View3D view3D && (!view3D.IsLocked || view3D.IsPerspective))
        {
            throw new RevitCopilot.Core.Tools.ToolException($"'{view.Name}' is an unlocked or perspective 3D view: Revit tags only in locked isometric 3D views; tag in a plan instead.");
        }

        var tagged = TaggedIds(view);
        foreach (var category in categories)
        {
            if (MissingTagFamily(view.Document, category) is { } missing)
            {
                outcomes.Add(new TagOutcome(category.Name, 0, 0, 0, missing));
                continue;
            }

            outcomes.Add(category.BuiltInCategory switch
            {
                BuiltInCategory.OST_Rooms => TagRooms(view, category, only, untaggedOnly, tagged, created),
                BuiltInCategory.OST_Areas => TagAreas(view, category, only, untaggedOnly, tagged, created),
                _ => TagElements(view, category, only, untaggedOnly, leader, tagged, created),
            });
        }

        return outcomes;
    }

    /// <summary>
    /// "no X tag family is loaded ..." when the model has no tag type for <paramref name="category"/> (Revit then makes
    /// no tag, often without an error); null when one is loaded or the category is not checked.
    /// </summary>
    private static string? MissingTagFamily(Document doc, Category category)
    {
        var (tagCategory, what, family) = category.BuiltInCategory switch
        {
            BuiltInCategory.OST_Rooms => (BuiltInCategory.OST_RoomTags, "room", "Room Tag"),
            BuiltInCategory.OST_Doors => (BuiltInCategory.OST_DoorTags, "door", "Door Tag"),
            BuiltInCategory.OST_Windows => (BuiltInCategory.OST_WindowTags, "window", "Window Tag"),
            BuiltInCategory.OST_Walls => (BuiltInCategory.OST_WallTags, "wall", "Wall Tag"),
            BuiltInCategory.OST_Areas => (BuiltInCategory.OST_AreaTags, "area", "Area Tag"),
            BuiltInCategory.OST_Furniture => (BuiltInCategory.OST_FurnitureTags, "furniture", "Furniture Tag"),
            _ => (BuiltInCategory.INVALID, string.Empty, string.Empty),
        };
        if (tagCategory == BuiltInCategory.INVALID ||
            new FilteredElementCollector(doc).OfCategory(tagCategory).WhereElementIsElementType().Any())
        {
            return null;
        }

        return $"no {what} tag family is loaded: load one (load_family search \"{family}\"), then tag again.";
    }

    /// <summary>Ids of the elements already tagged in the view (independent tags, room tags, area tags).</summary>
    private static HashSet<ElementId> TaggedIds(View view)
    {
        var doc = view.Document;
        var result = new HashSet<ElementId>();
        foreach (var tag in new FilteredElementCollector(doc, view.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
        {
            try
            {
                foreach (var id in tag.GetTaggedLocalElementIds())
                {
                    result.Add(id);
                }
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                // A broken tag: ignore.
            }
        }

        foreach (var element in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_RoomTags).WhereElementIsNotElementType())
        {
            if (element is RoomTag roomTag && roomTag.TaggedLocalRoomId is { } roomId && roomId != ElementId.InvalidElementId)
            {
                result.Add(roomId);
            }
        }

        foreach (var element in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_AreaTags).WhereElementIsNotElementType())
        {
            if (element is AreaTag areaTag && areaTag.Area is { } area)
            {
                result.Add(area.Id);
            }
        }

        return result;
    }

    private static TagOutcome TagRooms(View view, Category category, IReadOnlyCollection<ElementId>? only, bool untaggedOnly, HashSet<ElementId> tagged, List<ElementId> created)
    {
        var doc = view.Document;
        if (view is not ViewPlan || view.GenLevel is null)
        {
            return new TagOutcome(category.Name, 0, 0, 0, "room tags go in floor plans: give a floor plan view of the rooms' level.");
        }

        int done = 0, skipped = 0, failed = 0;
        string? problem = null;
        var rooms = new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
            .Where(r => r.Area > 1e-6 && r.Location is LocationPoint && (only is null || only.Contains(r.Id)))
            .ToList();
        foreach (var room in rooms)
        {
            if (untaggedOnly && tagged.Contains(room.Id))
            {
                skipped++;
                continue;
            }

            var point = ((LocationPoint)room.Location).Point;
            try
            {
                var tag = doc.Create.NewRoomTag(new LinkElementId(room.Id), new UV(point.X, point.Y), view.Id);
                if (tag is null)
                {
                    failed++;
                    problem ??= "Revit made no room tag (is a room tag family loaded? load_family search \"Room Tag\").";
                    continue;
                }

                created.Add(tag.Id);
                tagged.Add(room.Id);
                done++;
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                failed++;
                problem ??= NoTagType(ex, "room", "Room Tag");
                if (problem.StartsWith("no ", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }

        if (rooms.Count == 0)
        {
            problem ??= "no placed rooms are visible in this view (create rooms with create_elements type room first).";
        }

        return new TagOutcome(category.Name, done, skipped, failed, problem);
    }

    private static TagOutcome TagAreas(View view, Category category, IReadOnlyCollection<ElementId>? only, bool untaggedOnly, HashSet<ElementId> tagged, List<ElementId> created)
    {
        var doc = view.Document;
        if (view is not ViewPlan plan || view.ViewType != ViewType.AreaPlan)
        {
            return new TagOutcome(category.Name, 0, 0, 0, "area tags go in area plans (create_views kind area_plan).");
        }

        int done = 0, skipped = 0, failed = 0;
        string? problem = null;
        foreach (var area in new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Areas).WhereElementIsNotElementType().OfType<Area>())
        {
            if ((only is not null && !only.Contains(area.Id)) || area.Area <= 1e-6 || area.Location is not LocationPoint location)
            {
                continue;
            }

            if (untaggedOnly && tagged.Contains(area.Id))
            {
                skipped++;
                continue;
            }

            try
            {
                var tag = doc.Create.NewAreaTag(plan, area, new UV(location.Point.X, location.Point.Y));
                if (tag is null)
                {
                    failed++;
                    continue;
                }

                created.Add(tag.Id);
                done++;
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                failed++;
                problem ??= NoTagType(ex, "area", "Area Tag");
            }
        }

        return new TagOutcome(category.Name, done, skipped, failed, problem);
    }

    private static TagOutcome TagElements(View view, Category category, IReadOnlyCollection<ElementId>? only, bool untaggedOnly, bool leader, HashSet<ElementId> tagged, List<ElementId> created)
    {
        var doc = view.Document;
        int done = 0, skipped = 0, failed = 0;
        string? problem = null;
        var elements = new FilteredElementCollector(doc, view.Id).OfCategoryId(category.Id).WhereElementIsNotElementType()
            .Where(e => only is null || only.Contains(e.Id))
            .ToList();
        foreach (var element in elements)
        {
            if (untaggedOnly && tagged.Contains(element.Id))
            {
                skipped++;
                continue;
            }

            if (TagPoint(element, view) is not { } point)
            {
                failed++;
                continue;
            }

            try
            {
                var tag = IndependentTag.Create(doc, view.Id, new Reference(element), leader, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, point);
                if (tag is null)
                {
                    failed++;
                    continue;
                }

                created.Add(tag.Id);
                tagged.Add(element.Id);
                done++;
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                failed++;
                problem ??= NoTagType(ex, category.Name.ToLowerInvariant(), category.Name.TrimEnd('s') + " Tag");
                if (problem.StartsWith("no ", StringComparison.Ordinal))
                {
                    // Without a tag family none of them can be tagged.
                    failed += elements.Count - done - skipped - failed;
                    break;
                }
            }
        }

        if (elements.Count == 0)
        {
            problem ??= $"no {category.Name.ToLowerInvariant()} are visible in '{view.Name}'.";
        }

        return new TagOutcome(category.Name, done, skipped, Math.Max(0, failed), problem);
    }

    /// <summary>
    /// Where the tag goes: doors 1'-6" into the room side (against the facing direction), windows 2' outside, walls at
    /// mid-length 1' to the side, other elements at their location point or the centre of their box in the view.
    /// </summary>
    private static XYZ? TagPoint(Element element, View view)
    {
        try
        {
            if (element is FamilyInstance instance && instance.Location is LocationPoint lp)
            {
                var p = lp.Point;
                if (instance.Host is Wall && view is ViewPlan)
                {
                    var facing = instance.FacingOrientation;
                    if (ViewLookup.IsCategory(element, BuiltInCategory.OST_Doors))
                    {
                        return p - (facing * 1.5);
                    }

                    if (ViewLookup.IsCategory(element, BuiltInCategory.OST_Windows))
                    {
                        return p + (facing * 2.0);
                    }
                }

                return p;
            }

            if (element.Location is LocationCurve lc && lc.Curve is { } curve)
            {
                var mid = curve.Evaluate(0.5, true);
                if (view is ViewPlan && curve is Line line)
                {
                    var side = new XYZ(-line.Direction.Y, line.Direction.X, 0);
                    var offset = element is Wall wall ? (wall.Width / 2) + 1.0 : 1.0;
                    return mid + (side * offset);
                }

                return mid;
            }

            if (element.Location is LocationPoint point)
            {
                return point.Point;
            }

            var box = element.get_BoundingBox(view) ?? element.get_BoundingBox(null);
            return box is null ? null : (box.Min + box.Max) / 2;
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            return null;
        }
    }

    private static string NoTagType(Exception ex, string what, string family)
    {
        var message = ex.Message.Trim();
        return message.Contains("tag type", StringComparison.OrdinalIgnoreCase) || message.Contains("no loaded", StringComparison.OrdinalIgnoreCase) || message.Contains("family", StringComparison.OrdinalIgnoreCase)
            ? $"no {what} tag family is loaded: load one (load_family search \"{family}\"), then tag again."
            : "Revit could not tag some of them: " + message;
    }
}
