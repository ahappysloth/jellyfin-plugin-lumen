using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>Runs FFmpeg and ffprobe.</summary>
public interface IOptimizeTools
{
    /// <summary>Runs a program to its end.</summary>
    /// <param name="program">The program's path.</param>
    /// <param name="arguments">Its arguments, one each: never joined into a command line.</param>
    /// <param name="onOutput">Given each line it prints, as it prints; when null the lines are kept in the result.</param>
    /// <param name="quietLimit">How long it may print nothing before it's taken to have hung, and stopped.</param>
    /// <param name="cancellationToken">Stops the program.</param>
    Task<ToolResult> RunAsync(string program, IReadOnlyList<string> arguments, Action<string>? onOutput, TimeSpan quietLimit, CancellationToken cancellationToken);
}

/// <summary>How a run of FFmpeg or ffprobe ended.</summary>
/// <param name="ExitCode">The program's exit code; <see cref="NotRun"/> when it didn't start or was stopped.</param>
/// <param name="Output">What it printed (empty when the lines went to a reader instead).</param>
/// <param name="Errors">The last of what it printed as errors.</param>
/// <param name="ErrorLines">How many lines it printed as errors: with an encode, which isn't told to print errors
/// only, that's also what it says of itself.</param>
/// <param name="Stalled">Whether it was stopped for printing nothing for too long.</param>
public sealed record ToolResult(int ExitCode, string Output, string Errors, int ErrorLines, bool Stalled)
{
    /// <summary>What stands for an exit code where the program gave none. Not just any negative number: on Windows
    /// FFmpeg's own exit codes for a file it turned down are negative.</summary>
    public const int NotRun = int.MinValue;

    /// <summary>The exit code of a program the system killed outright, as .NET gives it on Linux and macOS: 128 plus
    /// the number of the signal, here SIGKILL. That's most often the system out of memory. A program the optimizer
    /// stopped itself never shows as this: it's <see cref="NotRun"/>. On Windows the number means nothing of the
    /// kind.</summary>
    public const int KilledExit = 137;

    /// <summary>The same for a program that was asked to stop, SIGTERM: what a service manager sends everything it
    /// runs as Jellyfin is restarted, which can reach FFmpeg before Jellyfin has stopped it itself.</summary>
    public const int StoppedExit = 143;

    /// <summary>FFmpeg's own exit code when it was asked to stop (SIGTERM or SIGINT) part-way: it ends its file and
    /// leaves. It can end on this number for an error of its own too, so here it counts only with nothing printed, as
    /// where it was told to print errors only. Otherwise it says that it was asked, whatever number it ends on: asked
    /// while still opening its input, it's that of a file it can't read.</summary>
    public const int FfmpegStoppedExit = 255;

    private const string FfmpegStoppedLine = "Exiting normally, received signal ";

    public bool Ok => ExitCode == 0 && !Stalled;

    /// <summary>Gets a value indicating whether something outside Lumen killed it, or had it stop, part-way.</summary>
    public bool Killed => (ExitCode is KilledExit or StoppedExit || (ExitCode == FfmpegStoppedExit && ErrorLines == 0) || (ExitCode != 0 && SaysStopped)) && !OperatingSystem.IsWindows();

    /// <summary>Gets a value indicating whether it never got to do its work: it didn't start, hung, was killed by the
    /// system, or what it printed couldn't be read to the end. That says nothing about the file it was given.</summary>
    public bool Unrun => ExitCode == NotRun || Stalled || Killed;

    /// <summary>Gets the last line of errors: FFmpeg's own account of what went wrong.</summary>
    public string LastError
    {
        get
        {
            var line = Errors.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;
            return line.Length > 300 ? line[..300] : line;
        }
    }

    /// <summary>Gets a value indicating whether FFmpeg said it was asked to stop: a line of its own, so not one that
    /// only quotes a file's name or tags.</summary>
    private bool SaysStopped => Errors.Split('\n').Any(line =>
        line.StartsWith(FfmpegStoppedLine, StringComparison.Ordinal) && line.EndsWith('.') && line[FfmpegStoppedLine.Length..^1].All(char.IsAsciiDigit));
}

/// <summary>
/// Runs the program as a child process at low priority, so playback and the rest of Jellyfin come first, and never
/// leaves it behind: cancelling, or a hang, kills it and anything it started, and the run doesn't go on until it's
/// known to be gone. A result counts as clean only when everything the program printed was read to the end.
/// </summary>
public sealed class OptimizeTools : IOptimizeTools
{
    private const int MaxOutput = 4 * 1024 * 1024;
    private const int ErrorTail = 40;
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(10);

    public async Task<ToolResult> RunAsync(string program, IReadOnlyList<string> arguments, Action<string>? onOutput, TimeSpan quietLimit, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            return new ToolResult(ToolResult.NotRun, string.Empty, $"{Path.GetFileName(program)} couldn't be started: {e.Message}", 0, false);
        }

        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // It runs at normal priority, or has already finished.
        }

        // Cancelled by the caller, or by itself when the program has printed nothing for too long; each line it prints
        // puts that off again.
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        quiet.CancelAfter(quietLimit);
        var output = new StringBuilder();
        var errors = new Queue<string>();
        var errorLines = 0;
        var unread = false;

        var reading = Task.WhenAll(
            Pump(process.StandardOutput, line =>
            {
                if (onOutput is not null)
                {
                    onOutput(line);
                }
                else if (output.Length < MaxOutput)
                {
                    output.AppendLine(line);
                }
            }),
            Pump(process.StandardError, line =>
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                errorLines++;
                errors.Enqueue(line);
                if (errors.Count > ErrorTail)
                {
                    errors.Dequeue();
                }
            }));

        var stopped = false;
        try
        {
            await process.WaitForExitAsync(quiet.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            stopped = true;
            Kill(process);
            if (!await ExitedAsync(process).ConfigureAwait(false))
            {
                // Still running, and still writing its output file: nothing may write that file again, or call it
                // discarded, while it is.
                throw new OptimizeStopException($"{Path.GetFileName(program)} couldn't be stopped, so the optimizer stopped rather than work around it. Restarting Jellyfin clears it.");
            }
        }

        // Killed or finished, its pipes close; the wait is only against a grandchild that somehow kept one open.
        var read = await Task.WhenAny(reading, Task.Delay(ExitLimit, CancellationToken.None)).ConfigureAwait(false) == reading;
        cancellationToken.ThrowIfCancellationRequested();

        string tail;
        int counted;
        bool incomplete;
        lock (errors)
        {
            tail = string.Join('\n', errors);
            counted = errorLines;
            incomplete = !read || unread;
        }

        if (stopped)
        {
            return new ToolResult(ToolResult.NotRun, string.Empty, tail, counted, true);
        }

        // An error it printed may be in the part that wasn't read: not a result to pass a check on.
        return incomplete
            ? new ToolResult(ToolResult.NotRun, string.Empty, $"{tail}\nWhat {Path.GetFileName(program)} printed couldn't be read to the end.", counted, false)
            : new ToolResult(process.ExitCode, output.ToString(), tail, counted, false);

        async Task Pump(StreamReader reader, Action<string> onLine)
        {
            try
            {
                while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                {
                    try
                    {
                        quiet.CancelAfter(quietLimit);
                    }
                    catch (ObjectDisposedException)
                    {
                        // The run is already over.
                    }

                    lock (errors)
                    {
                        onLine(line);
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The pipe went with a process that was stopped; from one that ran to its end, it's output lost.
                lock (errors)
                {
                    unread = true;
                }
            }
        }
    }

    private static async Task<bool> ExitedAsync(Process process)
    {
        using var limit = new CancellationTokenSource(ExitLimit);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
        {
            // Already gone, or it couldn't all be stopped: the caller checks that it has exited.
        }
    }
}
