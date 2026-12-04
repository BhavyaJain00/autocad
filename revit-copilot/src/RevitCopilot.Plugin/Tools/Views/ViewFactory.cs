using System.Globalization;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>A view made by <see cref="ViewFactory"/>.</summary>
/// <param name="View">The new view.</param>
/// <param name="Kind">The create_views kind it was made as.</param>
internal sealed record MadeView(View View, string Kind);

/// <summary>
/// Makes views inside one write (create_views, create_drawing_set): floor / ceiling / site / area plans, elevations
/// (one marker per side, outside the building, cropped to it), sections, callouts, 3D views, drafting views, legends,
/// schedules and plan layouts (walls / doors / windows / furniture). Every view gets a unique name and the scale asked
/// (1/4" = 1'-0" by default); in Watch mode the user sees each one appear (<see cref="WriteScope.Checkpoint"/>).
/// </summary>
internal sealed class ViewFactory
{
    /// <summary>The create_views kinds.</summary>
    public static readonly string[] Kinds = ["floor_plan", "ceiling_plan", "site_plan", "area_plan", "elevation", "section", "callout", "3d", "drafting", "legend", "schedule", "layout"];

    /// <summary>The layout kinds.</summary>
    public static readonly string[] LayoutKinds = ["walls", "doors", "windows", "furniture"];

    /// <summary>Plan / elevation / section scale when none is given: 1/4" = 1'-0".</summary>
    public const int DefaultScale = 48;

    /// <summary>Site plan scale when none is given: 1/16" = 1'-0".</summary>
    public const int DefaultSiteScale = 192;

    /// <summary>Callout (enlarged plan) scale when none is given: 1/2" = 1'-0".</summary>
    public const int DefaultCalloutScale = 24;

    /// <summary>How far outside the building the elevation markers stand (feet).</summary>
    public const double MarkerMargin = 15.0;

    // Plan clutter hidden in wall / door / window layouts.
    private static readonly string[] Clutter =
    [
        "OST_Furniture", "OST_FurnitureSystems", "OST_Casework", "OST_PlumbingFixtures", "OST_LightingFixtures", "OST_ElectricalFixtures",
        "OST_ElectricalEquipment", "OST_SpecialityEquipment", "OST_Planting", "OST_Entourage", "OST_GenericModel",
    ];

    private readonly WriteScope _scope;

    /// <summary>Creates the factory for one write.</summary>
    public ViewFactory(WriteScope scope)
    {
        _scope = scope;
    }

    /// <summary>Notes for the AI (things set differently than asked, missing tag families ...).</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Ids of everything created (views, elevation markers, tags).</summary>
    public List<ElementId> Created { get; } = [];

    /// <summary>The views made, in order.</summary>
    public List<MadeView> Made { get; } = [];

    private Document Doc => _scope.Document;

    /// <summary>Makes the view(s) of one create_views item.</summary>
    /// <exception cref="ToolException">A bad argument or Revit refused (the message names <paramref name="what"/>).</exception>
    public IReadOnlyList<View> CreateItem(ToolArguments item, string what)
    {
        var kind = item.GetString("kind").Trim().ToLowerInvariant().Replace(' ', '_');
        var name = item.GetStringOrNull("name");
        int? scale = item.Has("scale") ? ViewText.ParseScale(item.Node("scale"), what + ".scale") : null;
        var typeName = item.GetStringOrNull("type");
        var before = Made.Count;
        try
        {
            switch (kind)
            {
                case "floor_plan" or "plan":
                    FloorPlan(Level(item, what), name, scale, typeName);
                    break;
                case "ceiling_plan" or "rcp":
                    CeilingPlan(Level(item, what), name, scale, typeName);
                    break;
                case "site_plan" or "site":
                    SitePlan(item.Has("level") ? Level(item, what) : null, name, scale);
                    break;
                case "area_plan":
                    AreaPlan(Level(item, what), item.GetStringOrNull("scheme"), name, scale);
                    break;
                case "elevation" or "elevations":
                    Elevations(
                        item.GetStringOrNull("direction") ?? "all",
                        item.Has("around") ? RevitUnits.ParsePoint(item.Node("around"), what + ".around") : null,
                        name,
                        scale,
                        typeName);
                    break;
                case "section":
                    Section(
                        RevitUnits.ParsePoint(item.Node("from") ?? throw new ToolException($"{what}: a section needs from and to (the section line in plan)."), what + ".from"),
                        RevitUnits.ParsePoint(item.Node("to") ?? throw new ToolException($"{what}: a section needs from and to (the section line in plan)."), what + ".to"),
                        item.Has("depth") ? RevitUnits.ParseLength(item.Node("depth"), what + ".depth") : null,
                        item.Has("height") ? RevitUnits.ParseLength(item.Node("height"), what + ".height") : null,
                        name,
                        scale,
                        typeName);
                    break;
                case "callout":
                    Callout(
                        ViewLookup.FindView(Doc, item.Node("parent") ?? throw new ToolException($"{what}: a callout needs parent (the plan, section or elevation it is drawn in), min and max."), what + ".parent"),
                        RevitUnits.ParsePoint(item.Node("min") ?? throw new ToolException($"{what}: a callout needs min and max (opposite corners)."), what + ".min"),
                        RevitUnits.ParsePoint(item.Node("max") ?? throw new ToolException($"{what}: a callout needs min and max (opposite corners)."), what + ".max"),
                        name,
                        scale,
                        typeName);
                    break;
                case "3d" or "3d_view" or "three_d":
                    ThreeD(string.Equals(item.GetStringOrNull("mode"), "perspective", StringComparison.OrdinalIgnoreCase), name, scale, typeName);
                    break;
                case "drafting" or "drafting_view":
                    Drafting(name, scale, typeName);
                    break;
                case "legend":
                    Legend(name, scale);
                    break;
                case "schedule":
                    Schedule(
                        item.GetStringOrNull("category") ?? throw new ToolException($"{what}: a schedule needs category (doors, windows, rooms, areas, walls, floors, furniture ...)."),
                        item.Has("fields") ? item.GetStringList("fields") : null,
                        SortFields(item),
                        item.Has("itemize") ? item.GetBool("itemize") : null,
                        item.Has("totals") ? item.GetBool("totals") : null,
                        name);
                    break;
                case "layout":
                    Layout(
                        item.GetStringOrNull("layout") ?? throw new ToolException($"{what}: a layout needs layout: walls, doors, windows or furniture."),
                        Level(item, what),
                        name,
                        scale,
                        item.GetBool("tag", fallback: true));
                    break;
                default:
                    throw new ToolException($"{what}: unknown kind '{kind}'. Kinds: {string.Join(", ", Kinds)}.");
            }
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            throw new ToolException($"{what} ({kind}): Revit refused: {ex.Message.Trim()}", ex);
        }

        if (item.Has("template"))
        {
            var template = ViewLookup.FindTemplate(Doc, item.Node("template"));
            foreach (var made in Made.Skip(before))
            {
                ViewSettings.ApplyTemplate(made.View, template);
            }
        }

        return [.. Made.Skip(before).Select(m => m.View)];
    }

    /// <summary>A floor plan of <paramref name="level"/> ("GROUND FLOOR PLAN").</summary>
    public ViewPlan FloorPlan(Level level, string? name, int? scale, string? typeName = null)
    {
        var type = ViewLookup.ViewFamilyType(Doc, ViewFamily.FloorPlan, typeName);
        var view = ViewPlan.Create(Doc, type.Id, level.Id);
        Finish(view, "floor_plan", name ?? ViewLookup.FloorName(Doc, level) + " PLAN", scale ?? DefaultScale);
        return view;
    }

    /// <summary>A reflected ceiling plan of <paramref name="level"/>.</summary>
    public ViewPlan CeilingPlan(Level level, string? name, int? scale, string? typeName = null)
    {
        var type = ViewLookup.ViewFamilyType(Doc, ViewFamily.CeilingPlan, typeName);
        var view = ViewPlan.Create(Doc, type.Id, level.Id);
        Finish(view, "ceiling_plan", name ?? ViewLookup.FloorName(Doc, level) + " REFLECTED CEILING PLAN", scale ?? DefaultScale);
        return view;
    }

    /// <summary>
    /// The site plan: a floor plan of the ground level seen from above the roof (cut plane above the top level), site
    /// categories (topography, property lines, planting, parking, roads) shown, the "Site Plan" template's look when the
    /// model has one, 1/16" = 1'-0" unless asked otherwise.
    /// </summary>
    public ViewPlan SitePlan(Level? level, string? name, int? scale)
    {
        level ??= ViewLookup.GroundLevel(Doc) ?? throw new ToolException("The model has no levels: create the levels first (setup_project or create_elements level).");
        var type = ViewLookup.ViewFamilyType(Doc, ViewFamily.FloorPlan);
        var view = ViewPlan.Create(Doc, type.Id, level.Id);
        if (ViewLookup.TemplateNamed(Doc, "Site Plan", "Architectural Site Plan", "Site") is { } template && view.IsValidViewTemplate(template.Id))
        {
            try
            {
                view.ViewTemplateId = template.Id;
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                // Plain floor plan settings then.
            }
        }

        ViewSettings.DetachTemplate(view);
        ViewSettings.SetCategoriesHidden(
            view,
            ViewSettings.Categories(Doc, "OST_Toposolid", "OST_Topography", "OST_SiteProperty", "OST_Planting", "OST_Parking", "OST_Roads", "OST_Hardscape", "OST_Site", "OST_Entourage"),
            hidden: false,
            Notes);

        // Look at the building from above its roof (ProjectElevation: the same Z as the model geometry).
        var levels = ViewLookup.Levels(Doc);
        var top = Math.Max(levels.Count > 0 ? levels[^1].ProjectElevation : level.ProjectElevation, ViewLookup.BuildingBox(Doc)?.Max.Z ?? level.ProjectElevation);
        var above = Math.Max(20.0, top - level.ProjectElevation + 15.0);
        try
        {
            var range = view.GetViewRange();
            range.SetLevelId(PlanViewPlane.TopClipPlane, level.Id);
            range.SetOffset(PlanViewPlane.TopClipPlane, above + 5.0);
            range.SetOffset(PlanViewPlane.CutPlane, above);
            range.SetLevelId(PlanViewPlane.BottomClipPlane, level.Id);
            range.SetOffset(PlanViewPlane.BottomClipPlane, -10.0);
            range.SetLevelId(PlanViewPlane.ViewDepthPlane, level.Id);
            range.SetOffset(PlanViewPlane.ViewDepthPlane, -20.0);
            view.SetViewRange(range);
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            Notes.Add($"'{view.Name}': the view range for a site plan (cut above the roof) was not set: {ex.Message.Trim()}");
        }

        Finish(view, "site_plan", name ?? "SITE PLAN", scale ?? DefaultSiteScale);
        return view;
    }

    /// <summary>An area plan of <paramref name="level"/> in an area scheme (default: Gross Building, else the first).</summary>
    public ViewPlan AreaPlan(Level level, string? schemeName, string? name, int? scale)
    {
        var schemes = new FilteredElementCollector(Doc).OfClass(typeof(AreaScheme)).Cast<AreaScheme>().ToList();
        if (schemes.Count == 0)
        {
            throw new ToolException("This model has no area schemes (Architecture > Area and Volume Computations), so no area plan can be made. Use a room schedule (kind schedule, category rooms) for the area statement instead.");
        }

        var scheme = schemeName is null
            ? schemes.FirstOrDefault(s => s.IsGrossBuildingArea) ?? schemes[0]
            : schemes.FirstOrDefault(s => string.Equals(s.Name, schemeName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolException($"No area scheme '{schemeName}'. Schemes: {string.Join(", ", schemes.Select(s => s.Name))}.");
        var view = ViewPlan.CreateAreaPlan(Doc, scheme.Id, level.Id);
        Finish(view, "area_plan", name ?? $"{ViewLookup.FloorName(Doc, level)} AREA PLAN ({scheme.Name.ToUpperInvariant()})", scale ?? DefaultScale);
        return view;
    }

    /// <summary>
    /// Building elevations: one marker per side, <see cref="MarkerMargin"/> outside the building (or around
    /// <paramref name="around"/>), each view looking at that face and cropped to the building from below the ground
    /// level to 5' above the top. North elevation = the north face (seen looking south).
    /// </summary>
    public List<View> Elevations(string direction, XYZ? around, string? name, int? scale, string? typeName = null)
    {
        var sides = direction.Trim().ToLowerInvariant() switch
        {
            "all" => new[] { "north", "south", "east", "west" },
            "north" or "south" or "east" or "west" => new[] { direction.Trim().ToLowerInvariant() },
            _ => throw new ToolException($"direction must be north, south, east, west or all (got '{direction}')."),
        };
        var box = ViewLookup.BuildingBox(Doc);
        var center = around ?? (box is null ? XYZ.Zero : (box.Min + box.Max) / 2);
        double minX = box?.Min.X ?? center.X - 15, maxX = box?.Max.X ?? center.X + 15, minY = box?.Min.Y ?? center.Y - 15, maxY = box?.Max.Y ?? center.Y + 15;
        if (around is not null && box is not null)
        {
            // Keep the markers outside the building even around another point.
            minX = Math.Min(minX, around.X - 1);
            maxX = Math.Max(maxX, around.X + 1);
            minY = Math.Min(minY, around.Y - 1);
            maxY = Math.Max(maxY, around.Y + 1);
        }

        var host = HostPlan();
        var type = ViewLookup.ViewFamilyType(Doc, ViewFamily.Elevation, typeName);
        var ratio = scale ?? DefaultScale;
        var (bottom, top) = VerticalRange(null);
        var result = new List<View>();
        foreach (var side in sides)
        {
            var (point, facing) = side switch
            {
                "north" => (new XYZ(center.X, maxY + MarkerMargin, 0), XYZ.BasisY),
                "south" => (new XYZ(center.X, minY - MarkerMargin, 0), -XYZ.BasisY),
                "east" => (new XYZ(maxX + MarkerMargin, center.Y, 0), XYZ.BasisX),
                _ => (new XYZ(minX - MarkerMargin, center.Y, 0), -XYZ.BasisX),
            };
            var marker = ElevationMarker.CreateElevationMarker(Doc, type.Id, point, ratio);
            Created.Add(marker.Id);
            var view = CreateFacing(marker, host, facing, side);
            CropToBuilding(view, box, bottom, top);
            var title = sides.Length == 1 && name is not null ? name : side.ToUpperInvariant() + " ELEVATION";
            Finish(view, "elevation", title, ratio);
            result.Add(view);
        }

        return result;
    }

    /// <summary>
    /// A building section along the line <paramref name="from"/> -&gt; <paramref name="to"/> (in plan), looking to the left
    /// of that direction (drawn west -&gt; east it looks north), from 4' below the lowest level to 5' above the top (or
    /// <paramref name="height"/> above the ground level), as deep as the building beyond the line (or
    /// <paramref name="depth"/>). Named "SECTION A-A", "SECTION B-B" ... unless named.
    /// </summary>
    public ViewSection Section(XYZ from, XYZ to, double? depth, double? height, string? name, int? scale, string? typeName = null)
    {
        var p0 = new XYZ(from.X, from.Y, 0);
        var p1 = new XYZ(to.X, to.Y, 0);
        var length = p0.DistanceTo(p1);
        if (length < 1.0)
        {
            throw new ToolException("A section line must be at least 1' long: from and to are the two ends of the line in plan.");
        }

        var direction = (p1 - p0).Normalize();
        var toViewer = direction.CrossProduct(XYZ.BasisZ);
        var origin = (p0 + p1) / 2;
        var (bottom, top) = VerticalRange(height);
        var look = -toViewer;
        if (depth is null)
        {
            var box = ViewLookup.BuildingBox(Doc);
            var far = 10.0;
            if (box is not null)
            {
                foreach (var corner in Corners(box, bottom, top))
                {
                    far = Math.Max(far, (corner - origin).DotProduct(look) + 5.0);
                }
            }

            depth = far;
        }

        var transform = Transform.Identity;
        transform.Origin = origin;
        transform.BasisX = direction;
        transform.BasisY = XYZ.BasisZ;
        transform.BasisZ = toViewer;
        var sectionBox = new BoundingBoxXYZ
        {
            Transform = transform,
            Min = new XYZ(-length / 2, bottom, -depth.Value),
            Max = new XYZ(length / 2, top, 0),
        };
        var type = ViewLookup.ViewFamilyType(Doc, ViewFamily.Section, typeName);
        var view = ViewSection.CreateSection(Doc, type.Id, sectionBox);
        Finish(view, "section", name ?? NextSectionName(), scale ?? DefaultScale);
        return view;
    }

    /// <summary>A callout of <paramref name="parent"/> over the rectangle min-max (an enlarged plan, e.g. the staircase).</summary>
    public View Callout(View parent, XYZ min, XYZ max, string? name, int? scale, string? typeName = null)
    {
        if (parent.ViewType is not (ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.EngineeringPlan or ViewType.Section or ViewType.Elevation or ViewType.Detail))
        {
            throw new ToolException($"Callouts can be drawn in floor / ceiling plans, sections and elevations; '{parent.Name}' is a {ViewLookup.TypeLabel(parent.ViewType)}.");
        }

        ViewFamilyType type;
        if (string.Equals(typeName, "detail", StringComparison.OrdinalIgnoreCase))
        {
            type = ViewLookup.ViewFamilyType(Doc, ViewFamily.Detail);
        }
        else if (typeName is not null)
        {
            type = new FilteredElementCollector(Doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolException($"No view type '{typeName}' for the callout. Leave type out to use the parent view's type, or \"detail\".");
        }
        else
        {
            type = Doc.GetElement(parent.GetTypeId()) as ViewFamilyType ?? ViewLookup.ViewFamilyType(Doc, ViewFamily.Detail);
        }

        var z = parent.GenLevel?.ProjectElevation ?? 0;
        var a = parent is ViewPlan ? new XYZ(Math.Min(min.X, max.X), Math.Min(min.Y, max.Y), z) : min;
        var b = parent is ViewPlan ? new XYZ(Math.Max(min.X, max.X), Math.Max(min.Y, max.Y), z) : max;
        var view = ViewSection.CreateCallout(Doc, parent.Id, type.Id, a, b);
        Finish(view, "callout", name ?? parent.Name + " - CALLOUT", scale ?? DefaultCalloutScale);
        return view;
    }

    /// <summary>A 3D view: isometric (default), or a perspective from the south-east corner at eye height.</summary>
    public View3D ThreeD(bool perspective, string? name, int? scale, string? typeName = null)
    {
        var type = ViewLookup.ViewFamilyType(Doc, ViewFamily.ThreeDimensional, typeName);
        var view = perspective ? View3D.CreatePerspective(Doc, type.Id) : View3D.CreateIsometric(Doc, type.Id);
        if (perspective && ViewLookup.BuildingBox(Doc) is { } box)
        {
            var size = Math.Max(box.Max.X - box.Min.X, box.Max.Y - box.Min.Y);
            var ground = ViewLookup.GroundLevel(Doc)?.ProjectElevation ?? box.Min.Z;
            var eye = new XYZ(box.Max.X + size, box.Min.Y - size, ground + 5.5);
            var target = new XYZ((box.Min.X + box.Max.X) / 2, (box.Min.Y + box.Max.Y) / 2, (box.Min.Z + box.Max.Z) / 2);
            var forward = (target - eye).Normalize();
            var right = forward.CrossProduct(XYZ.BasisZ).Normalize();
            var up = right.CrossProduct(forward).Normalize();
            try
            {
                view.SetOrientation(new ViewOrientation3D(eye, up, forward));
                if (view.CanSaveOrientation())
                {
                    // SetOrientation is temporary; saved = the camera used when the model is opened again.
                    view.SaveOrientation();
                }
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                Notes.Add($"'{view.Name}': the camera was not aimed at the building ({ex.Message.Trim()}).");
            }
        }

        Finish(view, "3d", name ?? (perspective ? "PERSPECTIVE VIEW" : "3D VIEW"), perspective ? null : scale);
        return view;
    }

    /// <summary>An empty drafting view.</summary>
    public ViewDrafting Drafting(string? name, int? scale, string? typeName = null)
    {
        var type = ViewLookup.ViewFamilyType(Doc, ViewFamily.Drafting, typeName);
        var view = ViewDrafting.Create(Doc, type.Id);
        Finish(view, "drafting", name ?? "DRAFTING VIEW", scale ?? DefaultScale);
        return view;
    }

    /// <summary>An empty legend (Revit's API copies an existing legend; it cannot make the first one).</summary>
    public View Legend(string? name, int? scale)
    {
        var source = ViewLookup.AllViews(Doc).FirstOrDefault(v => v.ViewType == ViewType.Legend)
            ?? throw new ToolException("Revit's API cannot create the first legend view of a model. Ask the user to make one (View > Legends > Legend) and call again, or use a drafting view (kind drafting) or a schedule.");
        if (!source.CanViewBeDuplicated(ViewDuplicateOption.Duplicate))
        {
            throw new ToolException($"The legend '{source.Name}' cannot be duplicated, so no new legend can be made.");
        }

        var view = Doc.GetElement(source.Duplicate(ViewDuplicateOption.Duplicate)) as View
            ?? throw new ToolException("Revit did not create the legend.");
        Finish(view, "legend", name ?? "LEGEND", scale);
        return view;
    }

    /// <summary>
    /// A schedule of <paramref name="categoryWord"/> with the given fields (good defaults per category: doors Mark /
    /// Type / Width / Height / Count, windows + Sill Height, rooms Number / Name / Area / Level), sorted, itemized, and for
    /// rooms / areas a grand total of Area (the area statement).
    /// </summary>
    public ViewSchedule Schedule(string categoryWord, IReadOnlyList<string>? fieldNames, IReadOnlyList<string>? sortBy, bool? itemize, bool? totals, string? name)
    {
        var category = ViewLookup.FindCategory(Doc, categoryWord)
            ?? throw new ToolException($"No category '{categoryWord}' for a schedule. Use doors, windows, rooms, areas, walls, floors, furniture, plumbing_fixtures, casework ...");
        var bic = category.BuiltInCategory;
        ViewSchedule schedule;
        if (bic == BuiltInCategory.OST_Areas)
        {
            var scheme = new FilteredElementCollector(Doc).OfClass(typeof(AreaScheme)).Cast<AreaScheme>().OrderBy(s => s.IsGrossBuildingArea ? 0 : 1).FirstOrDefault()
                ?? throw new ToolException("This model has no area schemes; schedule rooms instead (category rooms).");
            schedule = ViewSchedule.CreateSchedule(Doc, category.Id, scheme.Id);
        }
        else
        {
            schedule = ViewSchedule.CreateSchedule(Doc, category.Id);
        }

        var definition = schedule.Definition;
        var available = definition.GetSchedulableFields();
        var wanted = fieldNames is { Count: > 0 } ? fieldNames : DefaultFields(bic);
        var added = new List<(string Name, ScheduleField Field)>();
        var missing = new List<string>();
        foreach (var fieldName in wanted)
        {
            var match = fieldName.Equals("count", StringComparison.OrdinalIgnoreCase)
                ? available.FirstOrDefault(f => f.FieldType == ScheduleFieldType.Count)
                : null;
            match ??= available
                .Where(f => string.Equals(f.GetName(Doc), fieldName.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f.FieldType == ScheduleFieldType.Instance ? 0 : f.FieldType == ScheduleFieldType.ElementType ? 1 : 2)
                .FirstOrDefault();
            if (match is null)
            {
                missing.Add(fieldName);
                continue;
            }

            if (added.Any(a => string.Equals(a.Name, fieldName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            added.Add((fieldName, definition.AddField(match)));
        }

        if (added.Count == 0)
        {
            throw new ToolException($"None of the fields {string.Join(", ", wanted)} exist for {category.Name}. Fields: {string.Join(", ", available.Select(f => f.GetName(Doc)).Distinct().Take(40))}.");
        }

        if (missing.Count > 0)
        {
            Notes.Add($"Schedule of {category.Name}: fields not found and left out: {string.Join(", ", missing)}. Available: {string.Join(", ", available.Select(f => f.GetName(Doc)).Distinct().Take(40))}.");
        }

        foreach (var sortName in sortBy ?? DefaultSort(bic))
        {
            var field = added.FirstOrDefault(a => string.Equals(a.Name, sortName, StringComparison.OrdinalIgnoreCase)).Field;
            if (field is null)
            {
                if (sortBy is not null)
                {
                    Notes.Add($"Schedule of {category.Name}: cannot sort by '{sortName}' (add it to fields).");
                }

                continue;
            }

            if (definition.CanSortByField(field.FieldId))
            {
                definition.AddSortGroupField(new ScheduleSortGroupField(field.FieldId, ScheduleSortOrder.Ascending));
            }
        }

        definition.IsItemized = itemize ?? true;
        if (totals ?? bic is BuiltInCategory.OST_Rooms or BuiltInCategory.OST_Areas)
        {
            foreach (var (fieldName, field) in added)
            {
                if (fieldName.Equals("area", StringComparison.OrdinalIgnoreCase) && field.CanTotal())
                {
                    field.DisplayType = ScheduleFieldDisplayType.Totals;
                }
            }

            definition.ShowGrandTotal = true;
        }

        Finish(schedule, "schedule", name ?? DefaultScheduleName(category), null);
        return schedule;
    }

    /// <summary>
    /// A layout plan of <paramref name="level"/>: "GROUND FLOOR - DOOR LAYOUT" etc. Walls / doors / windows layouts hide
    /// furniture and fixtures and tag their walls / doors / windows; the furniture layout shows furniture, casework and
    /// fixtures and tags the rooms. Dimensions are left to add_dimensions.
    /// </summary>
    public ViewPlan Layout(string layoutKind, Level level, string? name, int? scale, bool tag)
    {
        var kind = layoutKind.Trim().ToLowerInvariant().TrimEnd('s') switch
        {
            "wall" => "walls",
            "door" => "doors",
            "window" => "windows",
            "furniture" => "furniture",
            _ => throw new ToolException($"layout must be one of {string.Join(", ", LayoutKinds)} (got '{layoutKind}')."),
        };
        var type = ViewLookup.ViewFamilyType(Doc, ViewFamily.FloorPlan);
        var view = ViewPlan.Create(Doc, type.Id, level.Id);
        ViewSettings.DetachTemplate(view);
        var clutter = ViewSettings.Categories(Doc, Clutter);
        if (kind == "furniture")
        {
            ViewSettings.SetCategoriesHidden(view, clutter.Where(c => c.BuiltInCategory != BuiltInCategory.OST_Planting && c.BuiltInCategory != BuiltInCategory.OST_Entourage), hidden: false, Notes);
        }
        else
        {
            ViewSettings.SetCategoriesHidden(view, clutter, hidden: true, Notes);
        }

        var title = kind switch
        {
            "walls" => "WALL LAYOUT",
            "doors" => "DOOR LAYOUT",
            "windows" => "WINDOW LAYOUT",
            _ => "FURNITURE LAYOUT",
        };
        Finish(view, "layout", name ?? $"{ViewLookup.FloorName(Doc, level)} - {title}", scale ?? DefaultScale, checkpoint: false);
        if (tag)
        {
            _scope.Regenerate();
            var tagCategory = ViewSettings.Categories(Doc, kind switch
            {
                "walls" => "OST_Walls",
                "doors" => "OST_Doors",
                "windows" => "OST_Windows",
                _ => "OST_Rooms",
            });
            foreach (var outcome in Tagger.Tag(view, tagCategory, null, untaggedOnly: true, leader: false, Created))
            {
                if (outcome.Problem is not null && outcome.Tagged == 0)
                {
                    Notes.Add($"'{view.Name}': {outcome.Category} not tagged: {outcome.Problem}");
                }
            }
        }

        _scope.Checkpoint();
        return view;
    }

    /// <summary>The floor plan the elevation markers are made in: a floor plan of the ground level (made if none exists).</summary>
    private ViewPlan HostPlan()
    {
        var ground = ViewLookup.GroundLevel(Doc) ?? throw new ToolException("The model has no levels: create the levels first (setup_project or create_elements level).");
        // The markers stand outside the building: an uncropped plan of the ground level sees them.
        var plans = new FilteredElementCollector(Doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && !v.IsCallout)
            .OrderBy(v => v.GenLevel?.Id == ground.Id ? 0 : 1)
            .ThenBy(v => v.CropBoxActive ? 1 : 0)
            .ThenBy(v => v.Name.Contains("LAYOUT", StringComparison.OrdinalIgnoreCase) || v.Name.Contains("SITE", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ToList();
        var host = plans.FirstOrDefault();
        if (host is not null)
        {
            return host;
        }

        Notes.Add("No floor plan existed to place the elevation markers in, so one was made.");
        return FloorPlan(ground, null, null);
    }

    /// <summary>
    /// Makes the elevation of <paramref name="marker"/> that shows the face whose outward normal is
    /// <paramref name="facing"/> (the view looks the other way). The index-to-direction mapping is checked, not assumed.
    /// </summary>
    private ViewSection CreateFacing(ElevationMarker marker, ViewPlan host, XYZ facing, string side)
    {
        // Usual mapping: index 0 looks west (-X), 1 north (+Y), 2 east (+X), 3 south (-Y). The view direction points at the viewer.
        var guess = side switch
        {
            "north" => 3,
            "south" => 1,
            "east" => 0,
            _ => 2,
        };
        var wrong = new List<ElementId>();
        ViewSection? found = null;
        foreach (var index in new[] { guess, (guess + 1) % 4, (guess + 2) % 4, (guess + 3) % 4 })
        {
            if (!marker.IsAvailableIndex(index))
            {
                continue;
            }

            var view = marker.CreateElevation(Doc, host.Id, index);
            _scope.Regenerate();
            if (view.ViewDirection.DotProduct(facing) > 0.99)
            {
                found = view;
                break;
            }

            wrong.Add(view.Id);
        }

        foreach (var id in wrong)
        {
            try
            {
                Doc.Delete(id);
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                // A stray elevation stays; it is harmless.
            }
        }

        return found ?? throw new ToolException($"Revit made no elevation facing {side} on the marker; try again with direction {side}.");
    }

    /// <summary>Crops an elevation to the building (5' each side), from <paramref name="bottom"/> to <paramref name="top"/>.</summary>
    private void CropToBuilding(View view, BoundingBoxXYZ? box, double bottom, double top)
    {
        if (box is null)
        {
            return;
        }

        try
        {
            var crop = view.CropBox;
            if (crop is null)
            {
                return;
            }

            var inverse = crop.Transform.Inverse;
            var local = Corners(box, bottom, top).Select(p => inverse.OfPoint(p)).ToList();
            var minZ = Math.Min(crop.Min.Z, local.Min(p => p.Z) - 5.0);
            view.CropBoxActive = true;
            view.CropBox = new BoundingBoxXYZ
            {
                Min = new XYZ(local.Min(p => p.X) - 5.0, local.Min(p => p.Y), minZ),
                Max = new XYZ(local.Max(p => p.X) + 5.0, local.Max(p => p.Y), crop.Max.Z),
            };
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            Notes.Add($"'{view.Name}': not cropped to the building ({ex.Message.Trim()}).");
        }
    }

    /// <summary>Bottom (4' below the lowest level / building) and top (5' above the top level / building, or height above the ground level).</summary>
    private (double Bottom, double Top) VerticalRange(double? height)
    {
        var levels = ViewLookup.Levels(Doc);
        var box = ViewLookup.BuildingBox(Doc);
        var lowest = Math.Min(levels.Count > 0 ? levels[0].ProjectElevation : 0, box?.Min.Z ?? double.MaxValue);
        var highest = Math.Max(levels.Count > 0 ? levels[^1].ProjectElevation : 10, box?.Max.Z ?? double.MinValue);
        var bottom = lowest - 4.0;
        var ground = ViewLookup.GroundLevel(Doc)?.ProjectElevation ?? 0;
        var top = height is { } h && h > 1 ? ground + h : highest + 5.0;
        return (bottom, Math.Max(top, bottom + 5.0));
    }

    private static IEnumerable<XYZ> Corners(BoundingBoxXYZ box, double bottom, double top)
    {
        foreach (var x in new[] { box.Min.X, box.Max.X })
        {
            foreach (var y in new[] { box.Min.Y, box.Max.Y })
            {
                yield return new XYZ(x, y, bottom);
                yield return new XYZ(x, y, top);
            }
        }
    }

    private string NextSectionName()
    {
        var taken = ViewLookup.TakenNames(Doc, ViewType.Section);
        for (var c = 'A'; c <= 'Z'; c++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"SECTION {c}-{c}");
            if (!taken.Contains(name))
            {
                return name;
            }
        }

        return "SECTION";
    }

    private void Finish(View view, string kind, string name, int? scale, bool checkpoint = true)
    {
        ViewLookup.Rename(view, name);
        if (scale is { } ratio && view.ViewType is not (ViewType.Schedule or ViewType.DrawingSheet))
        {
            ViewSettings.SetScale(view, ratio, Notes);
        }

        Created.Add(view.Id);
        Made.Add(new MadeView(view, kind));
        if (checkpoint)
        {
            _scope.Checkpoint();
        }
    }

    private Level Level(ToolArguments item, string what) =>
        item.Has("level")
            ? ViewLookup.FindLevel(Doc, item.Node("level"), what + ".level")
            : ViewLookup.GroundLevel(Doc) ?? throw new ToolException("The model has no levels: create the levels first (setup_project or create_elements level).");

    private static IReadOnlyList<string>? SortFields(ToolArguments item)
    {
        if (!item.Has("sort_by"))
        {
            return null;
        }

        var node = item.Node("sort_by");
        return node is System.Text.Json.Nodes.JsonArray ? item.GetStringList("sort_by") : [item.GetString("sort_by")];
    }

    private static IReadOnlyList<string> DefaultFields(BuiltInCategory bic) => bic switch
    {
        BuiltInCategory.OST_Doors => ["Mark", "Type", "Width", "Height", "Count"],
        BuiltInCategory.OST_Windows => ["Mark", "Type", "Width", "Height", "Sill Height", "Count"],
        BuiltInCategory.OST_Rooms => ["Number", "Name", "Area", "Level"],
        BuiltInCategory.OST_Areas => ["Name", "Area", "Level"],
        BuiltInCategory.OST_Walls => ["Type", "Width", "Length", "Area", "Count"],
        BuiltInCategory.OST_Floors => ["Type", "Level", "Area", "Count"],
        _ => ["Family and Type", "Level", "Count"],
    };

    private static IReadOnlyList<string> DefaultSort(BuiltInCategory bic) => bic switch
    {
        BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows => ["Mark"],
        BuiltInCategory.OST_Rooms => ["Level", "Number"],
        BuiltInCategory.OST_Areas => ["Level", "Name"],
        _ => ["Type", "Family and Type"],
    };

    private static string DefaultScheduleName(Category category) => category.BuiltInCategory switch
    {
        BuiltInCategory.OST_Doors => "DOOR SCHEDULE",
        BuiltInCategory.OST_Windows => "WINDOW SCHEDULE",
        BuiltInCategory.OST_Rooms => "ROOM SCHEDULE",
        BuiltInCategory.OST_Areas => "AREA SCHEDULE",
        _ => category.Name.ToUpperInvariant() + " SCHEDULE",
    };
}
