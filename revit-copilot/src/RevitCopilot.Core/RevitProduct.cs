namespace RevitCopilot.Core;

/// <summary>
/// Which Revit-based product hosts the plug-in: plain Revit (the default, e.g. "Revit 2027") or a vertical such as
/// Revit Architecture. Pure logic; the plug-in feeds it the facts it reads inside Revit (the Revit.exe command line,
/// HostApplicationServices.Product and whether the AEC managed modules are loaded).
/// </summary>
public static class RevitProduct
{
    /// <summary>Plain Revit's name without the year.</summary>
    public const string AutoCad = "Revit";

    /// <summary>Revit Architecture's name without the year.</summary>
    public const string Architecture = "Revit Architecture";

    // Revit.exe /product <code> starts a vertical (toolset) of "Revit including specialized toolsets".
    private static readonly Dictionary<string, string> ProductCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ACAD"] = AutoCad,
        ["ACA"] = Architecture,
        ["MEP"] = "Revit MEP",
        ["ACADE"] = "Revit Electrical",
        ["ACADM"] = "Revit Mechanical",
        ["MAP"] = "Revit Map 3D",
        ["C3D"] = "Civil 3D",
        ["PNID"] = "Revit P&ID",
        ["PLNT3D"] = "Revit Plant 3D",
    };

    /// <summary>
    /// Names the product: "Revit 2027" for plain Revit, "Revit Architecture 2027" when Revit.exe was started with
    /// <c>/product ACA</c>, the host reports Architecture, or the AEC managed modules (AecBaseMgd, shipped only with
    /// Revit Architecture / MEP, not with plain Revit's object enablers) are loaded.
    /// </summary>
    /// <param name="commandLineArgs">Revit.exe's command line arguments.</param>
    /// <param name="hostProduct">HostApplicationServices.Current.Product (may be null or just "Revit").</param>
    /// <param name="aecManagedLoaded">True when AecBaseMgd is loaded in the process.</param>
    /// <param name="year">Product year ("2027").</param>
    public static string Describe(IReadOnlyList<string>? commandLineArgs, string? hostProduct, bool aecManagedLoaded, string year)
    {
        var name = FromCommandLine(commandLineArgs);
        if (name is null && !string.IsNullOrWhiteSpace(hostProduct))
        {
            var host = hostProduct.Trim();
            if (host.Contains("Architecture", StringComparison.OrdinalIgnoreCase))
            {
                name = Architecture;
            }
            else if (host.Contains("MEP", StringComparison.Ordinal))
            {
                name = "Revit MEP";
            }
        }

        if (name is null && aecManagedLoaded)
        {
            name = Architecture;
        }

        name ??= AutoCad;
        return string.IsNullOrWhiteSpace(year) ? name : name + " " + year.Trim();
    }

    /// <summary>
    /// True when the product offers Revit Architecture objects and commands (WALLADD, DOORADD, WINDOWADD ...):
    /// Revit Architecture and Revit MEP. Plain Revit only displays such objects (object enabler).
    /// </summary>
    public static bool HasArchitectureObjects(string? productName) =>
        productName is not null &&
        (productName.Contains(Architecture, StringComparison.OrdinalIgnoreCase) ||
         productName.Contains("Revit MEP", StringComparison.OrdinalIgnoreCase));

    private static string? FromCommandLine(IReadOnlyList<string>? args)
    {
        if (args is null)
        {
            return null;
        }

        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i]?.Trim(), "/product", StringComparison.OrdinalIgnoreCase))
            {
                var code = (args[i + 1] ?? string.Empty).Trim().Trim('"');
                return ProductCodes.TryGetValue(code, out var known) ? known : (code.Length == 0 ? null : AutoCad + " (" + code + ")");
            }
        }

        return null;
    }
}
