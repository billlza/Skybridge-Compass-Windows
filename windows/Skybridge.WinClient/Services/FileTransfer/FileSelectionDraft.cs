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
    private (DraftFile File, ClassicSendAttempt Attempt)? _continuation;
    internal bool HasContinuation => _continuation is not null;

    internal ClassicSendAttempt? Begin(DraftFile file, bool canResume)
    {
        if (_continuation is { } saved)
        {
            if (!canResume || saved.File != file)
                throw new InvalidOperationException("Continue with the original device over a resume-capable connection.");
            saved.Attempt.Begin();
            return saved.Attempt;
        }
        return canResume ? new ClassicSendAttempt() : null;
    }

    internal void Retain(DraftFile file, ClassicSendAttempt attempt)
    {
        if (file.IsFolder || !attempt.HasPrefix || _files.FirstOrDefault() != file || _recipient == null || _unconfirmed != null)
            throw new InvalidOperationException("No current verified file selection for this checkpoint.");
        _continuation = (file, attempt);
    }
    internal void DropContinuation() => _continuation = null;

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
    internal void MarkDeliveryUnconfirmed(DraftFile file) { _continuation = null; _unconfirmed = file; }
    internal void ConfirmRecipientChecked() => _unconfirmed = null;

    internal void Remove(DraftFile file)
    {
        if (_continuation?.File == file) DropContinuation();
        _files.Remove(file);
        if (file == _unconfirmed) _unconfirmed = null;
        if (_files.Count == 0) Clear();
    }

    internal void Clear()
    {
        DropContinuation();
        _files.Clear();
        _recipient = null;
        _unconfirmed = null;
    }
}
