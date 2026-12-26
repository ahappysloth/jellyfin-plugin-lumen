using Jellyfin.Plugin.Lumen.Optimize;

namespace Jellyfin.Plugin.Lumen.Tests.Optimize;

/// <summary>A library folder in the temp directory, with made-up files of a given size: never real media.</summary>
internal sealed class TempLibrary : IDisposable
{
    public TempLibrary()
    {
        Base = Path.Combine(Path.GetTempPath(), "lumen-optimize-tests-" + Guid.NewGuid().ToString("N"));
        Root = Path.Combine(Base, "Movies");
        Directory.CreateDirectory(Root);
    }

    public static OptimizeSettings InLibrary { get; } = new(true, OptimizeSettings.Hevc, OptimizeSettings.EncoderAuto, 0, OptimizeSettings.InLibrary, null, OptimizeSettings.LibrariesOf(OptimizeTestData.Chosen));

    public string Base { get; }

    /// <summary>The library's folder.</summary>
    public string Root { get; }

    public OptimizeSettings InFolder => new(true, OptimizeSettings.Hevc, OptimizeSettings.EncoderAuto, 0, OptimizeSettings.InFolder, Path.Combine(Base, "Optimized"), OptimizeSettings.LibrariesOf(OptimizeTestData.Chosen));

    /// <summary>Writes a file of a size, filled with one byte so two files can be told apart by content.</summary>
    public static void Write(string path, int size, byte fill = (byte)'o')
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        Array.Fill(bytes, fill);
        File.WriteAllBytes(path, bytes);
    }

    public static byte First(string path) => File.ReadAllBytes(path)[0];

    /// <summary>Does something while nothing can be written in a folder (which someone with every right still can).</summary>
    public static async Task WithUnwritable(string folder, Func<Task> action)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await action();
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    /// <summary>Artwork beside a film, as a library's folders usually have: the folder isn't empty without the film.</summary>
    public static void Artwork(string film) => Write(Path.Combine(Path.GetDirectoryName(film)!, "poster.jpg"), 10);

    /// <summary>A film in the library, "original" bytes throughout.</summary>
    public string Film(int size = 1000, string name = "Heat (1995)", string extension = ".mkv")
    {
        var path = Path.Combine(Root, name, name + extension);
        Write(path, size, (byte)'O');
        return path;
    }

    /// <summary>A film's plan, with a work file of a size already "encoded" (no work file when null).</summary>
    public OptimizePlan Plan(string source, int? workSize, OptimizeSettings? settings = null, string id = "job1")
    {
        var plan = OptimizePaths.Plan(source, [Root], settings ?? InLibrary, id)!;
        if (workSize is { } size)
        {
            Write(plan.Work, size, (byte)'N');
        }

        return plan;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Base, true);
        }
        catch (IOException)
        {
            // A leftover temp folder isn't worth failing a test for.
        }
    }
}
