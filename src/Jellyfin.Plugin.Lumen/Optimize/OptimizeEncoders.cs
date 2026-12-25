namespace Jellyfin.Plugin.Lumen.Optimize;

/// <summary>How an encoder does its work: on the processor, or on one maker's graphics hardware.</summary>
public enum EncoderFamily
{
    Software,
    Nvenc,
    Qsv,
    Vaapi,
    Amf,
    VideoToolbox,
}

/// <summary>An FFmpeg video encoder, and the render device it needs (VA-API only).</summary>
/// <param name="Name">FFmpeg's name for it (<c>libx265</c>, <c>hevc_nvenc</c>).</param>
/// <param name="Device">The render node for VA-API; null for the others.</param>
/// <param name="Pool">The most worker threads to tell x265 to start; 0 leaves it to x265.</param>
public sealed record OptimizeEncoder(string Name, string? Device = null, int Pool = 0)
{
    public EncoderFamily Family => OptimizeEncoders.FamilyOf(Name);

    public bool Hardware => Family != EncoderFamily.Software;
}

/// <summary>Which encoder a run uses, or why none can be.</summary>
/// <param name="Encoder">The encoder to use; null when <paramref name="Problem"/> says why not.</param>
/// <param name="Fallback">The software encoder to fall back to when a hardware encode fails; null when there is none
/// or the admin asked for hardware only.</param>
/// <param name="Problem">In the admin's words; null when there is an encoder.</param>
public sealed record EncoderChoice(OptimizeEncoder? Encoder, OptimizeEncoder? Fallback, string? Problem);

/// <summary>
/// Names FFmpeg's encoders and picks between them. Pure.
/// <para>
/// Adapted from Optimisarr's <c>EncoderSelector</c>, <c>HardwareCapabilityParser</c> and <c>EncoderProbeCommand</c>
/// (GPL-3.0; see LICENSES/optimisarr.txt). Where Optimisarr probes every encoder FFmpeg lists and prefers them in a fixed
/// order, Lumen asks only about the hardware acceleration Jellyfin itself is set to use, since an admin has already said
/// there what this server has.
/// </para>
/// </summary>
public static class OptimizeEncoders
{
    /// <summary>The render node VA-API uses when Jellyfin names none.</summary>
    public const string DefaultRenderDevice = "/dev/dri/renderD128";

    /// <summary>x265's name in FFmpeg.</summary>
    public const string X265 = "libx265";

    // x265's own words (at warning level) for having started no worker threads.
    private const string NoPool = "No thread pool allocated";

    public static OptimizeEncoder Software(string codec) => new(codec == OptimizeSettings.H264 ? "libx264" : X265);

    /// <summary>The hardware encoder for a codec under Jellyfin's hardware acceleration setting; null when it has none
    /// Lumen can drive (off, V4L2, Rockchip).</summary>
    /// <param name="codec"><c>hevc</c> or <c>h264</c>.</param>
    /// <param name="acceleration">Jellyfin's <c>HardwareAccelerationType</c>, by name.</param>
    /// <param name="vaapiDevice">Jellyfin's VA-API device, if set.</param>
    public static OptimizeEncoder? Hardware(string codec, string? acceleration, string? vaapiDevice = null)
    {
        var prefix = codec == OptimizeSettings.H264 ? "h264" : "hevc";
        return acceleration?.Trim().ToLowerInvariant() switch
        {
            "nvenc" => new($"{prefix}_nvenc"),
            "qsv" => new($"{prefix}_qsv"),
            "vaapi" => new($"{prefix}_vaapi", string.IsNullOrWhiteSpace(vaapiDevice) ? DefaultRenderDevice : vaapiDevice.Trim()),
            "amf" => new($"{prefix}_amf"),
            "videotoolbox" => new($"{prefix}_videotoolbox"),
            _ => null,
        };
    }

    public static EncoderFamily FamilyOf(string encoder) =>
        encoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase) ? EncoderFamily.Nvenc
        : encoder.EndsWith("_qsv", StringComparison.OrdinalIgnoreCase) ? EncoderFamily.Qsv
        : encoder.EndsWith("_vaapi", StringComparison.OrdinalIgnoreCase) ? EncoderFamily.Vaapi
        : encoder.EndsWith("_amf", StringComparison.OrdinalIgnoreCase) ? EncoderFamily.Amf
        : encoder.EndsWith("_videotoolbox", StringComparison.OrdinalIgnoreCase) ? EncoderFamily.VideoToolbox
        : EncoderFamily.Software;

    /// <summary>
    /// The encoder for the admin's chosen method. Automatic takes the graphics card when it works and the processor
    /// otherwise (and falls back to the processor for a file the card can't encode); the other two mean only that.
    /// </summary>
    /// <param name="codec"><c>hevc</c> or <c>h264</c>.</param>
    /// <param name="method">An <see cref="OptimizeSettings"/> encoder choice.</param>
    /// <param name="hardware">The hardware encoder Jellyfin's settings point to, if any.</param>
    /// <param name="hardwareWorks">Whether a test encode with it succeeded.</param>
    /// <param name="softwareListed">Whether FFmpeg has the software encoder.</param>
    public static EncoderChoice Choose(string codec, string method, OptimizeEncoder? hardware, bool hardwareWorks, bool softwareListed)
    {
        var name = codec == OptimizeSettings.H264 ? "H.264" : "HEVC";
        var software = softwareListed ? Software(codec) : null;
        var card = hardware is not null && hardwareWorks ? hardware : null;

        var noCard = hardware is null
            ? "Jellyfin has no graphics-card encoding set up. Turn on hardware acceleration under Dashboard → Playback → Transcoding, or set the encoding method to Automatic."
            : $"The graphics card couldn't encode {name} in a test. Check Jellyfin's hardware acceleration, or set the encoding method to Automatic.";

        return method switch
        {
            OptimizeSettings.EncoderSoftware => software is not null
                ? new(software, null, null)
                : new(null, null, $"Jellyfin's FFmpeg has no processor encoder for {name}."),
            OptimizeSettings.EncoderHardware => card is not null
                ? new(card, null, null)
                : new(null, null, noCard),
            _ => card is not null
                ? new(card, software, null)
                : software is not null
                    ? new(software, null, null)
                    : new(null, null, $"Jellyfin's FFmpeg has no encoder for {name}."),
        };
    }

    /// <summary>
    /// A tiny throwaway encode that shows a hardware encoder really works here, not merely that FFmpeg lists it: a few
    /// frames of black to the null muxer, with the same device set-up a real job uses.
    /// </summary>
    /// <param name="encoder">The encoder to try.</param>
    /// <param name="level">How much FFmpeg says of it: <c>error</c>, or <c>warning</c> for <see cref="LacksPool"/>.</param>
    public static IReadOnlyList<string> ProbeCommand(OptimizeEncoder encoder, string level = "error")
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-v", level };
        AppendDeviceInit(args, encoder);

        // 320x240 clears every encoder's minimum picture size (NVENC rejects very small frames).
        args.AddRange(["-f", "lavfi", "-i", "color=c=black:s=320x240:r=25:d=0.2", "-frames:v", "3"]);
        if (UploadFilter(encoder.Family, null) is { } upload)
        {
            args.AddRange(["-vf", upload]);
        }

        args.AddRange(["-c:v", encoder.Name, "-f", "null", "-"]);
        return args;
    }

    /// <summary>
    /// Whether a test encode shows x265 working without its pool of worker threads. It sizes the pool by the
    /// processor layout the system describes, and in a container that describes none it starts no pool at all: the
    /// encode still works, on two or so cores however many there are. Told a number, it starts the pool.
    /// </summary>
    public static bool LacksPool(ToolResult test) => test.Ok && test.Errors.Contains(NoPool, StringComparison.Ordinal);

    /// <summary>What a hardware encoder needs before the input: its device.</summary>
    internal static void AppendDeviceInit(List<string> args, OptimizeEncoder encoder)
    {
        switch (encoder.Family)
        {
            case EncoderFamily.Vaapi:
                args.AddRange(["-vaapi_device", encoder.Device ?? DefaultRenderDevice]);
                break;
            case EncoderFamily.Qsv:
                args.AddRange(["-init_hw_device", "qsv=hw", "-filter_hw_device", "hw"]);
                break;
        }
    }

    /// <summary>The filter that hands software-decoded frames to a hardware encoder that needs them uploaded.</summary>
    internal static string? UploadFilter(EncoderFamily family, int? bitDepth) => family switch
    {
        EncoderFamily.Vaapi => bitDepth > 8 ? "format=p010le,hwupload" : "format=nv12,hwupload",
        EncoderFamily.Qsv => "hwupload=extra_hw_frames=64,format=qsv",
        _ => null,
    };
}
