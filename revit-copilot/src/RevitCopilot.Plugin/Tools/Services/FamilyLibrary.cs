using System.Globalization;
using System.IO;
using RevitCopilot.Plugin.Tools.Accuracy;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>A family file of the Revit content library.</summary>
/// <param name="Path">Full path of the .rfa file.</param>
/// <param name="Name">File name without .rfa (the family name after loading).</param>
/// <param name="Folder">Folder below the library root ("Doors\Residential").</param>
/// <param name="RootRank">Position of its library in the search order (0 = English-Imperial).</param>
internal sealed record LibraryFile(string Path, string Name, string Folder, int RootRank);

/// <summary>A search hit.</summary>
/// <param name="File">The family file.</param>
/// <param name="Score">Higher is better; 1000 and more = exact name.</param>
internal sealed record LibraryHit(LibraryFile File, double Score);

/// <summary>
/// The Revit content library on this computer (%ProgramData%\Autodesk\RVT &lt;version&gt;\Libraries\English-Imperial
/// first, then the user's configured libraries, then English): lists its .rfa files (cached for a few minutes) and
/// finds families by words of their name or folder. Reading files only; no Revit API except <see cref="Roots"/>.
/// </summary>
internal static class FamilyLibrary
{
    /// <summary>Most family files listed.</summary>
    private const int MaxFiles = 60000;

    /// <summary>Score of an exact name match.</summary>
    public const double ExactScore = 1000;

    private static readonly TimeSpan CacheLife = TimeSpan.FromMinutes(10);
    private static readonly object Gate = new();
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal) { "a", "an", "the", "family", "rfa", "of", "for", "with", "and" };
    private static string? _cacheKey;
    private static DateTime _cacheTime;
    private static IReadOnlyList<LibraryFile> _cache = [];

    /// <summary>The library folders in search order (existing folders only). API context.</summary>
    public static IReadOnlyList<string> Roots(Autodesk.Revit.ApplicationServices.Application application)
    {
        ArgumentNullException.ThrowIfNull(application);
        var roots = new List<string>();
        var version = "2027";
        try
        {
            version = application.VersionNumber;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
        }

        var libraries = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", "RVT " + version, "Libraries");
        Add(roots, System.IO.Path.Combine(libraries, "English-Imperial"));
        Add(roots, System.IO.Path.Combine(libraries, "English_I"));
        try
        {
            foreach (var path in application.GetLibraryPaths().Values)
            {
                Add(roots, path);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
        }

        Add(roots, System.IO.Path.Combine(libraries, "English"));
        return roots;
    }

    /// <summary>The .rfa files under <paramref name="roots"/> (cached; placeholder files left out). Any thread.</summary>
    public static IReadOnlyList<LibraryFile> Files(IReadOnlyList<string> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var key = string.Join("|", roots).ToUpperInvariant();
        lock (Gate)
        {
            if (_cacheKey == key && DateTime.UtcNow - _cacheTime < CacheLife)
            {
                return _cache;
            }
        }

        var files = new List<LibraryFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
        for (var rank = 0; rank < roots.Count && files.Count < MaxFiles; rank++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(roots[rank], "*.rfa", options))
                {
                    var name = System.IO.Path.GetFileNameWithoutExtension(file);
                    if (name.StartsWith("Are you looking for content", StringComparison.OrdinalIgnoreCase) || !seen.Add(file))
                    {
                        continue;
                    }

                    var folder = System.IO.Path.GetRelativePath(roots[rank], System.IO.Path.GetDirectoryName(file) ?? roots[rank]);
                    files.Add(new LibraryFile(file, name, folder == "." ? string.Empty : folder, rank));
                    if (files.Count >= MaxFiles)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // A library folder that cannot be read is skipped.
            }
        }

        lock (Gate)
        {
            _cacheKey = key;
            _cacheTime = DateTime.UtcNow;
            _cache = files;
        }

        return files;
    }

    /// <summary>Families matching every word of <paramref name="query"/> (in the name or the folder), best first.</summary>
    public static IReadOnlyList<LibraryHit> Search(IReadOnlyList<LibraryFile> files, string query)
    {
        ArgumentNullException.ThrowIfNull(files);
        var words = Words(query);
        if (words.Count == 0)
        {
            return [];
        }

        var whole = ModelSnapshotReader.NameKey(query);
        var hits = new List<LibraryHit>();
        foreach (var file in files)
        {
            var name = ModelSnapshotReader.NameKey(file.Name);
            var bare = name.StartsWith('m') && file.Name.StartsWith("M_", StringComparison.Ordinal) ? name[1..] : name;
            double score;
            if (bare == whole || name == whole)
            {
                score = ExactScore;
            }
            else if (name.Contains(whole, StringComparison.Ordinal))
            {
                score = 600 - (name.Length - whole.Length);
            }
            else
            {
                var folder = ModelSnapshotReader.NameKey(file.Folder);
                var inName = words.Count(w => name.Contains(w, StringComparison.Ordinal));
                var inFolder = words.Count(w => !name.Contains(w, StringComparison.Ordinal) && folder.Contains(w, StringComparison.Ordinal));
                if (inName == 0 || inName + inFolder < words.Count)
                {
                    continue;
                }

                score = 300 + (inName * 40) + (inFolder * 10) - (name.Length * 0.5);
            }

            hits.Add(new LibraryHit(file, score - (file.RootRank * 5)));
        }

        return [.. hits.OrderByDescending(h => h.Score).ThenBy(h => h.File.Name.Length).ThenBy(h => h.File.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>True when the first hit is clearly the one meant (exact name, the only hit, or far ahead of the next).</summary>
    public static bool IsClear(IReadOnlyList<LibraryHit> hits)
    {
        ArgumentNullException.ThrowIfNull(hits);
        return hits.Count == 1 ||
            (hits.Count > 1 && (hits[0].Score >= ExactScore - 100 || hits[0].Score - hits[1].Score >= 60));
    }

    /// <summary>The first family in a folder containing <paramref name="folderWord"/> whose name contains <paramref name="nameWord"/>.</summary>
    public static LibraryFile? Pick(IReadOnlyList<LibraryFile> files, string folderWord, string nameWord)
    {
        ArgumentNullException.ThrowIfNull(files);
        var folderKey = ModelSnapshotReader.NameKey(folderWord);
        var nameKey = ModelSnapshotReader.NameKey(nameWord);
        return files
            .Where(f => ModelSnapshotReader.NameKey(f.Folder).Contains(folderKey, StringComparison.Ordinal) &&
                ModelSnapshotReader.NameKey(f.Name).Contains(nameKey, StringComparison.Ordinal))
            .OrderBy(f => f.RootRank)
            .ThenBy(f => f.Name.Length)
            .FirstOrDefault();
    }

    /// <summary>Why nothing was found: which folders were searched and how to get content.</summary>
    public static string NothingFound(string what, IReadOnlyList<string> roots, int fileCount) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"No family for {what} in the Revit content library on this computer ({fileCount} families in {(roots.Count == 0 ? "no library folder" : string.Join("; ", roots))}). " +
            $"The full imperial library is probably not installed. Ask the user to load the family in Revit (Insert > Load Autodesk Family, or Load Family from their office library), or pass path to a .rfa file; then call again.");

    private static List<string> Words(string? text)
    {
        var words = new List<string>();
        foreach (var raw in Tokens((text ?? string.Empty).ToLowerInvariant()))
        {
            if (raw.Length == 0 || StopWords.Contains(raw))
            {
                continue;
            }

            // "doors" finds "Door", "windows" finds "Window".
            var word = raw.Length > 4 && raw.EndsWith('s') && !raw.EndsWith("ss", StringComparison.Ordinal) ? raw[..^1] : raw;
            if (!words.Contains(word))
            {
                words.Add(word);
            }
        }

        return words;
    }

    private static IEnumerable<string> Tokens(string text)
    {
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || !char.IsLetterOrDigit(text[i]))
            {
                if (i > start)
                {
                    yield return text[start..i];
                }

                start = i + 1;
            }
        }
    }

    private static void Add(List<string> roots, string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        try
        {
            var full = System.IO.Path.GetFullPath(folder.Trim());
            if (Directory.Exists(full) && !roots.Any(r => string.Equals(r.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            {
                roots.Add(full);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or System.Security.SecurityException)
        {
            // An invalid configured library path is ignored.
        }
    }
}
