namespace Skybridge.WinClient.Services.FileTransfer;

internal enum DraftMediaKind { Unsupported, Image, Video, Audio }

internal sealed record DraftFile(string Path, bool IsFolder)
{
    public string Name => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path));

    // Keep row eligibility in sync with FilePreviewKind in the Mac file picker.
    // The decoder still has to open the selected bytes before showing a preview.
    internal DraftMediaKind MediaKind => IsFolder || Name.LastIndexOf('.') <= 0 ? DraftMediaKind.Unsupported :
        System.IO.Path.GetExtension(Path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".tiff" or ".tif" or ".heic" or ".heif" or ".webp" => DraftMediaKind.Image,
            ".mp4" or ".mov" or ".avi" or ".mkv" or ".wmv" or ".flv" or ".m4v" => DraftMediaKind.Video,
            ".mp3" or ".wav" or ".aac" or ".flac" or ".m4a" or ".aiff" or ".aif" => DraftMediaKind.Audio,
            _ => DraftMediaKind.Unsupported
        };
    public bool CanPreview => MediaKind != DraftMediaKind.Unsupported;
}
