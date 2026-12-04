using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Tools.Accuracy;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>
/// load_family: finds a family in the Revit content library (or takes the user's path), loads it as one undo step and
/// returns its types. Already loaded families are reported, not loaded again; unclear searches return candidates.
/// </summary>
internal static class FamilyLoader
{
    /// <summary>Most candidates returned for an unclear search.</summary>
    private const int MaxCandidates = 12;

    /// <summary>load_family.</summary>
    public static async Task<ToolResult> LoadAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var args = new ToolArguments(arguments);
        var search = args.GetStringOrNull("search")?.Trim();
        var path = args.GetStringOrNull("path")?.Trim().Trim('"');
        if (string.IsNullOrEmpty(search) && string.IsNullOrEmpty(path))
        {
            throw new ToolException("Give search (words of the family name, e.g. \"Single-Flush\") or path (a .rfa file).");
        }

        string file;
        if (!string.IsNullOrEmpty(path))
        {
            file = CheckPath(path);
        }
        else
        {
            var (roots, loaded) = await context.ReadAsync(document => (FamilyLibrary.Roots(document.Application), LoadedFamilies(document)), cancellationToken).ConfigureAwait(false);
            var key = ModelSnapshotReader.NameKey(search);
            if (loaded.Where(f => f.Key == key || f.Key == "m" + key).Select(f => f.Id).FirstOrDefault() is { } sameId)
            {
                return await DescribeLoadedAsync(context, sameId, cancellationToken).ConfigureAwait(false);
            }

            var files = FamilyLibrary.Files(roots);
            var hits = FamilyLibrary.Search(files, search!);
            if (hits.Count == 0)
            {
                var loadedMatches = loaded.Where(f => f.Key.Contains(key, StringComparison.Ordinal)).Take(MaxCandidates).ToList();
                if (loadedMatches.Count == 1)
                {
                    return await DescribeLoadedAsync(context, loadedMatches[0].Id, cancellationToken).ConfigureAwait(false);
                }

                if (loadedMatches.Count > 1)
                {
                    return ToolResult.Ok(
                        $"'{search}' is not in the Revit library, but {loadedMatches.Count} loaded families match; nothing loaded. Use one of them (list_types) or search again.",
                        new JsonObject { ["loadedFamilies"] = new JsonArray([.. loadedMatches.Select(f => (JsonNode)f.Name)]) });
                }

                throw new ToolException(FamilyLibrary.NothingFound($"'{search}'", roots, files.Count));
            }

            if (!FamilyLibrary.IsClear(hits))
            {
                var candidates = new JsonArray([.. hits.Take(MaxCandidates).Select(h => (JsonNode)new JsonObject
                {
                    ["name"] = h.File.Name,
                    ["folder"] = h.File.Folder,
                    ["path"] = h.File.Path,
                })]);
                return ToolResult.Ok(
                    string.Create(CultureInfo.InvariantCulture, $"{hits.Count} families match '{search}'; nothing loaded. Call load_family again with the exact name (search) or the path of the one you want."),
                    new JsonObject { ["candidates"] = candidates, ["matches"] = hits.Count });
            }

            file = hits[0].File.Path;
        }

        var stem = Path.GetFileNameWithoutExtension(file);
        var existing = await context.ReadAsync(document => FindFamily(document, stem)?.Id, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return await DescribeLoadedAsync(context, existing, cancellationToken).ConfigureAwait(false);
        }

        var (data, familyId, typeIds) = await context.WriteAsync("Load family " + stem, scope => Load(scope.Document, file, stem), cancellationToken).ConfigureAwait(false);
        var types = data["types"] is JsonArray array ? array.Count : 0;
        var message = string.Create(CultureInfo.InvariantCulture, $"Loaded {data["family"]} ({data["category"]}) with {types} type{(types == 1 ? string.Empty : "s")} from {file}.");
        context.Log(message);
        return ToolResult.Ok(message, data) with { CreatedIds = [familyId, .. typeIds] };
    }

    private static string CheckPath(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            throw new ToolException($"path '{path}' is not a valid file path ({ex.Message}).");
        }

        if (!full.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase))
        {
            throw new ToolException($"path '{path}' is not a family file: give a .rfa file.");
        }

        if (!File.Exists(full))
        {
            throw new ToolException($"The family file '{full}' does not exist. Check the path with the user.");
        }

        return full;
    }

    private static List<(string Name, string Key, ElementId Id)> LoadedFamilies(Document document) =>
        [.. new FilteredElementCollector(document).OfClass(typeof(Family)).Cast<Family>()
            .Where(f => !f.IsInPlace)
            .Select(f => (f.Name, ModelSnapshotReader.NameKey(f.Name), f.Id))];

    private static Family? FindFamily(Document document, string name) =>
        new FilteredElementCollector(document).OfClass(typeof(Family)).Cast<Family>()
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    private static async Task<ToolResult> DescribeLoadedAsync(ToolContext context, ElementId familyId, CancellationToken cancellationToken)
    {
        var data = await context.ReadAsync(
            document => document.GetElement(familyId) is Family family
                ? Describe(document, family)
                : throw new ToolException("The family is no longer in the model; call load_family again."),
            cancellationToken).ConfigureAwait(false);
        data["alreadyLoaded"] = true;
        var types = data["types"] is JsonArray array ? array.Count : 0;
        return ToolResult.Ok(
            string.Create(CultureInfo.InvariantCulture, $"{data["family"]} is already loaded ({data["category"]}, {types} type{(types == 1 ? string.Empty : "s")}); nothing was loaded."),
            data);
    }

    private static (JsonObject Data, long FamilyId, List<long> TypeIds) Load(Document document, string file, string stem)
    {
        Family? family = null;
        bool loaded;
        try
        {
            loaded = document.LoadFamily(file, out family);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw new ToolException($"Revit could not load {Path.GetFileName(file)}: {ex.Message}");
        }

        if (!loaded || family is null)
        {
            family = FindFamily(document, stem)
                ?? throw new ToolException($"Revit did not load {Path.GetFileName(file)} (it may be for a newer Revit version or not a loadable family).");
        }

        var typeIds = new List<long>();
        foreach (var id in family.GetFamilySymbolIds())
        {
            if (document.GetElement(id) is FamilySymbol symbol)
            {
                typeIds.Add(id.Value);
                try
                {
                    if (!symbol.IsActive)
                    {
                        symbol.Activate();
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // Placing the type activates it later.
                }
            }
        }

        var data = Describe(document, family);
        data["file"] = file;
        return (data, family.Id.Value, typeIds);
    }

    private static JsonObject Describe(Document document, Family family)
    {
        var types = new JsonArray();
        foreach (var id in family.GetFamilySymbolIds())
        {
            if (document.GetElement(id) is not FamilySymbol symbol)
            {
                continue;
            }

            var (width, height) = FamilySizes.Of(symbol);
            var type = new JsonObject
            {
                ["id"] = RevitIds.Text(symbol.Id),
                ["name"] = symbol.Name,
                ["fullName"] = FamilySizes.FullName(symbol),
            };
            if (width is { } w && height is { } h)
            {
                type["size"] = $"{RevitUnits.FeetInchText(w)} x {RevitUnits.FeetInchText(h)}";
            }

            types.Add(type);
        }

        return new JsonObject
        {
            ["family"] = family.Name,
            ["familyId"] = RevitIds.Text(family.Id),
            ["category"] = family.FamilyCategory?.Name ?? "?",
            ["types"] = types,
        };
    }
}
