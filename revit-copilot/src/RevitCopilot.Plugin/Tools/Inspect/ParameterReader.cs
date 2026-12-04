using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace RevitCopilot.Plugin.Tools.Inspect;

/// <summary>
/// The parameters of an element for get_element: in the order of Revit's Properties palette, each as
/// {name, value (as Revit shows it), raw (internal units: lengths in decimal feet, areas sq ft, angles radians; element
/// ids as text), ftIn (lengths), storage, readOnly, group, shared}. API context only; never throws for one odd parameter.
/// </summary>
public static class ParameterReader
{
    /// <summary>Most parameters listed per element.</summary>
    public const int MaxParameters = 200;

    /// <summary>The parameters of <paramref name="element"/> (at most <see cref="MaxParameters"/>) and how many there are.</summary>
    public static (JsonArray Parameters, int Total) Read(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        IList<Parameter> parameters;
        try
        {
            parameters = element.GetOrderedParameters() ?? [];
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            parameters = [];
        }

        if (parameters.Count == 0)
        {
            parameters = [.. element.Parameters.Cast<Parameter>()];
        }

        var list = new JsonArray();
        var total = 0;
        foreach (var parameter in parameters)
        {
            if (parameter?.Definition is null)
            {
                continue;
            }

            total++;
            if (list.Count < MaxParameters && Describe(parameter) is { } json)
            {
                list.Add(json);
            }
        }

        return (list, total);
    }

    /// <summary>One parameter as JSON, or null when it cannot be read.</summary>
    public static JsonObject? Describe(Parameter parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        try
        {
            var definition = parameter.Definition;
            var json = new JsonObject { ["name"] = definition.Name };
            var storage = parameter.StorageType;
            if (parameter.HasValue)
            {
                switch (storage)
                {
                    case StorageType.String:
                        json["value"] = parameter.AsString();
                        break;
                    case StorageType.Double:
                        var number = parameter.AsDouble();
                        json["value"] = SafeValueString(parameter);
                        json["raw"] = Math.Round(number, 6);
                        if (IsLength(definition))
                        {
                            json["ftIn"] = RevitUnits.FeetInchText(number);
                        }

                        break;
                    case StorageType.Integer:
                        json["value"] = SafeValueString(parameter);
                        json["raw"] = parameter.AsInteger();
                        break;
                    case StorageType.ElementId:
                        var id = parameter.AsElementId();
                        json["value"] = SafeValueString(parameter);
                        json["raw"] = id is null || id == ElementId.InvalidElementId ? null : RevitIds.Text(id);
                        break;
                }
            }
            else
            {
                json["value"] = null;
            }

            json["storage"] = storage.ToString();
            json["readOnly"] = parameter.IsReadOnly;
            if (Group(definition) is { } group)
            {
                json["group"] = group;
            }

            if (parameter.IsShared)
            {
                json["shared"] = true;
            }

            return json;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or NullReferenceException)
        {
            return null;
        }
    }

    private static string? SafeValueString(Parameter parameter)
    {
        try
        {
            return parameter.AsValueString();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    private static bool IsLength(Definition definition)
    {
        try
        {
            return definition.GetDataType() is { } type && !type.Empty() && type.Equals(SpecTypeId.Length);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return false;
        }
    }

    private static string? Group(Definition definition)
    {
        try
        {
            var group = definition.GetGroupTypeId();
            return group is null || group.Empty() ? "Other" : LabelUtils.GetLabelForGroup(group);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }
}
