using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>
/// set_presentation_style: visual style, edges, shadows, sun direction (lighting mode), background and surface colour
/// overrides (solid fill) of one view, as one undo step. What the Revit API cannot set is reported.
/// </summary>
internal static class PresentationStyler
{
    /// <summary>set_presentation_style.</summary>
    public static async Task<ToolResult> ApplyAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = Request.From(new ToolArguments(arguments));
        if (!request.HasChanges)
        {
            throw new ToolException("Nothing to change: give visual_style, edges, shadows, sun, background or colors.");
        }

        var result = await context.WriteAsync("Presentation style", scope => new Styler(scope.Document, request).Run(), cancellationToken).ConfigureAwait(false);
        context.Log(result.Message ?? string.Empty);
        return result;
    }

    private static Color ParseColor(string text, string what)
    {
        var t = text.Trim();
        if (t.Length == 7 && t[0] == '#' &&
            byte.TryParse(t.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(t.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(t.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return new Color(r, g, b);
        }

        throw new ToolException($"{what}: '{text}' is not a colour; write \"#RRGGBB\", e.g. \"#F2E6D0\".");
    }

    private sealed record ColorRequest(string? Category, IReadOnlyList<long> Ids, string Text, int? Transparency);

    private sealed record Request(
        JsonNode? View,
        string? VisualStyle,
        bool? Edges,
        bool? Shadows,
        (double Azimuth, double Altitude, string Label)? Sun,
        string? Background,
        IReadOnlyList<ColorRequest> Colors)
    {
        public bool HasChanges => VisualStyle is not null || Edges is not null || Shadows is not null || Sun is not null || Background is not null || Colors.Count > 0;

        public static Request From(ToolArguments args)
        {
            var style = args.GetStringOrNull("visual_style");
            if (style is not (null or "realistic" or "shaded" or "consistent_colors"))
            {
                throw new ToolException($"visual_style '{style}' is unknown: realistic, shaded or consistent_colors.");
            }

            var background = args.GetStringOrNull("background");
            if (background is not (null or "white" or "sky" or "gradient"))
            {
                throw new ToolException($"background '{background}' is unknown: white, sky or gradient.");
            }

            var colors = new List<ColorRequest>();
            if (args.Has("colors"))
            {
                var index = 0;
                foreach (var node in args.GetArray("colors"))
                {
                    var what = $"colors[{index++}]";
                    if (node is not JsonObject item)
                    {
                        throw new ToolException($"{what}: expected {{\"category\" or \"ids\", \"color\": \"#RRGGBB\"}}.");
                    }

                    var one = new ToolArguments(item);
                    var category = one.GetStringOrNull("category")?.Trim();
                    var ids = one.Has("ids") ? one.GetLongList("ids") : [];
                    if (string.IsNullOrEmpty(category) == (ids.Count == 0))
                    {
                        throw new ToolException($"{what}: give either category (e.g. \"Walls\") or ids, not both or neither.");
                    }

                    var text = one.GetStringOrNull("color") ?? throw new ToolException($"{what}: color \"#RRGGBB\" is missing.");
                    ParseColor(text, what);
                    int? transparency = one.Has("transparency") ? (int)Math.Clamp(one.GetLong("transparency"), 0, 100) : null;
                    colors.Add(new ColorRequest(category, ids, text, transparency));
                }
            }

            return new Request(
                args.Node("view"),
                style,
                args.Has("edges") ? args.GetBool("edges") : null,
                args.Has("shadows") ? args.GetBool("shadows") : null,
                ParseSun(args.Node("sun")),
                background,
                colors);
        }

        private static (double Azimuth, double Altitude, string Label)? ParseSun(JsonNode? node)
        {
            switch (node)
            {
                case null:
                    return null;
                case JsonValue value when value.TryGetValue<string>(out var text):
                    return text.Trim().ToLowerInvariant() switch
                    {
                        "morning" => (110, 30, "morning (from the east-south-east, 30 degrees up)"),
                        "afternoon" => (250, 35, "afternoon (from the west-south-west, 35 degrees up)"),
                        _ => throw new ToolException($"sun '{text}' is unknown: \"morning\", \"afternoon\" or {{\"azimuth\": degrees, \"altitude\": degrees}}."),
                    };
                case JsonObject sun:
                    var azimuth = Degrees(sun["azimuth"], "sun.azimuth", 0, 360);
                    var altitude = Degrees(sun["altitude"], "sun.altitude", 0, 90);
                    return (azimuth, altitude, string.Create(CultureInfo.InvariantCulture, $"azimuth {azimuth:0.#} degrees, altitude {altitude:0.#} degrees"));
                default:
                    throw new ToolException("sun: give \"morning\", \"afternoon\" or {\"azimuth\": degrees, \"altitude\": degrees}.");
            }
        }

        private static double Degrees(JsonNode? node, string what, double min, double max)
        {
            if (node is JsonValue value && value.TryGetValue<double>(out var degrees) && degrees >= min && degrees <= max)
            {
                return degrees;
            }

            throw new ToolException(string.Create(CultureInfo.InvariantCulture, $"{what} must be a number of degrees from {min} to {max}."));
        }
    }

    private sealed class Styler
    {
        private readonly Document _document;
        private readonly Request _request;
        private readonly List<string> _done = [];
        private readonly List<string> _notPossible = [];
        private readonly List<long> _modified = [];

        public Styler(Document document, Request request)
        {
            _document = document;
            _request = request;
        }

        public ToolResult Run()
        {
            var view = ServiceViews.Resolve(_document, _request.View);
            if (view is ViewSheet or ViewSchedule || view.ViewType is ViewType.Legend or ViewType.DraftingView or ViewType.Schedule or ViewType.DrawingSheet)
            {
                throw new ToolException($"{ServiceViews.Describe(view)} has no model to style; pass a 3D view, elevation, section or plan.");
            }

            if (view.ViewTemplateId != ElementId.InvalidElementId && _document.GetElement(view.ViewTemplateId) is View template)
            {
                _notPossible.Add($"View template \"{template.Name}\" controls some of this view's settings; Revit refuses those changes until the template is removed from the view (set_view_properties).");
            }

            _modified.Add(view.Id.Value);
            if (_request.VisualStyle is not null || _request.Edges is not null)
            {
                Try("visual style", () => SetStyle(view));
            }

            if (_request.Shadows is { } shadows)
            {
                Try("shadows", () => SetShadows(view, shadows));
            }

            if (_request.Sun is { } sun)
            {
                Try("sun", () => SetSun(view, sun.Azimuth, sun.Altitude, sun.Label));
            }

            if (_request.Background is { } background)
            {
                Try("background", () => SetBackground(view, background));
            }

            if (_request.Colors.Count > 0)
            {
                Try("colours", () => SetColors(view));
            }

            _notPossible.Add("Ambient shadows, exposure, render quality and photo-realistic rendering are not available through the Revit API (Graphic Display Options / Render in Revit).");
            var message = $"{ServiceViews.Describe(view)}: " + (_done.Count == 0 ? "nothing could be changed" : string.Join("; ", _done)) + ".";
            var data = new JsonObject
            {
                ["view"] = ServiceViews.Describe(view),
                ["viewId"] = RevitIds.Text(view.Id),
                ["done"] = new JsonArray([.. _done.Select(d => (JsonNode)d)]),
                ["notPossible"] = new JsonArray([.. _notPossible.Select(d => (JsonNode)d)]),
            };
            return ToolResult.Ok(message, data) with { ModifiedIds = [.. _modified.Distinct()] };
        }

        private void SetStyle(View view)
        {
            var current = view.DisplayStyle;
            var style = _request.VisualStyle switch
            {
                "realistic" => DisplayStyle.Realistic,
                "shaded" => DisplayStyle.Shading,
                "consistent_colors" => DisplayStyle.FlatColors,
                _ => current switch
                {
                    DisplayStyle.RealisticWithEdges => DisplayStyle.Realistic,
                    DisplayStyle.ShadingWithEdges => DisplayStyle.Shading,
                    _ => current,
                },
            };
            var edges = _request.Edges ?? (current is DisplayStyle.RealisticWithEdges or DisplayStyle.ShadingWithEdges);
            if (edges)
            {
                style = style switch
                {
                    DisplayStyle.Realistic => DisplayStyle.RealisticWithEdges,
                    DisplayStyle.Shading => DisplayStyle.ShadingWithEdges,
                    _ => style,
                };
            }

            if (style == DisplayStyle.FlatColors && _request.Edges == false)
            {
                _notPossible.Add("Consistent colours always show edges in Revit; edges were left on.");
            }

            if (style is DisplayStyle.HLR or DisplayStyle.Wireframe && _request.Edges is not null && _request.VisualStyle is null)
            {
                _notPossible.Add($"The view is {current}; edges apply to realistic and shaded styles only (give visual_style).");
                return;
            }

            view.DisplayStyle = style;
            _done.Add($"visual style {Label(style)}");
        }

        private void SetShadows(View view, bool on)
        {
            if (view.get_Parameter(BuiltInParameter.GRAPHIC_DISPLAY_OPTIONS_SHADOWS) is { IsReadOnly: false, StorageType: StorageType.Integer } parameter)
            {
                parameter.Set(on ? 1 : 0);
                _done.Add(on ? "shadows on" : "shadows off");
            }
            else
            {
                _notPossible.Add($"Shadows could not be switched {(on ? "on" : "off")} through the API in this view; turn them {(on ? "on" : "off")} in the View Control Bar (Shadows).");
            }
        }

        private void SetSun(View view, double azimuth, double altitude, string label)
        {
            var sun = view.SunAndShadowSettings;
            if (sun is null)
            {
                _notPossible.Add("This view has no sun settings (sun is used in 3D views, elevations, sections and plans with shadows).");
                return;
            }

            sun.SunAndShadowType = SunAndShadowType.Lighting;
            sun.RelativeToView = false;
            sun.Azimuth = azimuth * Math.PI / 180;
            sun.Altitude = altitude * Math.PI / 180;
            _modified.Add(sun.Id.Value);
            _done.Add("sun " + label + (_request.Shadows == true ? string.Empty : " (it shows with shadows on)"));
        }

        private void SetBackground(View view, string background)
        {
            if (view is not (View3D or ViewSection))
            {
                _notPossible.Add($"Background '{background}': Revit sets backgrounds of 3D views, elevations and sections only, not of {ServiceViews.TypeLabel(view.ViewType).ToLowerInvariant()}s.");
                return;
            }

            var setting = background switch
            {
                "sky" => ViewDisplayBackground.CreateSky(),
                "gradient" => ViewDisplayBackground.CreateGradient(new Color(158, 196, 232), new Color(240, 240, 240), new Color(176, 168, 150)),
                _ => ViewDisplayBackground.CreateGradient(new Color(255, 255, 255), new Color(255, 255, 255), new Color(255, 255, 255)),
            };
            view.SetBackground(setting);
            _done.Add($"{background} background");
        }

        private void SetColors(View view)
        {
            // View overrides take drafting patterns only ("Fill pattern must be a drafting pattern").
            var solid = FillPatternElement.GetFillPatternElementByName(_document, FillPatternTarget.Drafting, "<Solid fill>")
                ?? new FilteredElementCollector(_document).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                    .FirstOrDefault(p => p.GetFillPattern() is { IsSolidFill: true, Target: FillPatternTarget.Drafting });
            if (solid is null)
            {
                _notPossible.Add("The model has no solid fill pattern, so surface colours could not be set.");
                return;
            }

            var categories = _document.Settings.Categories.Cast<Category>().ToList();
            var applied = new List<string>();
            foreach (var request in _request.Colors)
            {
                var color = ParseColor(request.Text, "color");
                var settings = new OverrideGraphicSettings()
                    .SetSurfaceForegroundPatternId(solid.Id)
                    .SetSurfaceForegroundPatternColor(color)
                    .SetCutForegroundPatternId(solid.Id)
                    .SetCutForegroundPatternColor(color);
                if (request.Transparency is { } transparency)
                {
                    settings.SetSurfaceTransparency(transparency);
                }

                var shade = request.Text.ToUpperInvariant() + (request.Transparency is { } t && t > 0 ? $" {t}% transparent" : string.Empty);
                if (request.Category is { } name)
                {
                    var category = FindCategory(categories, name);
                    if (category is null)
                    {
                        _notPossible.Add($"No category '{name}' (e.g. Walls, Floors, Roofs, Doors, Windows, Railings, Planting, Furniture).");
                        continue;
                    }

                    if (!view.IsCategoryOverridable(category.Id))
                    {
                        _notPossible.Add($"Category {category.Name} cannot be overridden in this view.");
                        continue;
                    }

                    try
                    {
                        view.SetCategoryOverrides(category.Id, settings);
                        applied.Add($"{category.Name} {shade}");
                    }
                    catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
                    {
                        _notPossible.Add($"{category.Name}: {ex.Message}");
                    }
                }
                else
                {
                    var count = 0;
                    foreach (var value in request.Ids)
                    {
                        var id = new ElementId(value);
                        if (_document.GetElement(id) is null)
                        {
                            _notPossible.Add($"Element {value} does not exist.");
                            continue;
                        }

                        try
                        {
                            view.SetElementOverrides(id, settings);
                            count++;
                        }
                        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
                        {
                            _notPossible.Add($"Element {value}: {ex.Message}");
                        }
                    }

                    if (count > 0)
                    {
                        applied.Add(string.Create(CultureInfo.InvariantCulture, $"{count} element{(count == 1 ? string.Empty : "s")} {shade}"));
                    }
                }
            }

            if (applied.Count > 0)
            {
                _done.Add("colours: " + string.Join(", ", applied));
            }
        }

        private static Category? FindCategory(List<Category> categories, string name)
        {
            var text = name.Trim();
            if (text.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) && Enum.TryParse<BuiltInCategory>(text, true, out var builtIn))
            {
                return categories.FirstOrDefault(c => c.BuiltInCategory == builtIn);
            }

            var key = Accuracy.ModelSnapshotReader.NameKey(text);
            return categories.FirstOrDefault(c => string.Equals(c.Name, text, StringComparison.OrdinalIgnoreCase))
                ?? categories.FirstOrDefault(c => Accuracy.ModelSnapshotReader.NameKey(c.Name) == key)
                ?? categories.FirstOrDefault(c => key.Length > 3 && Accuracy.ModelSnapshotReader.NameKey(c.Name) == key.TrimEnd('s'))
                ?? categories.FirstOrDefault(c => key.Length > 3 && Accuracy.ModelSnapshotReader.NameKey(c.Name) == key + "s");
        }

        private static string Label(DisplayStyle style) => style switch
        {
            DisplayStyle.Realistic => "realistic",
            DisplayStyle.RealisticWithEdges => "realistic with edges",
            DisplayStyle.Shading => "shaded",
            DisplayStyle.ShadingWithEdges => "shaded with edges",
            DisplayStyle.FlatColors => "consistent colours",
            _ => style.ToString(),
        };

        private void Try(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                _notPossible.Add($"The {what} could not be set: {ex.Message}");
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                _notPossible.Add($"The {what} could not be set: {ex.Message}");
            }
        }
    }
}
