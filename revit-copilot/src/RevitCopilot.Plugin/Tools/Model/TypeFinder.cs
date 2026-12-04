using System.Globalization;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;
using StairsType = Autodesk.Revit.DB.Architecture.StairsType;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>A size parameter of a family type: a built-in parameter or a parameter name ("b", "Width").</summary>
/// <param name="Id">Built-in parameter, or null.</param>
/// <param name="Name">Parameter name, or null.</param>
internal readonly record struct ParamRef(BuiltInParameter? Id, string? Name)
{
    /// <summary>The parameter on <paramref name="element"/>, or null.</summary>
    public Parameter? On(Element element)
    {
        var parameter = Id is { } id ? element.get_Parameter(id) : element.LookupParameter(Name ?? string.Empty);
        return parameter is { StorageType: StorageType.Double } ? parameter : null;
    }
}

/// <summary>How one family category is sized (doors and windows by width x height, columns and beams by b x h).</summary>
/// <param name="Label">"door", "window", "column", "beam".</param>
/// <param name="Categories">Categories searched, preferred first.</param>
/// <param name="Width">Width parameters, preferred first.</param>
/// <param name="Height">Height (or depth) parameters, preferred first.</param>
/// <param name="HeightField">The item field holding the second size ("height" or "depth").</param>
/// <param name="LoadHint">A family to suggest to load_family when none is loaded.</param>
internal sealed record SymbolKind(string Label, BuiltInCategory[] Categories, ParamRef[] Width, ParamRef[] Height, string HeightField, string LoadHint)
{
    /// <summary>Doors.</summary>
    public static SymbolKind Door { get; } = new(
        "door",
        [BuiltInCategory.OST_Doors],
        [new(BuiltInParameter.DOOR_WIDTH, null), new(BuiltInParameter.FAMILY_WIDTH_PARAM, null), new(null, "Width")],
        [new(BuiltInParameter.DOOR_HEIGHT, null), new(BuiltInParameter.FAMILY_HEIGHT_PARAM, null), new(null, "Height")],
        "height",
        "Single-Flush");

    /// <summary>Windows.</summary>
    public static SymbolKind Window { get; } = new(
        "window",
        [BuiltInCategory.OST_Windows],
        [new(BuiltInParameter.WINDOW_WIDTH, null), new(BuiltInParameter.FAMILY_WIDTH_PARAM, null), new(null, "Width")],
        [new(BuiltInParameter.WINDOW_HEIGHT, null), new(BuiltInParameter.FAMILY_HEIGHT_PARAM, null), new(null, "Height")],
        "height",
        "Fixed");

    /// <summary>Columns, structural first (or architectural first when <paramref name="structural"/> is false).</summary>
    public static SymbolKind Column(bool? structural) => new(
        "column",
        structural == false
            ? [BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns]
            : [BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns],
        [new(null, "b"), new(null, "Width"), new(BuiltInParameter.FAMILY_WIDTH_PARAM, null)],
        [new(null, "h"), new(null, "Depth"), new(BuiltInParameter.FAMILY_HEIGHT_PARAM, null)],
        "depth",
        "Concrete-Rectangular-Column");

    /// <summary>Structural framing (beams).</summary>
    public static SymbolKind Beam { get; } = new(
        "beam",
        [BuiltInCategory.OST_StructuralFraming],
        [new(null, "b"), new(null, "Width")],
        [new(null, "h"), new(null, "Depth"), new(null, "Height")],
        "depth",
        "Concrete-Rectangular Beam");
}

/// <summary>A family type picked for an item, and sizes to set on the instance (families whose size is per instance).</summary>
/// <param name="Symbol">The type.</param>
/// <param name="InstanceWidth">Width to set on the placed instance, or null.</param>
/// <param name="InstanceHeight">Height / depth to set on the placed instance, or null.</param>
internal sealed record SymbolChoice(FamilySymbol Symbol, double? InstanceWidth, double? InstanceHeight);

/// <summary>
/// Finds element types by name or id, and finds or creates types of a given size: Basic wall, floor and roof types of
/// a thickness (one core layer), door / window types of width x height, column / beam types of b x h, text types of a
/// size. Every type it creates is reported as a note. API context only, inside the write.
/// </summary>
internal static class TypeFinder
{
    private static readonly string[] BrickMaterials = ["Masonry - Brick", "Brick, Common", "Brick"];
    private static readonly string[] ConcreteMaterials = ["Concrete - Cast-in-Place Concrete", "Concrete, Cast-in-Place gray", "Concrete"];

    /// <summary>Comparison key of a name: trimmed, lower case, straight quotes, single spaces, "a : b" = "a: b".</summary>
    public static string Key(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var t = text.Trim().ToLowerInvariant().Replace('″', '"').Replace('′', '\'').Replace('“', '"').Replace('”', '"').Replace('’', '\'');
        while (t.Contains("  ", StringComparison.Ordinal))
        {
            t = t.Replace("  ", " ", StringComparison.Ordinal);
        }

        return t.Replace(" :", ":", StringComparison.Ordinal).Replace(": ", ":", StringComparison.Ordinal);
    }

    /// <summary>"Family: Type" for family types, else the type name.</summary>
    public static string Display(ElementType type) =>
        string.IsNullOrWhiteSpace(type.FamilyName) ? type.Name : $"{type.FamilyName}: {type.Name}";

    /// <summary>Inches as type-name text: 9 -> 9", 4.5 -> 4 1/2", 0.09375 -> 3/32".</summary>
    public static string InchText(double feet)
    {
        var sixtyFourths = (long)Math.Round(Math.Abs(feet) * 12.0 * 64.0, MidpointRounding.AwayFromZero);
        var whole = sixtyFourths / 64;
        long numerator = sixtyFourths % 64;
        long denominator = 64;
        while (numerator > 0 && numerator % 2 == 0)
        {
            numerator /= 2;
            denominator /= 2;
        }

        var text = numerator == 0
            ? whole.ToString(CultureInfo.InvariantCulture)
            : (whole > 0 ? whole.ToString(CultureInfo.InvariantCulture) + " " : string.Empty) + $"{numerator}/{denominator}";
        return text + "\"";
    }

    /// <summary>All elements of class <typeparamref name="T"/>.</summary>
    public static List<T> Collect<T>(Document doc)
        where T : Element =>
        [.. new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>()];

    /// <summary>
    /// The type named (or with the id) in the item's <paramref name="field"/>, of class <typeparamref name="T"/>:
    /// "Family: Type" or the type name, case-insensitive. The error lists available names.
    /// </summary>
    public static T Find<T>(Document doc, ItemArgs item, string field, string what, Func<T, bool>? filter = null)
        where T : ElementType
    {
        var node = item.Node(field);
        var all = Collect<T>(doc).Where(t => filter?.Invoke(t) ?? true).ToList();
        if (RevitIds.TryParse(node, out var id) && doc.GetElement(id) is T byId && all.Any(t => t.Id == byId.Id))
        {
            return byId;
        }

        var text = CopilotJson.TryGetString(node)?.Trim() ?? node?.ToJsonString() ?? string.Empty;
        var key = Key(text);
        var exact = all.Where(t => Key(Display(t)) == key).ToList();
        if (exact.Count > 0)
        {
            return exact[0];
        }

        var byName = all.Where(t => Key(t.Name) == key).ToList();
        if (byName.Count == 1)
        {
            return byName[0];
        }

        if (byName.Count > 1)
        {
            throw item.FieldError(field, $"'{text}' matches several {what}s: {string.Join(", ", byName.Select(Display))}. Write \"Family: Type\".");
        }

        throw item.FieldError(field, $"no {what} '{text}'. Available: {List(all.Select(Display))}. Or call list_types.");
    }

    /// <summary>"a, b, c (+12 more)" for error messages.</summary>
    public static string List(IEnumerable<string> names, int max = 12)
    {
        var all = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        if (all.Count == 0)
        {
            return "none";
        }

        var text = string.Join(", ", all.Take(max));
        return all.Count > max ? text + string.Create(CultureInfo.InvariantCulture, $" (+{all.Count - max} more)") : text;
    }

    /// <summary>The wall type: family_type, else a Basic type of the thickness (created as e.g. 'Brick - 9"'), else the default.</summary>
    public static WallType Wall(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var thickness = item.Length("thickness");
        if (item.Has("family_type"))
        {
            var named = Find<WallType>(doc, item, "family_type", "wall type");
            WarnThickness(session, named, named.Width, thickness);
            return named;
        }

        var basic = Collect<WallType>(doc).Where(w => w.Kind == WallKind.Basic).ToList();
        var fallback = doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.WallType)) as WallType;
        if (thickness is not { } width)
        {
            // The default type follows the last wall the user placed; a curtain or stacked default would make every
            // wall a curtain wall (no doors / windows), so only a Basic default is used.
            if (fallback is { Kind: WallKind.Basic })
            {
                return fallback;
            }

            if (basic.FirstOrDefault() is { } first)
            {
                if (fallback is not null)
                {
                    session.Note($"the default wall type '{Display(fallback)}' is a {fallback.Kind} wall, so the basic wall type '{Display(first)}' was used. Give family_type or thickness to choose.");
                }

                return first;
            }

            return fallback
                ?? throw item.Error("this model has no wall types. Load a project template with wall types (Default_I_ENU).");
        }

        return Layered(session, item, width, basic, w => w.Width, $"Brick - {InchText(width)}", fallback?.Kind == WallKind.Basic ? fallback : null, BrickMaterials, "wall");
    }

    /// <summary>The floor type: family_type, else a floor type of the thickness (created as e.g. 'RCC Slab - 5"'), else the default.</summary>
    public static FloorType Floor(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var thickness = item.Length("thickness");
        if (item.Has("family_type"))
        {
            var named = Find<FloorType>(doc, item, "family_type", "floor type");
            WarnThickness(session, named, Width(named), thickness);
            return named;
        }

        var layered = Collect<FloorType>(doc).Where(f => !f.IsFoundationSlab && f.GetCompoundStructure() is not null).ToList();
        var fallback = doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.FloorType)) as FloorType
            ?? doc.GetElement(Autodesk.Revit.DB.Floor.GetDefaultFloorType(doc, false)) as FloorType;
        if (thickness is not { } width)
        {
            return fallback
                ?? layered.FirstOrDefault()
                ?? throw item.Error("this model has no floor types. Load a project template with floor types.");
        }

        return Layered(session, item, width, layered, Width, $"RCC Slab - {InchText(width)}", layered.FirstOrDefault(t => fallback is not null && t.Id == fallback.Id), ConcreteMaterials, "floor");
    }

    /// <summary>The roof type: family_type, else a roof type of the thickness (created as e.g. 'RCC Roof - 5"'), else the default.</summary>
    public static RoofType Roof(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var thickness = item.Length("thickness");
        if (item.Has("family_type"))
        {
            var named = Find<RoofType>(doc, item, "family_type", "roof type");
            WarnThickness(session, named, Width(named), thickness);
            return named;
        }

        var layered = Collect<RoofType>(doc).Where(r => r.GetCompoundStructure() is not null).ToList();
        var fallback = doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.RoofType)) as RoofType;
        if (thickness is not { } width)
        {
            // A default without layers (e.g. Sloped Glazing) is skipped for a layered roof type.
            if (fallback is not null && fallback.GetCompoundStructure() is not null)
            {
                return fallback;
            }

            if (layered.FirstOrDefault() is { } first)
            {
                if (fallback is not null)
                {
                    session.Note($"the default roof type '{Display(fallback)}' has no layers (e.g. sloped glazing), so the roof type '{Display(first)}' was used. Give family_type or thickness to choose.");
                }

                return first;
            }

            return fallback
                ?? throw item.Error("this model has no roof types. Load a project template with roof types.");
        }

        return Layered(session, item, width, layered, Width, $"RCC Roof - {InchText(width)}", layered.FirstOrDefault(t => fallback is not null && t.Id == fallback.Id), ConcreteMaterials, "roof");
    }

    /// <summary>The ceiling type: family_type, else the default ceiling type.</summary>
    public static CeilingType Ceiling(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        if (item.Has("family_type"))
        {
            return Find<CeilingType>(doc, item, "family_type", "ceiling type");
        }

        return doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.CeilingType)) as CeilingType
            ?? Collect<CeilingType>(doc).FirstOrDefault()
            ?? throw item.Error("this model has no ceiling types. Load a project template with ceiling types.");
    }

    /// <summary>The stairs type named in family_type, or null (the stairs edit scope's default type).</summary>
    public static StairsType? Stairs(ModelSession session, ItemArgs item)
    {
        if (!item.Has("family_type"))
        {
            return null;
        }

        var types = new FilteredElementCollector(session.Doc)
            .OfCategory(BuiltInCategory.OST_Stairs)
            .WhereElementIsElementType()
            .OfType<StairsType>()
            .ToList();
        var node = item.Node("family_type");
        if (RevitIds.TryParse(node, out var id) && types.FirstOrDefault(t => t.Id == id) is { } byId)
        {
            return byId;
        }

        var key = Key(item.RequireText("family_type"));
        return types.FirstOrDefault(t => Key(Display(t)) == key)
            ?? types.FirstOrDefault(t => Key(t.Name) == key)
            ?? throw item.FieldError("family_type", $"no stair type '{item.Text("family_type")}'. Available: {List(types.Select(Display))}.");
    }

    /// <summary>The text type: family_type, else one of the paper size (created from the default when missing), else the default.</summary>
    public static TextNoteType Text(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        if (item.Has("family_type"))
        {
            return Find<TextNoteType>(doc, item, "family_type", "text type");
        }

        var all = Collect<TextNoteType>(doc);
        var fallback = doc.GetElement(doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType)) as TextNoteType
            ?? all.FirstOrDefault()
            ?? throw item.Error("this model has no text types.");
        if (item.Length("size") is not { } size)
        {
            return fallback;
        }

        var match = all
            .Where(t => ModelSession.Read(t, BuiltInParameter.TEXT_SIZE) is { } s && Math.Abs(s - size) < ModelSession.Tolerance / 8)
            .OrderBy(t => t.Id == fallback.Id ? 0 : 1)
            .FirstOrDefault();
        if (match is not null)
        {
            return match;
        }

        var font = fallback.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString();
        var name = UniqueName(all.Select(t => t.Name), $"{InchText(size)} {(string.IsNullOrWhiteSpace(font) ? "Text" : font.Trim())}");
        var copy = (TextNoteType)fallback.Duplicate(name);
        if (!ModelSession.TrySet(copy, BuiltInParameter.TEXT_SIZE, size))
        {
            throw item.FieldError("size", $"could not set the text size of the new type '{name}'. Give family_type (an existing text type) instead.");
        }

        session.Note($"text type '{name}' ({InchText(size)} paper size) was created.");
        return copy;
    }

    /// <summary>Sets the sizes a <see cref="SymbolChoice"/> leaves to the instance (families sized per instance).</summary>
    /// <exception cref="ToolException">The instance has no writable size parameter.</exception>
    public static void SizeInstance(ItemArgs item, FamilyInstance instance, SymbolKind kind, SymbolChoice choice)
    {
        Set(kind.Width, choice.InstanceWidth, "width");
        Set(kind.Height, choice.InstanceHeight, kind.HeightField);

        void Set(ParamRef[] refs, double? value, string field)
        {
            if (value is not { } size)
            {
                return;
            }

            var parameter = SizeParameter(instance, refs);
            if (parameter is null || parameter.IsReadOnly || !parameter.Set(size))
            {
                throw item.FieldError(field, $"family '{instance.Symbol.FamilyName}' has no writable {field} parameter, so this size cannot be made. Give family_type of another family (list_types), or leave the size out.");
            }
        }
    }

    /// <summary>Activates a family type (needed before placing it) and regenerates.</summary>
    public static void Activate(Document doc, FamilySymbol symbol)
    {
        if (!symbol.IsActive)
        {
            symbol.Activate();
            doc.Regenerate();
        }
    }

    /// <summary>The first size parameter of <paramref name="element"/> among <paramref name="refs"/>, or null.</summary>
    public static Parameter? SizeParameter(Element element, IEnumerable<ParamRef> refs) =>
        refs.Select(r => r.On(element)).FirstOrDefault(p => p is not null);

    /// <summary>The size value of <paramref name="element"/> (feet), or null.</summary>
    public static double? Size(Element element, IEnumerable<ParamRef> refs) =>
        SizeParameter(element, refs) is { HasValue: true } p ? p.AsDouble() : null;

    /// <summary>
    /// The door / window / column / beam type for an item: family_type ("Family: Type", a type name, a family name or an
    /// id) and/or the size (width + height or depth). A missing size is created by duplicating a type of the family and
    /// setting its size parameters (noted). Families sized per instance get the size on the instance instead.
    /// </summary>
    public static SymbolChoice Symbol(ModelSession session, ItemArgs item, SymbolKind kind)
    {
        var doc = session.Doc;
        var all = Symbols(doc, kind.Categories);
        var width = item.Length("width");
        var height = item.Length(kind.HeightField);
        FamilySymbol? named = null;
        Family? family = null;
        if (item.Has("family_type"))
        {
            (named, family) = SymbolOrFamily(doc, item, all, kind);
        }

        if (width is null && height is null)
        {
            var chosen = named
                ?? (family is not null ? all.FirstOrDefault(s => s.Family.Id == family.Id) : null)
                ?? DefaultSymbol(doc, all, kind)
                ?? throw NotLoaded(item, kind);
            return new SymbolChoice(chosen, null, null);
        }

        if (named is not null && Matches(named, kind, width, height))
        {
            return new SymbolChoice(named, null, null);
        }

        family ??= named?.Family;
        var preferredFamily = family ?? DefaultSymbol(doc, all, kind)?.Family;
        var pool = family is not null
            ? all.Where(s => s.Family.Id == family.Id).ToList()
            : [.. all.OrderBy(s => preferredFamily is not null && s.Family.Id == preferredFamily.Id ? 0 : 1)];
        if (pool.FirstOrDefault(s => Matches(s, kind, width, height)) is { } match)
        {
            return new SymbolChoice(match, null, null);
        }

        var baseSymbol = named
            ?? (preferredFamily is not null ? all.FirstOrDefault(s => s.Family.Id == preferredFamily.Id) : null)
            ?? throw NotLoaded(item, kind);
        var widthParameter = width is null ? null : SizeParameter(baseSymbol, kind.Width);
        var heightParameter = height is null ? null : SizeParameter(baseSymbol, kind.Height);

        // Each size goes where the family keeps it: a type parameter (match or duplicate a type of that size) or, when
        // the type has none, the placed instance. The instance cannot set a type parameter.
        var instanceWidth = widthParameter is null ? width : null;
        var instanceHeight = heightParameter is null ? height : null;
        if (instanceWidth is not null || instanceHeight is not null)
        {
            var which = instanceWidth is not null && instanceHeight is not null ? "size" : instanceWidth is not null ? "width" : kind.HeightField;
            session.Note($"family '{baseSymbol.FamilyName}' has no type {which} parameter; the {which} is set on the {kind.Label} itself.");
        }

        if (widthParameter is null && heightParameter is null)
        {
            return new SymbolChoice(baseSymbol, instanceWidth, instanceHeight);
        }

        if (widthParameter is { IsReadOnly: true } || heightParameter is { IsReadOnly: true })
        {
            throw item.Error($"family '{baseSymbol.FamilyName}' computes its size by formula, so no new size can be made. Give family_type of an existing size (list_types), or another family.");
        }

        var typeWidth = widthParameter is null ? null : width;
        var typeHeight = heightParameter is null ? null : height;
        var familyMatch = all.Where(s => s.Family.Id == baseSymbol.Family.Id)
            .OrderBy(s => s.Id == baseSymbol.Id ? 0 : 1)
            .FirstOrDefault(s => Matches(s, kind, typeWidth, typeHeight));
        if (familyMatch is not null)
        {
            return new SymbolChoice(familyMatch, instanceWidth, instanceHeight);
        }

        var newWidth = width ?? Size(baseSymbol, kind.Width) ?? 0;
        var newHeight = height ?? Size(baseSymbol, kind.Height) ?? 0;
        var siblings = all.Where(s => s.Family.Id == baseSymbol.Family.Id).Select(s => s.Name);
        var typeName = typeWidth is not null && typeHeight is not null
            ? $"{InchText(newWidth)} x {InchText(newHeight)}"
            : typeWidth is not null ? $"{InchText(newWidth)} wide" : $"{InchText(newHeight)} {kind.HeightField}";
        var name = UniqueName(siblings, typeName);
        var copy = (FamilySymbol)baseSymbol.Duplicate(name);
        if (typeWidth is { } w && SizeParameter(copy, kind.Width) is { } wp)
        {
            wp.Set(w);
        }

        if (typeHeight is { } h && SizeParameter(copy, kind.Height) is { } hp)
        {
            hp.Set(h);
        }

        session.Note($"{kind.Label} type '{Display(copy)}' ({RevitUnits.FeetInchText(newWidth)} x {RevitUnits.FeetInchText(newHeight)}) was created.");
        return new SymbolChoice(copy, instanceWidth, instanceHeight);
    }

    /// <summary>
    /// Any loaded family type (furniture, plumbing fixtures, lights ...): "Family: Type", a type name, a family name (its
    /// first type) or an id. Not loaded -> an error telling the AI to call load_family first.
    /// </summary>
    public static FamilySymbol Component(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var all = Collect<FamilySymbol>(doc);
        var node = item.Node("family_type");
        if (RevitIds.TryParse(node, out var id) && doc.GetElement(id) is FamilySymbol byId)
        {
            return byId;
        }

        var text = item.RequireText("family_type");
        var key = Key(text);
        var found = all.FirstOrDefault(s => Key(Display(s)) == key);
        if (found is not null)
        {
            return found;
        }

        var byName = all.Where(s => Key(s.Name) == key).ToList();
        if (byName.Count == 1)
        {
            return byName[0];
        }

        if (byName.Count > 1)
        {
            throw item.FieldError("family_type", $"'{text}' matches several types: {List(byName.Select(Display))}. Write \"Family: Type\".");
        }

        var family = all.Where(s => Key(s.FamilyName) == key).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (family is not null)
        {
            return family;
        }

        var words = key.Split([' ', ':', '-', '_'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToList();
        var similar = all.Where(s => words.Any(w => Key(Display(s)).Contains(w, StringComparison.Ordinal))).Select(Display);
        throw item.FieldError(
            "family_type",
            $"'{text}' is not loaded in this model. Call load_family {{\"search\":\"{text.Split(':')[0].Trim()}\"}} first, then send this call again. Loaded types like it: {List(similar, 10)}.");
    }

    /// <summary>Unique name: <paramref name="name"/>, else "name (2)", "name (3)" ...</summary>
    public static string UniqueName(IEnumerable<string> existing, string name)
    {
        var taken = new HashSet<string>(existing.Select(Key));
        if (!taken.Contains(Key(name)))
        {
            return name;
        }

        for (var i = 2; ; i++)
        {
            var candidate = string.Create(CultureInfo.InvariantCulture, $"{name} ({i})");
            if (!taken.Contains(Key(candidate)))
            {
                return candidate;
            }
        }
    }

    /// <summary>Total thickness of a layered type (0 when it has no compound structure).</summary>
    public static double Width(HostObjAttributes type) =>
        type is WallType wall ? wall.Width : type.GetCompoundStructure()?.GetWidth() ?? 0;

    private static T Layered<T>(
        ModelSession session,
        ItemArgs item,
        double thickness,
        List<T> candidates,
        Func<T, double> width,
        string name,
        T? preferredBase,
        string[] materialHints,
        string label)
        where T : HostObjAttributes
    {
        var matches = candidates.Where(t => Math.Abs(width(t) - thickness) < ModelSession.Tolerance).ToList();
        if (matches.Count > 0)
        {
            return matches
                .OrderBy(t => Key(t.Name) == Key(name) ? 0 : 1)
                .ThenBy(t => t.GetCompoundStructure()?.LayerCount ?? 99)
                .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .First();
        }

        var baseType = preferredBase
            ?? candidates.FirstOrDefault()
            ?? throw item.Error($"this model has no {label} type to copy for thickness {InchText(thickness)}. Give family_type, or call list_types.");
        var unique = UniqueName(Collect<T>(session.Doc).Select(t => t.Name), name);
        var copy = (T)baseType.Duplicate(unique);
        var material = FindMaterial(session.Doc, materialHints) ?? FirstMaterial(baseType);
        var structure = CompoundStructure.CreateSingleLayerCompoundStructure(MaterialFunctionAssignment.Structure, thickness, material?.Id ?? ElementId.InvalidElementId);
        copy.SetCompoundStructure(structure);
        session.Note($"{label} type '{unique}' was created: one {InchText(thickness)} core layer{(material is null ? string.Empty : " of " + material.Name)}.");
        return copy;
    }

    private static void WarnThickness(ModelSession session, ElementType type, double width, double? thickness)
    {
        if (thickness is { } wanted && Math.Abs(width - wanted) > ModelSession.Tolerance)
        {
            session.Note($"family_type '{type.Name}' is {InchText(width)} thick; thickness {InchText(wanted)} was ignored (give only thickness to get that size).");
        }
    }

    private static Material? FindMaterial(Document doc, string[] hints)
    {
        var materials = Collect<Material>(doc);
        foreach (var hint in hints)
        {
            if (materials.FirstOrDefault(m => string.Equals(m.Name, hint, StringComparison.OrdinalIgnoreCase)) is { } exact)
            {
                return exact;
            }
        }

        var word = hints[^1];
        return materials
            .Where(m => m.Name.Contains(word, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.Name.Length)
            .FirstOrDefault();
    }

    private static Material? FirstMaterial(HostObjAttributes type)
    {
        var structure = type.GetCompoundStructure();
        if (structure is null || structure.LayerCount == 0)
        {
            return null;
        }

        var index = structure.GetFirstCoreLayerIndex();
        var id = structure.GetMaterialId(index >= 0 && index < structure.LayerCount ? index : 0);
        return type.Document.GetElement(id) as Material;
    }

    private static List<FamilySymbol> Symbols(Document doc, BuiltInCategory[] categories)
    {
        var wanted = categories.ToList();
        return
        [
            .. Collect<FamilySymbol>(doc)
                .Where(s => s.Category is { } c && wanted.Contains(c.BuiltInCategory))
                .OrderBy(s => wanted.IndexOf(s.Category.BuiltInCategory))
                .ThenBy(s => s.FamilyName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    private static FamilySymbol? DefaultSymbol(Document doc, List<FamilySymbol> all, SymbolKind kind)
    {
        foreach (var category in kind.Categories)
        {
            try
            {
                var id = doc.GetDefaultFamilyTypeId(new ElementId(category));
                if (id != ElementId.InvalidElementId && all.FirstOrDefault(s => s.Id == id) is { } chosen)
                {
                    return chosen;
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // No default type for this category.
            }
        }

        return all.FirstOrDefault(s => s.FamilyName.Contains(kind.LoadHint, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault();
    }

    private static bool Matches(FamilySymbol symbol, SymbolKind kind, double? width, double? height)
    {
        if (width is { } w && (Size(symbol, kind.Width) is not { } sw || Math.Abs(sw - w) > ModelSession.Tolerance))
        {
            return false;
        }

        return height is not { } h || (Size(symbol, kind.Height) is { } sh && Math.Abs(sh - h) <= ModelSession.Tolerance);
    }

    private static (FamilySymbol? Symbol, Family? Family) SymbolOrFamily(Document doc, ItemArgs item, List<FamilySymbol> all, SymbolKind kind)
    {
        var node = item.Node("family_type");
        if (RevitIds.TryParse(node, out var id))
        {
            switch (doc.GetElement(id))
            {
                case FamilySymbol symbol when all.Any(s => s.Id == symbol.Id):
                    return (symbol, null);
                case Family family when all.Any(s => s.Family.Id == family.Id):
                    return (null, family);
            }
        }

        var text = item.RequireText("family_type");
        var key = Key(text);
        if (all.FirstOrDefault(s => Key(Display(s)) == key) is { } exact)
        {
            return (exact, null);
        }

        var byName = all.Where(s => Key(s.Name) == key).ToList();
        if (byName.Count == 1)
        {
            return (byName[0], null);
        }

        if (byName.Count > 1)
        {
            throw item.FieldError("family_type", $"'{text}' matches several {kind.Label} types: {List(byName.Select(Display))}. Write \"Family: Type\".");
        }

        if (all.FirstOrDefault(s => Key(s.FamilyName) == key) is { } member)
        {
            return (null, member.Family);
        }

        throw item.FieldError(
            "family_type",
            $"no loaded {kind.Label} type or family '{text}'. Loaded: {List(all.Select(Display))}. Give width and {kind.HeightField} to get a new size of a loaded family, or call load_family first.");
    }

    private static ToolException NotLoaded(ItemArgs item, SymbolKind kind) =>
        item.Error($"no {kind.Label} family is loaded in this model. Call load_family {{\"search\":\"{kind.LoadHint}\"}} first, then send this call again.");
}
