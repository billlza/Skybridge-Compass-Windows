namespace Skybridge.WinClient.Services.RemoteControl;

/// <summary>Immutable capture/view preferences, independent of pairing and access grants.</summary>
internal sealed class DesktopStreamPreferences
{
    internal static DesktopStreamPreferences Default { get; } = From(new SkyBridgeSettings());

    internal int Width { get; }
    internal int Height { get; }
    internal int FramesPerSecond { get; }
    internal int CompressionPercent { get; }
    internal string Quality { get; }
    internal bool HardwareScaling { get; }
    internal bool FullScreen { get; }
    internal double MouseSensitivity { get; }
    internal int BandwidthBitsPerSecond { get; }
    internal bool AdaptiveBitrate { get; }
    internal bool AdaptiveDelivery { get; }
    internal TimeSpan ConnectionTimeout { get; }
    internal int SocketBufferBytes { get; }

    // Previously stored spelling and current picker tags refer to the same choices.
    internal static string ResolutionTag(string tag) => tag == "qhd1440p" ? "qhd2k" : tag;
    internal static string CompressionTag(string tag) => tag switch
    {
        "speed" => "fast",
        "quality" => "maximum",
        _ => tag
    };

    private static (int Width, int Height)? Dimensions(string tag) => ResolutionTag(tag) switch
    {
        "hd720p" => (1280, 720),
        "hd1080p" => (1920, 1080),
        "qhd2k" => (2560, 1440),
        "uhd4k" => (3840, 2160),
        "apple5k" => (5120, 2880),
        _ => null
    };

    private static int? Rate(string tag) => tag switch
    {
        "fps15" => 15, "fps30" => 30, "fps60" => 60, "fps120" => 120,
        _ => null
    };

    private static string? VideoQuality(string tag) => CompressionTag(tag) switch
    {
        "none" => "ultra", "fast" => "low", "balanced" => "medium", "maximum" => "high",
        _ => null
    };

    internal static bool IsSupported(SkyBridgeSettings settings) =>
        Dimensions(settings.VideoResolution) is not null &&
        Rate(settings.VideoFrameRate) is not null &&
        VideoQuality(settings.VideoCompressionQuality) is not null &&
        settings.MouseSensitivity is >= 0.1 and <= 3 &&
        settings.RdCompressionLevelDisplay is >= 0 and <= 100 &&
        settings.RdBandwidthLimit is 0 or (>= 0.064 and <= 1000) &&
        settings.ConnectionTimeout is >= 1 and <= 300 &&
        settings.RdBufferSize is >= 256 and <= 65536;

    internal static DesktopStreamPreferences From(SkyBridgeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsSupported(settings)) throw new InvalidDataException("Invalid remote desktop video or input preferences.");
        return new(settings);
    }

    private DesktopStreamPreferences(SkyBridgeSettings settings)
    {
        (Width, Height) = Dimensions(settings.VideoResolution) ?? throw new InvalidDataException("Unknown desktop size.");
        FramesPerSecond = Rate(settings.VideoFrameRate) ?? throw new InvalidDataException("Unknown desktop frame rate.");
        Quality = VideoQuality(settings.VideoCompressionQuality) ?? throw new InvalidDataException("Unknown desktop quality.");
        CompressionPercent = (int)Math.Round(settings.RdCompressionLevelDisplay, MidpointRounding.AwayFromZero);
        HardwareScaling = settings.EnableHardwareAcceleration;
        FullScreen = settings.RdFullScreenMode;
        MouseSensitivity = settings.MouseSensitivity;
        BandwidthBitsPerSecond = checked((int)Math.Floor(settings.RdBandwidthLimit * 1_000_000));
        AdaptiveBitrate = settings.EnableAdaptiveBitrate;
        AdaptiveDelivery = settings.RdEnableAdaptiveQuality;
        ConnectionTimeout = TimeSpan.FromSeconds(settings.ConnectionTimeout);
        SocketBufferBytes = checked(settings.RdBufferSize * 1024);
    }

    internal RemoteStreamConfiguration VideoRequest() => new()
    {
        Width = Width, Height = Height, TargetFrameRate = FramesPerSecond, KeyFrameInterval = FramesPerSecond,
        QualityPreset = Quality, VideoCompressionLevel = CompressionPercent,
        // A selected size is an upper bound. Only advertise formats and channels this viewer can consume.
        AdaptiveResolutionEnabled = false, EnableHardwareAcceleration = HardwareScaling,
        PreferredCodec = "h264", SupportedVideoFormats = ["h264"], LowLatencyMode = true,
        DamageTrackingEnabled = false, SeparateCursorChannelEnabled = false, InteractionOverlayChannelEnabled = false,
        AudioRedirectionEnabled = false, AudioTransport = "disabled",
        StreamConfigurationTransaction = new(Guid.NewGuid()), SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d
    };
}

internal sealed record DesktopVideoPreset(string Key, string Resolution, string Rate, string Compression, bool Adaptive)
{
    private static readonly DesktopVideoPreset[] Choices =
    [
        new("balanced", "hd1080p", "fps30", "balanced", true),
        new("highPerformance", "apple5k", "fps120", "fast", true),
        new("highQuality", "uhd4k", "fps60", "maximum", false),
        new("lowLatency", "hd1080p", "fps60", "fast", true)
    ];

    internal static DesktopVideoPreset Resolve(string key) =>
        Choices.SingleOrDefault(item => item.Key == key) ?? throw new ArgumentOutOfRangeException(nameof(key));

    internal static string? Match(string resolution, string rate, string compression, bool adaptive, bool hardware) =>
        hardware ? Choices.SingleOrDefault(item => item.Resolution == resolution && item.Rate == rate &&
            item.Compression == compression && item.Adaptive == adaptive)?.Key : null;
}
