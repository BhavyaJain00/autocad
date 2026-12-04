using Autodesk.Revit.DB;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>
/// Reads and writes the width / height of door and window families (instance parameters first, then the type's):
/// the built-in DOOR_*, WINDOW_* and FAMILY_* parameters, then parameters named "Width" / "Height". Lengths in feet.
/// API context only.
/// </summary>
internal static class FamilySizes
{
    /// <summary>Built-in width parameters, most specific first.</summary>
    public static readonly BuiltInParameter[] WidthParameters = [BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM];

    /// <summary>Built-in height parameters, most specific first.</summary>
    public static readonly BuiltInParameter[] HeightParameters = [BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM];

    /// <summary>Width and height (feet) of a door / window instance or type; null when the family has none.</summary>
    public static (double? Width, double? Height) Of(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var width = Length(element, WidthParameters, "Width");
        var height = Length(element, HeightParameters, "Height");
        if (element is FamilyInstance instance && (width is null || height is null) && instance.Symbol is { } symbol)
        {
            width ??= Length(symbol, WidthParameters, "Width");
            height ??= Length(symbol, HeightParameters, "Height");
        }

        return (width, height);
    }

    /// <summary>The first length parameter with a value among <paramref name="builtIns"/>, then by <paramref name="name"/>.</summary>
    public static double? Length(Element element, IReadOnlyList<BuiltInParameter> builtIns, string name)
    {
        try
        {
            foreach (var builtIn in builtIns)
            {
                if (element.get_Parameter(builtIn) is { StorageType: StorageType.Double, HasValue: true } parameter)
                {
                    return parameter.AsDouble();
                }
            }

            return element.LookupParameter(name) is { StorageType: StorageType.Double, HasValue: true } named ? named.AsDouble() : null;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    /// <summary>The first writable length parameter among <paramref name="builtIns"/>, then by <paramref name="name"/>.</summary>
    public static Parameter? Writable(Element element, IReadOnlyList<BuiltInParameter> builtIns, string name)
    {
        foreach (var builtIn in builtIns)
        {
            if (element.get_Parameter(builtIn) is { StorageType: StorageType.Double, IsReadOnly: false } parameter)
            {
                return parameter;
            }
        }

        return element.LookupParameter(name) is { StorageType: StorageType.Double, IsReadOnly: false } named ? named : null;
    }

    /// <summary>"Family: Type" (or the type name for system families).</summary>
    public static string FullName(ElementType? type)
    {
        if (type is null)
        {
            return "?";
        }

        try
        {
            var family = type.FamilyName;
            return string.IsNullOrEmpty(family) ? type.Name : family + ": " + type.Name;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return type.Name;
        }
    }
}
