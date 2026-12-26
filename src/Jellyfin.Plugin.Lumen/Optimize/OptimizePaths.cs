namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>Where one file's re-encode is written and ends up.</summary>
/// <param name="Source">The file as it is in the library.</param>
/// <param name="Work">Where FFmpeg writes, out of Jellyfin's sight until it's verified.</param>
/// <param name="Final">Where the verified file goes.</param>
/// <param name="Original">Where the original is moved aside to when the new file takes its place; null when optimized
/// files go in another folder and the library is left alone.</param>
/// <param name="Hidden">Lumen's own folder, which Jellyfin is told to ignore.</param>
public sealed record OptimizePlan(string Source, string Work, string Final, string? Original, string Hidden);

/// <summary>
/// Path arithmetic for a re-encode, with no I/O. Lumen keeps everything of its own in a <c>.lumen</c> folder: inside the
/// library folder the file is in, so moving an original aside (and back) is normally a rename on the same disk (where a
/// library folder spans disks it's a copy, which is why recovery goes by what was recorded of each file and not by
/// what exists); or inside the folder optimized files are collected in. After Optimisarr's
/// <c>ReplacementPlanner</c>, <c>MoveTarget</c> and <c>WorkOutputRoot</c> (GPL-3.0; see LICENSES/optimisarr.txt).
/// </summary>
public static class OptimizePaths
{
    /// <summary>The folder Lumen keeps work files and originals in.</summary>
    public const string HiddenFolder = ".lumen";

    private static readonly StringComparison Comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>Gets how paths are told apart here: by case on Linux, not elsewhere.</summary>
    public static StringComparer Comparer { get; } = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>Whether two full paths name the same file.</summary>
    public static bool Same(string a, string b) => string.Equals(a, b, Comparison);

    /// <summary>The plan for a file, or null when it has none: it's in no library folder, it's one of Lumen's own files,
    /// or the folder for optimized files would put the new file on top of it.</summary>
    /// <param name="source">The file's full path.</param>
    /// <param name="roots">Every library's folders.</param>
    /// <param name="settings">Where optimized files go.</param>
    /// <param name="id">The job's id, which names its work file.</param>
    public static OptimizePlan? Plan(string source, IEnumerable<string> roots, OptimizeSettings settings, string id)
    {
        if (!Path.IsPathFullyQualified(source) || Root(source, roots) is not { } root)
        {
            return null;
        }

        var relative = Path.GetRelativePath(root, source);
        if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(HiddenFolder, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var extension = OptimizeCommand.OutputExtension(source);
        if (settings.Location == OptimizeSettings.InLibrary)
        {
            var hidden = Path.Combine(root, HiddenFolder);
            return new OptimizePlan(
                source,
                Path.Combine(hidden, "work", id + extension),
                Path.ChangeExtension(source, extension),
                Path.Combine(hidden, "originals", relative),
                hidden);
        }

        if (settings.Location != OptimizeSettings.InFolder || OptimizeSettings.FolderProblem(settings.Folder) is not null)
        {
            return null;
        }

        // Each library folder gets a folder of its own name, so two libraries' files stay apart.
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Folder!));
        var final = Path.Combine(folder, Path.GetFileName(root), Path.ChangeExtension(relative, extension));
        return Same(final, source) || Under(source, Path.Combine(folder, HiddenFolder))
            ? null
            : new OptimizePlan(source, Path.Combine(folder, HiddenFolder, "work", id + extension), final, null, Path.Combine(folder, HiddenFolder));
    }

    /// <summary>The library folder a file is in: the deepest one, when folders nest.</summary>
    public static string? Root(string path, IEnumerable<string> roots) => roots
        .Where(r => !string.IsNullOrWhiteSpace(r) && Path.IsPathFullyQualified(r))
        .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)))
        .Where(r => Under(path, r))
        .OrderByDescending(r => r.Length)
        .FirstOrDefault();

    /// <summary>Whether a path is somewhere below a folder (not the folder itself).</summary>
    public static bool Under(string path, string folder)
    {
        if (folder.Length == 0 || !path.StartsWith(folder, Comparison))
        {
            return false;
        }

        // A drive's root ("/", "D:\") keeps its separator; any other folder has had it trimmed.
        return Separator(folder[^1])
            ? path.Length > folder.Length
            : path.Length > folder.Length + 1 && Separator(path[folder.Length]);
    }

    private static bool Separator(char c) => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;
}
