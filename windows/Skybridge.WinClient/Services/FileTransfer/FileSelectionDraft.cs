namespace Skybridge.WinClient.Services.FileTransfer;

internal sealed record DraftFile(string Path, bool IsFolder)
{
    public string Name => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Path));
}

// Accessed under the file workspace state lock. A verified receipt retires one file.
// A partial batch keeps its authenticated recipient even as the user adds more files.
internal sealed class FileSelectionDraft
{
    private const int FileLimit = 64;
    private readonly List<DraftFile> _files = [];
    private (string Id, string Signer)? _recipient;
    private DraftFile? _unconfirmed;

    internal IReadOnlyList<DraftFile> Files => _files.ToArray();
    internal bool NeedsReceiptCheck => _unconfirmed is not null;

    internal bool TryAdd(IReadOnlyList<string> paths, bool folder)
    {
        if (paths.Count is 0 or > FileLimit || paths.Any(path => string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path)) || (folder && paths.Count != 1)) return false;
        var additions = paths.Select(path => new DraftFile(System.IO.Path.GetFullPath(path), folder))
            .Distinct().Except(_files).ToArray();
        if (additions.Length == 0) return true;
        if (_files.Count + additions.Length > FileLimit || (folder && _files.Count > 0) || _files.Any(file => file.IsFolder))
            return false;
        _files.AddRange(additions);
        return true;
    }

    internal bool Accepts(string id, string signer) => _recipient is null || _recipient == (id, signer);
    internal void Bind(string id, string signer)
    {
        if (!Accepts(id, signer)) throw new InvalidOperationException("The pending files belong to another recipient.");
        _recipient = (id, signer);
    }
    internal void MarkDeliveryUnconfirmed(DraftFile file) => _unconfirmed = file;
    internal void ConfirmRecipientChecked() => _unconfirmed = null;

    internal void Remove(DraftFile file)
    {
        _files.Remove(file);
        if (file == _unconfirmed) _unconfirmed = null;
        if (_files.Count == 0) Clear();
    }

    internal void Clear()
    {
        _files.Clear();
        _recipient = null;
        _unconfirmed = null;
    }
}
