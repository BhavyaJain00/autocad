using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>
/// Changes view properties (set_view_properties, and the views made by create_views / create_drawing_set): name, scale,
/// template, detail level, visual style, discipline, crop, plan view range and category visibility. Inside a write only.
/// </summary>
internal static class ViewSettings
{
    /// <summary>Detail level words.</summary>
    public static readonly string[] DetailLevels = ["coarse", "medium", "fine"];

    /// <summary>Visual style words.</summary>
    public static readonly string[] VisualStyles = ["wireframe", "hidden", "shaded", "shaded_edges", "consistent", "realistic", "realistic_edges"];

    /// <summary>Discipline words.</summary>
    public static readonly string[] Disciplines = ["architectural", "structural", "mechanical", "electrical", "plumbing", "coordination"];

    /// <summary>
    /// Applies the set_view_properties arguments to <paramref name="view"/>. What changed goes to <paramref name="changed"/>,
    /// what could not be changed (template control, view kind) to <paramref name="notes"/>.
    /// </summary>
    /// <exception cref="ToolException">A value is invalid for this view.</exception>
    public static void Apply(View view, ToolArguments args, List<string> changed, List<string> notes)
    {
        var doc = view.Document;
        if (args.Has("template"))
        {
            var template = ViewLookup.FindTemplate(doc, args.Node("template"));
            ApplyTemplate(view, template);
            changed.Add(template is null ? "template removed" : "template " + template.Name);
        }

        if (args.GetStringOrNull("name") is { } name)
        {
            var given = ViewLookup.Rename(view, name);
            changed.Add("name " + given);
        }

        if (args.Has("scale"))
        {
            var ratio = ViewText.ParseScale(args.Node("scale"), "scale");
            if (SetScale(view, ratio, notes))
            {
                changed.Add("scale " + ViewText.ScaleText(ratio));
            }
        }

        if (args.GetStringOrNull("detail_level") is { } detail)
        {
            var level = detail.ToLowerInvariant() switch
            {
                "coarse" => ViewDetailLevel.Coarse,
                "medium" => ViewDetailLevel.Medium,
                "fine" => ViewDetailLevel.Fine,
                _ => throw new ToolException("detail_level must be coarse, medium or fine."),
            };
            if (!view.CanModifyDetailLevel())
            {
                notes.Add("Detail level cannot be changed in this view (its view template controls it, or the view has none).");
            }
            else
            {
                Try(() => view.DetailLevel = level, "detail level", notes, () => changed.Add("detail level " + detail));
            }
        }

        if (args.GetStringOrNull("visual_style") is { } style)
        {
            var display = style.ToLowerInvariant() switch
            {
                "wireframe" => DisplayStyle.Wireframe,
                "hidden" or "hidden_line" => DisplayStyle.HLR,
                "shaded" => DisplayStyle.Shading,
                "shaded_edges" => DisplayStyle.ShadingWithEdges,
                "consistent" or "consistent_colors" => DisplayStyle.FlatColors,
                "realistic" => DisplayStyle.Realistic,
                "realistic_edges" => DisplayStyle.RealisticWithEdges,
                _ => throw new ToolException("visual_style must be one of " + string.Join(", ", VisualStyles) + "."),
            };
            if (!view.CanModifyDisplayStyle())
            {
                notes.Add("Visual style cannot be changed in this view (its view template controls it, or the view has none).");
            }
            else
            {
                Try(() => view.DisplayStyle = display, "visual style", notes, () => changed.Add("visual style " + style));
            }
        }

        if (args.GetStringOrNull("discipline") is { } discipline)
        {
            var value = discipline.ToLowerInvariant() switch
            {
                "architectural" => ViewDiscipline.Architectural,
                "structural" => ViewDiscipline.Structural,
                "mechanical" => ViewDiscipline.Mechanical,
                "electrical" => ViewDiscipline.Electrical,
                "plumbing" => ViewDiscipline.Plumbing,
                "coordination" => ViewDiscipline.Coordination,
                _ => throw new ToolException("discipline must be one of " + string.Join(", ", Disciplines) + "."),
            };
            if (!view.HasViewDiscipline() || !view.CanModifyViewDiscipline())
            {
                notes.Add("Discipline cannot be changed in this view (its view template controls it, or the view has none).");
            }
            else
            {
                Try(() => view.Discipline = value, "discipline", notes, () => changed.Add("discipline " + discipline));
            }
        }

        if (args.GetObjectOrNull("crop") is { } crop)
        {
            SetCrop(view, RevitUnits.ParsePoint(crop.Node("min"), "crop.min"), RevitUnits.ParsePoint(crop.Node("max"), "crop.max"));
            changed.Add("crop region");
        }

        if (args.Has("crop_active"))
        {
            var active = args.GetBool("crop_active");
            Try(() => view.CropBoxActive = active, "crop", notes, () => changed.Add(active ? "crop on" : "crop off"));
        }

        if (args.Has("crop_visible"))
        {
            var visible = args.GetBool("crop_visible");
            Try(() => view.CropBoxVisible = visible, "crop region visibility", notes, () => changed.Add(visible ? "crop region shown" : "crop region hidden"));
        }

        if (args.GetObjectOrNull("view_range") is { } range)
        {
            SetViewRange(view, range);
            changed.Add("view range");
        }

        if (args.Has("hide_categories"))
        {
            var count = SetCategoriesHidden(view, args.GetStringList("hide_categories"), hidden: true, notes);
            if (count > 0)
            {
                changed.Add($"{count} categories hidden");
            }
        }

        if (args.Has("show_categories"))
        {
            var count = SetCategoriesHidden(view, args.GetStringList("show_categories"), hidden: false, notes);
            if (count > 0)
            {
                changed.Add($"{count} categories shown");
            }
        }
    }

    /// <summary>Sets the view template (null removes it).</summary>
    /// <exception cref="ToolException">The template does not fit this view.</exception>
    public static void ApplyTemplate(View view, View? template)
    {
        if (template is null)
        {
            view.ViewTemplateId = ElementId.InvalidElementId;
            return;
        }

        if (!view.IsValidViewTemplate(template.Id))
        {
            throw new ToolException($"The view template '{template.Name}' cannot be used for '{view.Name}' ({ViewLookup.TypeLabel(view.ViewType)}). Pick a template made for this kind of view (list_views kind templates).");
        }

        try
        {
            view.ViewTemplateId = template.Id;
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            throw new ToolException($"Revit refused the template '{template.Name}' for '{view.Name}': {ex.Message}");
        }
    }

    /// <summary>
    /// Copies the view's template settings into the view and removes the template link, so categories, scale and view
    /// range can then be changed in this view alone (layout views, site plan).
    /// </summary>
    public static void DetachTemplate(View view)
    {
        if (view.ViewTemplateId == ElementId.InvalidElementId || view.Document.GetElement(view.ViewTemplateId) is not View template)
        {
            return;
        }

        view.ViewTemplateId = ElementId.InvalidElementId;
        try
        {
            view.ApplyViewTemplateParameters(template);
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            // The look of the template is a nicety; the view stays usable without it.
        }
    }

    /// <summary>Sets the scale; false (with a note) when Revit refuses (a view template controls it).</summary>
    public static bool SetScale(View view, int ratio, List<string> notes)
    {
        try
        {
            if (view.Scale != ratio)
            {
                view.Scale = ratio;
            }

            if (view.Scale != ratio)
            {
                // Revit ignored the set instead of throwing.
                notes.Add($"'{view.Name}': scale {ViewText.ScaleText(ratio)} not set (it stays {ViewText.ScaleText(view.Scale)}). Its view template may control the scale: remove the template (template \"none\") or change the template.");
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            notes.Add($"'{view.Name}': scale {ViewText.ScaleText(ratio)} not set ({ex.Message.Trim()}). Its view template may control the scale: remove the template (template \"none\") or change the template.");
            return false;
        }
    }

    /// <summary>
    /// Crops the view to the rectangle with corners <paramref name="min"/> / <paramref name="max"/> (model coordinates:
    /// x,y for plans; x,y,z for elevations and sections) and turns cropping on.
    /// </summary>
    /// <exception cref="ToolException">The view cannot be cropped or the rectangle is empty.</exception>
    public static void SetCrop(View view, XYZ min, XYZ max)
    {
        BoundingBoxXYZ? current;
        try
        {
            current = view.CropBox;
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            throw new ToolException($"'{view.Name}' cannot be cropped ({ex.Message.Trim()}).");
        }

        if (current is null)
        {
            // Revit returns null for views that do not support cropping (drafting views, legends, schedules ...).
            throw new ToolException($"'{view.Name}' ({ViewLookup.TypeLabel(view.ViewType)}) has no crop region.");
        }

        var inverse = current.Transform.Inverse;
        var corners = new[]
        {
            new XYZ(min.X, min.Y, min.Z), new XYZ(max.X, max.Y, max.Z), new XYZ(min.X, max.Y, min.Z), new XYZ(max.X, min.Y, max.Z),
            new XYZ(min.X, min.Y, max.Z), new XYZ(max.X, max.Y, min.Z),
        }.Select(p => inverse.OfPoint(p)).ToList();
        var lx = corners.Min(p => p.X);
        var hx = corners.Max(p => p.X);
        var ly = corners.Min(p => p.Y);
        var hy = corners.Max(p => p.Y);
        if (hx - lx < 0.1 || hy - ly < 0.1)
        {
            throw new ToolException(view is ViewPlan
                ? "crop: min and max must be opposite corners of a rectangle in plan (\"x,y\")."
                : "crop: in elevations and sections give 3D corners \"x,y,z\" (the rectangle must have a width and a height as seen in the view).");
        }

        try
        {
            view.CropBoxActive = true;
            view.CropBox = new BoundingBoxXYZ
            {
                Min = new XYZ(lx, ly, current.Min.Z),
                Max = new XYZ(hx, hy, current.Max.Z),
            };
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            throw new ToolException($"Revit refused the crop of '{view.Name}': {ex.Message.Trim()}");
        }
    }

    /// <summary>Sets the plan view range from {top, cut, bottom, depth} (offsets from the view's level).</summary>
    /// <exception cref="ToolException">Not a plan view, or the planes are out of order.</exception>
    public static void SetViewRange(View view, ToolArguments range)
    {
        if (view is not ViewPlan plan || plan.GenLevel is not { } level)
        {
            throw new ToolException($"view_range applies to plan views only; '{view.Name}' is a {ViewLookup.TypeLabel(view.ViewType)}.");
        }

        var viewRange = plan.GetViewRange();
        void Set(string key, PlanViewPlane plane, bool setLevel)
        {
            if (!range.Has(key))
            {
                return;
            }

            if (setLevel)
            {
                viewRange.SetLevelId(plane, level.Id);
            }

            viewRange.SetOffset(plane, RevitUnits.ParseLength(range.Node(key), "view_range." + key));
        }

        try
        {
            Set("top", PlanViewPlane.TopClipPlane, setLevel: true);
            Set("cut", PlanViewPlane.CutPlane, setLevel: false);
            Set("bottom", PlanViewPlane.BottomClipPlane, setLevel: true);
            Set("depth", PlanViewPlane.ViewDepthPlane, setLevel: true);
            var errors = plan.CheckPlanViewRangeValidity(viewRange).Cast<object>().Select(e => e.ToString() ?? string.Empty).ToList();
            if (errors.Count > 0)
            {
                throw new ToolException($"The view range is not valid ({string.Join(", ", errors)}): it needs top >= cut >= bottom >= depth (offsets from {level.Name}), e.g. top 7'6\", cut 4', bottom 0, depth 0 (a site plan: top 60', cut 50', bottom -5', depth -10').");
            }

            plan.SetViewRange(viewRange);
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            throw new ToolException($"Revit refused the view range of '{view.Name}': {ex.Message.Trim()} (is the view range controlled by its view template?)");
        }
    }

    /// <summary>The plan view range as offsets for results.</summary>
    public static JsonObject? DescribeViewRange(View view)
    {
        if (view is not ViewPlan plan)
        {
            return null;
        }

        try
        {
            var range = plan.GetViewRange();
            var result = new JsonObject();
            foreach (var (key, plane) in new[] { ("top", PlanViewPlane.TopClipPlane), ("cut", PlanViewPlane.CutPlane), ("bottom", PlanViewPlane.BottomClipPlane), ("depth", PlanViewPlane.ViewDepthPlane) })
            {
                var levelId = range.GetLevelId(plane);
                var levelName = view.Document.GetElement(levelId) is Level level ? level.Name : levelId == PlanViewRange.Unlimited ? "unlimited" : levelId == PlanViewRange.LevelAbove ? "level above" : levelId == PlanViewRange.LevelBelow ? "level below" : "associated level";
                result[key] = RevitUnits.FeetInchText(range.GetOffset(plane)) + " from " + levelName;
            }

            return result;
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            return null;
        }
    }

    /// <summary>Hides or shows categories given by words; returns how many changed. Problems go to <paramref name="notes"/>.</summary>
    public static int SetCategoriesHidden(View view, IEnumerable<string> words, bool hidden, List<string> notes)
    {
        var unknown = new List<string>();
        var categories = ViewLookup.FindCategories(view.Document, words, unknown);
        if (unknown.Count > 0)
        {
            notes.Add("Unknown categories (ignored): " + string.Join(", ", unknown) + ". Use words like " + ViewLookup.CategoryWords + ".");
        }

        return SetCategoriesHidden(view, categories, hidden, notes);
    }

    /// <summary>Hides or shows categories; returns how many changed. Problems go to <paramref name="notes"/>.</summary>
    public static int SetCategoriesHidden(View view, IEnumerable<Category> categories, bool hidden, List<string> notes)
    {
        var count = 0;
        var refused = new List<string>();
        var templateControlled = new List<string>();
        var (modelControlled, annotationControlled) = TemplateControlsVisibility(view);
        foreach (var category in categories)
        {
            try
            {
                if (category.CategoryType == CategoryType.Annotation ? annotationControlled : modelControlled)
                {
                    templateControlled.Add(category.Name);
                    continue;
                }

                if (!view.CanCategoryBeHidden(category.Id))
                {
                    refused.Add(category.Name);
                    continue;
                }

                if (view.GetCategoryHidden(category.Id) != hidden)
                {
                    view.SetCategoryHidden(category.Id, hidden);
                    if (view.GetCategoryHidden(category.Id) == hidden)
                    {
                        count++;
                    }
                    else
                    {
                        refused.Add(category.Name);
                    }
                }
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                refused.Add(category.Name);
            }
        }

        if (templateControlled.Count > 0)
        {
            notes.Add($"'{view.Name}': did not {(hidden ? "hide" : "show")} {string.Join(", ", templateControlled)}: its view template controls Visibility/Graphics. Remove the template (template \"none\") or change the template.");
        }

        if (refused.Count > 0)
        {
            notes.Add($"'{view.Name}': could not {(hidden ? "hide" : "show")} {string.Join(", ", refused)} (the view template controls visibility, or the category cannot be hidden in this view).");
        }

        return count;
    }

    // Whether the view's template controls V/G of model and of annotation categories (then the view's own settings
    // do not count).
    private static (bool Model, bool Annotation) TemplateControlsVisibility(View view)
    {
        if (view.IsTemplate || view.ViewTemplateId == ElementId.InvalidElementId || view.Document.GetElement(view.ViewTemplateId) is not View template)
        {
            return (false, false);
        }

        try
        {
            var notControlled = template.GetNonControlledTemplateParameterIds();
            var all = template.GetTemplateParameterIds();
            bool Controls(BuiltInParameter parameter)
            {
                var id = new ElementId(parameter);
                return all.Contains(id) && !notControlled.Contains(id);
            }

            return (Controls(BuiltInParameter.VIS_GRAPHICS_MODEL), Controls(BuiltInParameter.VIS_GRAPHICS_ANNOTATION));
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            return (false, false);
        }
    }

    /// <summary>The built-in categories by name that exist in this model.</summary>
    public static List<Category> Categories(Document doc, params string[] builtInNames)
    {
        var result = new List<Category>();
        foreach (var name in builtInNames)
        {
            if (Enum.TryParse<BuiltInCategory>(name, out var bic))
            {
                try
                {
                    if (Category.GetCategory(doc, bic) is { } category)
                    {
                        result.Add(category);
                    }
                }
                catch (Exception ex) when (ViewLookup.IsRevitError(ex))
                {
                    // Not in this model.
                }
            }
        }

        return result;
    }

    private static void Try(Action action, string what, List<string> notes, Action onSuccess)
    {
        try
        {
            action();
            onSuccess();
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            notes.Add($"{what} not changed: {ex.Message.Trim()}");
        }
    }
}
