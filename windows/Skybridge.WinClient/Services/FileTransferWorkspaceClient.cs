using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Skybridge.WinClient.Services.FileTransfer;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

internal interface IFileTransferSelectionClient
{
    Task<IReadOnlyList<string>> SelectPathsAsync(bool folder, CancellationToken cancellationToken);
    Task<DiscoveryBrowserPeerCandidate?> SelectPeerAsync(CancellationToken cancellationToken);
    async Task<FileRecipientSelection?> SelectRecipientAsync(IReadOnlyList<LanFileRecipient> connected, WindowsWebRtcFileRecipient? webRtc, CancellationToken cancellationToken)
    {
        var candidate = await SelectPeerAsync(cancellationToken);
        return candidate is null ? null : new FileRecipientSelection.Discovered(candidate);
    }
    Task<bool> ApproveIncomingAsync(ClassicFileMetadata metadata, string destinationDirectory, CancellationToken cancellationToken);
    Task<bool> CompareLanDeviceAsync(string device, string digits, CancellationToken token);
    Task<bool> ConfirmResendAsync(string name, CancellationToken token) =>
        throw new InvalidOperationException("Confirm the previous delivery before resending.");
    string DestinationDirectory { get; }
    PublishReceivedFile PublishIncoming => ClassicFileTransferReceiver.PublishVerifiedAsync;
    bool KeepAwakeDuringTransfer => false;
    FileTransferSlots? TransferSlots => null;
    FileSendSettings SendSettings => new(128 * 1024, 0);
}

/// <summary>Live transfer workspace. Identities and control sessions belong to WindowsDeviceWorkspace.</summary>
[SupportedOSPlatform("windows10.0.19041")]
internal sealed class FileTransferWorkspaceClient : IFileTransferWorkspaceClient, IAsyncDisposable
{
    private readonly WindowsDeviceWorkspace _workspace;
    private readonly WindowsLiveConnectionCodes? _codes;
    private readonly IFileTransferSelectionClient _selection;
    private readonly Func<RemoteControlViewerAccount?> _account;
    private readonly Func<string, string> _text;
    private readonly Func<Audio.AccountAudioAuthorization?> _accountEpoch;
    private readonly object _state = new();
    private readonly SemaphoreSlim _outbound = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource _connectionsLifetime = new();
    private readonly Dictionary<string, FileTransferQueueItem> _active = new(StringComparer.Ordinal);
    private readonly FileTransferHistoryArchive _history;
    private readonly HashSet<string> _connected = new(StringComparer.Ordinal);
    private readonly List<Task> _observations = [];
    private readonly TransferProgress _progress;
    private readonly FileSelectionDraft _draft = new();
    private Audio.AccountAudioAuthorization? _draftAccount;
    private CancellationTokenSource? _sending;
    private ClassicSendAttempt? _pausable;
    internal bool CanPause { get { lock (_state) return _pausable is { PauseRequested: false }; } }
    internal bool CanContinue { get { lock (_state) return _draft.HasContinuation; } }
    internal void PauseBatch()
    {
        lock (_state) _pausable?.Pause();
        DraftChanged?.Invoke();
    }
    internal event Action? DraftChanged;
    internal (IReadOnlyList<DraftFile> Files, bool Sending) DraftSnapshot()
    {
        lock (_state) return (_draft.Files, _sending is not null);
    }

    internal void EditDraft(DraftFile? remove)
    {
        lock (_state)
        {
            if (_sending is not null) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
            if (remove is null) _draft.Clear();
            else _draft.Remove(remove);
        }
        DraftChanged?.Invoke();
    }

    internal void ForgetAccountDraft()
    {
        lock (_state)
        {
            _sending?.Cancel();
            _draft.Clear();
            _draftAccount = null;
        }
        DraftChanged?.Invoke();
    }

    internal void CancelBatch() { lock (_state) _sending?.Cancel(); }

    private ClassicFileTransferListener? _listener;
    private Task _listenerObservation = Task.CompletedTask;
    private long _lastProgress;
    private bool _disposed;
    private int _disconnecting;
    private string? _destinationDirectory;
    private string _status;

    internal FileTransferWorkspaceClient(WindowsDeviceWorkspace workspace, IFileTransferSelectionClient selection,
        Func<RemoteControlViewerAccount?> account, Func<string, string> text, WindowsLiveConnectionCodes? codes, Func<Audio.AccountAudioAuthorization?> accountEpoch)
    {
        _workspace = workspace; _codes = codes; _accountEpoch = accountEpoch; _selection = selection; _account = account; _text = text;
        _history = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyBridge"));
        _history.Changed += Publish;
        _status = text("FileTransferLiveReady");
        _progress = new(ReportProgress);
    }

    internal event Action<FileTransferWorkspaceSnapshot, string>? Changed;
    internal event Action<FileTransferHistoryItem>? TransferCompleted;

    internal Task SetHistoryEnabledAsync(bool enabled) => _history.SetEnabledAsync(enabled);
    public async Task ClearHistoryAsync()
    {
        await _history.ClearAsync().ConfigureAwait(false);
        if (_history.Snapshot().Error is string error)
            throw new IOException(_text("FileTransferHistoryUnavailable") + " " + error);
    }
    public static string DefaultInitialStatus => "Ready";
    public static string DefaultPendingStatus => "Refreshing...";
    public static string DefaultCompletedStatusMessage => "File transfer workspace updated";
    public static string DefaultSelectFilesPendingStatus => "Preparing file picker...";
    public static string DefaultSelectFolderPendingStatus => "Preparing folder picker...";
    public static string DefaultShareQrPendingStatus => "Preparing QR...";
    public static string BuildDefaultCompletedStatus(FileTransferWorkspaceSnapshot snapshot) => $"Snapshot {snapshot.CapturedAt:HH:mm:ss} UTC";
    public static FileTransferWorkspaceActionResult BuildDefaultSelectFilesActionResult() => new("Unavailable", "File picker is not configured.", "");
    public static FileTransferWorkspaceActionResult BuildDefaultSelectFolderActionResult() => new("Unavailable", "Folder picker is not configured.", "");
    public static FileTransferWorkspaceActionResult BuildDefaultShareQrActionResult() => new("Unavailable", "QR sharing is not available for the current LAN transfer session.", "");
    public string BuildInitialStatus() => _text("FileTransferLiveReady");
    public string BuildPendingStatus() => DefaultPendingStatus;
    public string BuildCompletedStatus(FileTransferWorkspaceSnapshot snapshot)
    {
        var error = _history.Snapshot().Error;
        lock (_state) return error is null ? _status : _status + " · " + _text("FileTransferHistoryUnavailable") + " " + error;
    }
    public string BuildCompletedStatusMessage() => DefaultCompletedStatusMessage;
    public bool CanSelectFiles() => !_disposed;
    public bool CanSelectFolder() => !_disposed;
    public bool CanGenerateShareQr() => false;
    public string BuildSelectFilesPendingStatus() => DefaultSelectFilesPendingStatus;
    public string BuildSelectFolderPendingStatus() => DefaultSelectFolderPendingStatus;
    public string BuildShareQrPendingStatus() => DefaultShareQrPendingStatus;
    public Task<FileTransferWorkspaceSnapshot> BuildReadOnlySnapshotAsync() => Task.FromResult(Snapshot());
    public Task<FileTransferWorkspaceActionResult> BuildSelectFilesActionAsync() => SelectDraftAsync(false);
    public Task<FileTransferWorkspaceActionResult> BuildSelectFolderActionAsync() => SelectDraftAsync(true);
    public Task<FileTransferWorkspaceActionResult> BuildShareQrActionAsync() => Task.FromResult(BuildDefaultShareQrActionResult());

    private CancellationTokenSource? _passiveScope;
    private Task _passiveRun = Task.CompletedTask;
    internal bool HasPassiveReception => Volatile.Read(ref _passiveScope) != null;

    internal async Task StartPassiveReceptionAsync(RemoteControlNetworkInterface network, Audio.AccountAudioAuthorization accountOwner,
        ILanPibApprovalPresenter pairing)
    {
        if (!await _outbound.WaitAsync(0)) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
        try
        {
            var account = RequireAccount(); accountOwner.RequireCurrent();
            if (HasPassiveReception) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
            var destination = ClassicFileTransferReceiver.ValidateReceiveDirectory(_selection.DestinationDirectory);
            var scope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _connectionsLifetime.Token);
            ClassicFileTransferListener? receiver = null;
            try
            {
                receiver = new(_workspace.RequireIncomingControlSession, destination, _selection.ApproveIncomingAsync, _progress,
                    (meta, result, failure) => Complete(meta?.TransferId, meta?.FileName, result, failure), scope.Token, network.Address,
                    accountOwner.RequireCurrent, _selection.PublishIncoming, () => _selection.KeepAwakeDuringTransfer, _selection.TransferSlots);
                await _workspace.StartIncomingMainAsync(network, account, accountOwner, pairing, scope.Token, receiver.BoundListener);
                _passiveScope = scope;
                _passiveRun = ObservePassiveReceptionAsync(receiver, scope, _workspace.IncomingMainEnded);
                SetStatus(_text("FileReceiveWaiting"));
            }
            catch
            {
                scope.Cancel();
                if (receiver != null) await receiver.DisposeAsync();
                scope.Dispose();
                throw;
            }
        }
        finally { _outbound.Release(); }
    }

    private async Task ObservePassiveReceptionAsync(ClassicFileTransferListener receiver, CancellationTokenSource scope, Task<Exception?> mainEnded)
    {
        await Task.WhenAny(receiver.Completion, mainEnded).ConfigureAwait(false);
        scope.Cancel();
        var errors = new List<Exception>();
        try { await _workspace.StopIncomingMainAsync(filesOnly: true).ConfigureAwait(false); } catch (Exception e) { errors.Add(e); }
        try { await receiver.DisposeAsync().ConfigureAwait(false); } catch (Exception e) { errors.Add(e); }
        if (errors.Count != 0)
        {
            var failure = new AggregateException("LAN file reception could not fully stop.", errors);
            SetStatus(failure.Message);
            throw failure;
        }
        SetStatus(_text("FileReceiveStopped"));
    }

    internal async Task StopPassiveReceptionAsync()
    {
        await _outbound.WaitAsync();
        try { await StopPassiveOwnerAsync(); }
        finally { _outbound.Release(); }
    }
    private async Task StopPassiveOwnerAsync()
    {
        if (_passiveScope is not { } scope) return;
        scope.Cancel();
        await _passiveRun;
        _passiveScope = null; scope.Dispose();
    }

    internal async Task ConnectSelectedPeerAsync(DiscoveryBrowserPeerCandidate? selected = null)
    {
        if (!await _outbound.WaitAsync(0)) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
        try
        {
            var account = RequireAccount();
            var peer = selected ?? await _selection.SelectPeerAsync(_lifetime.Token);
            if (peer is not null) await ConnectAsync(peer, account);
        }
        catch (Exception failure) { SetStatus(failure.Message); throw; }
        finally { _outbound.Release(); }
    }

    internal async Task DisconnectAsync()
    {
        if (Interlocked.Exchange(ref _disconnecting, 1) != 0) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
        try
        {
            _connectionsLifetime.Cancel();
            await _outbound.WaitAsync();
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                await StopPassiveOwnerAsync();
                await _workspace.DisconnectControlSessionsAsync();
                if (_listener is { } listener) { await listener.DisposeAsync(); _listener = null; }
                await _listenerObservation;
                await Task.WhenAll(_observations);
                _observations.Clear();
                _connectionsLifetime.Dispose();
                _connectionsLifetime = new();
                SetStatus(_text("FileTransferLiveDisconnected"));
            }
            finally { _outbound.Release(); }
        }
        finally { Volatile.Write(ref _disconnecting, 0); }
    }

    internal Task<FileTransferWorkspaceActionResult> StageDroppedPathsAsync(IReadOnlyList<string> paths, bool folder) =>
        SelectDraftAsync(folder, paths);

    private async Task<FileTransferWorkspaceActionResult> SelectDraftAsync(bool folder, IReadOnlyList<string>? dropped = null)
    {
        if (!await _outbound.WaitAsync(0)) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
        try
        {
            var account = RequireAccount();
            using var selection = CancellationTokenSource.CreateLinkedTokenSource(_connectionsLifetime.Token, _lifetime.Token);
            var paths = dropped ?? await _selection.SelectPathsAsync(folder, selection.Token);
            if (paths.Count == 0) return Result("FileTransferLiveCancelled");
            selection.Token.ThrowIfCancellationRequested();
            var epoch = _accountEpoch() ?? throw new InvalidOperationException(_text("FileTransferLiveSignIn"));
            if (RequireAccount().NebulaId != account.NebulaId) throw new InvalidOperationException(_text("FileTransferLiveSignIn"));
            lock (_state)
            {
                epoch.RequireCurrent();
                if (!ReferenceEquals(_draftAccount, epoch)) _draft.Clear();
                _draftAccount = epoch;
                if (!_draft.TryAdd(paths, dropped is not null && folder)) throw new InvalidOperationException(_text("FileTransferLiveSelectionLimit"));
            }
            DraftChanged?.Invoke();
            return Result("FileTransferDraftReady");
        }
        finally { _outbound.Release(); }
    }

    internal Task<JsonObject> FileCommandAsync(AppOperatorRequest command, CancellationToken token)
    {
        var epoch = _accountEpoch() ?? throw new AppOperatorException("sign_in_required", "Sign in to the visible app first.");
        var account = RequireAccount();
        void RequireOwner()
        {
            epoch.RequireCurrent();
            if (!ReferenceEquals(_accountEpoch(), epoch) || RequireAccount().NebulaId != account.NebulaId)
                throw new AppOperatorException("account_changed", "Select a file recipient under the current account.");
        }
        AppFileRecipient[] Recipients()
        {
            RequireOwner();
            return AppFileRecipient.Current(_workspace.ConnectedFileRecipients(account), _codes?.FileRecipient);
        }
        async Task<ClassicFileTransferResult> Transmit(FileRecipientSelection selection, string path, CancellationToken cancellation)
        {
            if (!await _outbound.WaitAsync(0, cancellation))
                throw new AppOperatorException("file_transfer_busy", "A selection or transfer is in progress.");
            CancellationTokenSource? operation = null;
            try
            {
                RequireOwner();
                operation = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellation, _connectionsLifetime.Token, _lifetime.Token);
                lock (_state)
                {
                    if (_draft.HasContinuation || _draft.NeedsReceiptCheck)
                        throw new AppOperatorException("pending_file_decision", "Resolve the existing file in the app first.");
                    _sending = operation;
                }
                DraftChanged?.Invoke();
                using var slot = _selection.TransferSlots is { } slots ? await slots.AcquireAsync(operation.Token) : null;
                operation.Token.ThrowIfCancellationRequested();
                RequireOwner();
                using var power = WindowsPowerKeepAwake.ForFileTransfer(_selection.KeepAwakeDuringTransfer);
                // Never merge a command into the user's draft. The exact live route
                // is resolved again after waiting for transfer capacity.
                if (selection is FileRecipientSelection.Connected live)
                {
                    var session = _workspace.RequireConnectedFileRecipient(live.Recipient, account);
                    var attempt = live.Recipient.SupportsResume ? new ClassicSendAttempt() : null;
                    return await SendFileAsync((id, file, ct) => SendConnectedAsync(session, live.Recipient, id, file, ct, attempt),
                        path, operation.Token, attempt?.Id);
                }
                if (selection is FileRecipientSelection.WebRtc room)
                    return await SendFileAsync((id, file, ct) => SendInRoomAsync(room.Recipient, id, file, ct),
                        path, operation.Token, null);
                throw new AppOperatorException("file_recipient_no_longer_current", "Choose an authenticated receiver.");
            }
            finally
            {
                lock (_state) _sending = null;
                operation?.Dispose();
                _outbound.Release();
                DraftChanged?.Invoke();
            }
        }
        return AppFileOperator.ExecuteAsync(command, Recipients, Transmit, token);
    }

    private Task<ClassicFileTransferResult> SendConnectedAsync(LanProductControlSession session,
        LanFileRecipient recipient, string id, string path, CancellationToken token, ClassicSendAttempt? attempt)
        => ClassicFileTransferSender.SendToRecipientAsync(session, recipient, id, path,
            recipient.IsUsb ? new TransferProgress(p => ReportProgress(p, "USB · PQC")) : _progress,
            token, _selection.SendSettings, attempt);

    private Task<ClassicFileTransferResult> SendInRoomAsync(WindowsWebRtcFileRecipient recipient,
        string id, string path, CancellationToken token)
        => (_codes ?? throw new InvalidOperationException(_text("FileTransferLiveNoPeers")))
            .SendFileAsync(recipient, id, path, new TransferProgress(ReportWebRtcProgress), token, _selection.SendSettings);

    internal async Task<FileTransferWorkspaceActionResult> SendDraftAsync()
    {
        if (!await _outbound.WaitAsync(0)) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
        string? staging = null;
        CancellationTokenSource? batch = null;
        try
        {
            var account = RequireAccount();
            batch = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _connectionsLifetime.Token);
            Audio.AccountAudioAuthorization epoch;
            IReadOnlyList<DraftFile> files;
            bool confirmRetry;
            lock (_state)
            {
                epoch = _draftAccount ?? throw new InvalidOperationException(_text("FileTransferLiveSignIn"));
                epoch.RequireCurrent();
                files = _draft.Files;
                if (files.Count == 0) throw new InvalidOperationException(_text("FileTransferDraftEmpty"));
                confirmRetry = _draft.NeedsReceiptCheck;
                _sending = batch;
            }
            DraftChanged?.Invoke();
            if (confirmRetry)
            {
                if (!await _selection.ConfirmResendAsync(files[0].Name, batch.Token)) return Result("FileTransferLiveCancelled");
                lock (_state) { epoch.RequireCurrent(); _draft.ConfirmRecipientChecked(); }
            }
            var choice = await _selection.SelectRecipientAsync(_workspace.ConnectedFileRecipients(account), _codes?.FileRecipient, batch.Token);
            if (choice is null) return Result("FileTransferLiveCancelled");
            batch.Token.ThrowIfCancellationRequested();
            if (RequireAccount().NebulaId != account.NebulaId)
                throw new InvalidOperationException(_text("FileTransferLiveSignIn"));
            Func<string, string, CancellationToken, Task<ClassicFileTransferResult>> send;
            bool canResume = false;
            ClassicSendAttempt? attempt = null;
            CancellationToken lifetime = batch.Token;
            void CheckRecipient(string id, string signer)
            {
                epoch.RequireCurrent();
                lock (_state)
                    if (!_draft.Accepts(id, signer)) throw new InvalidOperationException(_text("FileTransferDraftOtherPeer"));
            }
            string deviceId, signerFingerprint;
            switch (choice)
            {
                case FileRecipientSelection.Connected live:
                    var connected = _workspace.RequireConnectedFileRecipient(live.Recipient, account);
                    deviceId = live.Recipient.DeviceId;
                    signerFingerprint = live.Recipient.SignerFingerprint;
                    lifetime = connected.Lifetime;
                    canResume = live.Recipient.SupportsResume;
                    send = (id,path,ct) => SendConnectedAsync(connected, live.Recipient, id, path, ct, attempt);
                    break;
                case FileRecipientSelection.WebRtc online:
                    deviceId = online.Recipient.DeviceId;
                    signerFingerprint = online.Recipient.SignerFingerprint;
                    send = (id,path,ct) => SendInRoomAsync(online.Recipient, id, path, ct);
                    break;
                case FileRecipientSelection.Discovered discovery:
                    CheckRecipient(RemoteControlHandshakeBinding.CanonicalDeviceId(discovery.Candidate.Peer.DeviceId),
                        discovery.Candidate.Peer.PublicKeyFingerprint);
                    batch.Token.ThrowIfCancellationRequested();
                    var session = await ConnectAsync(discovery.Candidate, account);
                    var recipient = session.RequireFileTransferRoute(discovery.Candidate);
                    deviceId = recipient.DeviceId;
                    signerFingerprint = recipient.SignerFingerprint;
                    lifetime = session.Lifetime;
                    canResume = recipient.SupportsResume;
                    send = (id,path,ct) => SendConnectedAsync(session, recipient, id, path, ct, attempt);
                    break;
                default: throw new InvalidOperationException("Unknown file recipient selection.");
            }
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(batch.Token, lifetime);
            CheckRecipient(deviceId, signerFingerprint);
            lock (_state) _draft.Bind(deviceId, signerFingerprint);
            foreach (var file in files)
            {
                epoch.RequireCurrent();
                admission.Token.ThrowIfCancellationRequested();
                using var slot = _selection.TransferSlots is { } slots ? await slots.AcquireAsync(admission.Token) : null;
                admission.Token.ThrowIfCancellationRequested();
                using var power = WindowsPowerKeepAwake.ForFileTransfer(_selection.KeepAwakeDuringTransfer);
                var path = file.Path;
                if (file.IsFolder)
                {
                    SetStatus(_text("FileTransferLivePackaging"));
                    staging = Path.Combine(Path.GetTempPath(), "SkyBridgeTransfer-" + Guid.NewGuid().ToString("N"));
                    path = await FileTransferFolderArchive.CreateAsync(path, staging, admission.Token);
                }
                epoch.RequireCurrent();
                lock (_state)
                {
                    attempt = _draft.Begin(file, canResume);
                    _pausable = file.IsFolder ? null : attempt;
                }
                DraftChanged?.Invoke();
                try { await SendFileAsync(send, path, admission.Token, attempt?.Id); }
                catch (Exception failure) when (!file.IsFolder && attempt is { HasPrefix: true } &&
                    (failure is ClassicFilePausedException || ClassicFileTransferOperation.Interrupted(failure)))
                {
                    lock (_state)
                        if (ReferenceEquals(_draftAccount, epoch) && !batch.IsCancellationRequested)
                            _draft.Retain(file, attempt);
                    throw;
                }
                catch (FileDeliveryUnconfirmedException)
                {
                    lock (_state)
                        if (ReferenceEquals(_draftAccount, epoch)) _draft.MarkDeliveryUnconfirmed(file);
                    throw;
                }
                catch (OperationCanceledException) when (batch.IsCancellationRequested)
                {
                    lock (_state) if (ReferenceEquals(_draftAccount, epoch)) _draft.DropContinuation();
                    throw;
                }
                finally { lock (_state) _pausable = null; }
                lock (_state) _draft.Remove(file);
                DraftChanged?.Invoke();
            }
            return Result("FileTransferLiveCompleted");
        }
        catch (Exception failure)
        {
            SetStatus(failure.Message);
            try { if (staging is not null && Directory.Exists(staging)) Directory.Delete(staging, recursive: true); staging = null; }
            catch (Exception cleanup) { throw new AggregateException("Transfer and selected-folder staging cleanup failed.", failure, cleanup); }
            throw;
        }
        finally
        {
            try { if (staging is not null) Directory.Delete(staging, recursive: true); }
            finally
            {
                lock (_state) _sending = null;
                batch?.Dispose();
                _outbound.Release();
                DraftChanged?.Invoke();
            }
        }
    }

    private async Task<ClassicFileTransferResult> SendFileAsync(Func<string, string, CancellationToken, Task<ClassicFileTransferResult>> send, string path, CancellationToken token, string? originalId)
    {
        var transferId = originalId ?? Guid.NewGuid().ToString("D");
        try
        {
            SetStatus(_text("FileTransferLiveSending"));
            var result = await send(transferId, path, token);
            Complete(transferId, Path.GetFileName(path), result, null);
            return result;
        }
        catch (Exception failure) { Complete(transferId, Path.GetFileName(path), null, failure); throw; }
    }

    private RemoteControlViewerAccount RequireAccount()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Volatile.Read(ref _disconnecting) != 0) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
        return _account() ?? throw new InvalidOperationException(_text("FileTransferLiveSignIn"));
    }

    private async Task<LanProductControlSession> ConnectAsync(DiscoveryBrowserPeerCandidate peer, RemoteControlViewerAccount account)
    {
        if (_listener is null)
        {
            _destinationDirectory = Path.GetFullPath(_selection.DestinationDirectory);
            if (!Directory.Exists(_destinationDirectory)) throw new DirectoryNotFoundException(_text("FileTransferLiveMissingDestination"));
            _listener = new(_workspace.RequireIncomingControlSession, _destinationDirectory, _selection.ApproveIncomingAsync, _progress,
                (metadata, result, failure) => Complete(metadata?.TransferId, metadata?.FileName, result, failure), _lifetime.Token,
                publish: _selection.PublishIncoming, keepAwake: () => _selection.KeepAwakeDuringTransfer, slots: _selection.TransferSlots);
            _listenerObservation = ObserveListenerAsync(_listener);
        }
        if (_listener.Completion.IsCompleted) throw new IOException(_text("FileTransferLiveListenerStopped"));
        SetStatus(_text("FileTransferLiveConnecting"));
        var epoch = _accountEpoch() ?? throw new InvalidOperationException(_text("FileTransferLiveSignIn"));
        epoch.RequireCurrent();
        LanProductControlSession session;
        try
        {
            session = await _workspace.ConnectControlAsync(peer, account, _listener.Port, _connectionsLifetime.Token,
                _selection.CompareLanDeviceAsync, epoch.RequireCurrent);
        }
        catch (FileServiceUnavailableException failure)
        {
            throw new IOException(_text("FileTransferLinuxUnavailable"), failure);
        }
        ObserveConnectedPeer(epoch, session);
        return session;
    }

    internal async Task<LanProductControlSession> ConnectUsbAsync(UsbCableSelection attachment,
        RemoteControlIdentityStore.RememberedPeer peer, Audio.AccountAudioAuthorization epoch, CancellationToken token)
    {
        if (!await _outbound.WaitAsync(0, token)) throw new InvalidOperationException(_text("FileTransferLiveBusy"));
        try
        {
            epoch.RequireCurrent();
            var account = RequireAccount();
            using var scope = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _connectionsLifetime.Token, token);
            scope.CancelAfter(TimeSpan.FromSeconds(130));
            var session = await _workspace.ConnectUsbAsync(attachment, peer, account, epoch.RequireCurrent, scope.Token);
            ObserveConnectedPeer(epoch, session);
            return session;
        }
        finally { _outbound.Release(); }
    }

    private void ObserveConnectedPeer(Audio.AccountAudioAuthorization epoch, LanProductControlSession session)
    {
        bool added;
        lock (_state) added = _connected.Add(session.SessionId);
        if (added)
        {
            _observations.RemoveAll(task => task.IsCompletedSuccessfully);
            _observations.Add(ObserveSessionAsync(session));
            _workspace.AttachMessages(epoch, session);
            _workspace.RecentDevices.Observe(epoch, session.PeerDeviceId, session.PeerHandshakeIdentity.Fingerprint, session.PeerDisplayName, session.Completion);
        }
        SetStatus(_text("FileTransferLiveConnected"));
    }

    private async Task ObserveSessionAsync(LanProductControlSession session)
    {
        var failure = await session.Completion.ConfigureAwait(false);
        lock (_state) _connected.Remove(session.SessionId);
        if (!_lifetime.IsCancellationRequested) SetStatus(failure?.Message ?? _text("FileTransferLiveDisconnected"));
    }

    private async Task ObserveListenerAsync(ClassicFileTransferListener listener)
    {
        try { await listener.Completion.ConfigureAwait(false); }
        catch (Exception failure) { _connectionsLifetime.Cancel(); SetStatus(failure.Message); }
    }

    private void ReportProgress(ClassicFileTransferProgress progress) => ReportProgress(progress, "LAN · PQC");
    private void ReportProgress(ClassicFileTransferProgress progress, string binding)
    {
        bool publish;
        lock (_state)
        {
            _active[progress.TransferId] = new(progress.FileName, progress.Phase ?? (progress.IsIncoming ? "Receiving" : "Sending"),
                $"{progress.Bytes:N0} / {progress.TotalBytes:N0} B", binding, "");
            var now = Environment.TickCount64;
            publish = progress.Phase is not null || now - _lastProgress >= 100 || progress.Bytes == progress.TotalBytes;
            if (publish) _lastProgress = now;
        }
        if (publish) Publish();
    }

    internal void CompleteIncomingWebRtc(ClassicFileMetadata metadata, ClassicFileTransferResult? result, Exception? failure) =>
        Complete(metadata.TransferId, metadata.FileName, result, failure);
    internal void ReportWebRtcProgress(ClassicFileTransferProgress progress) => ReportProgress(progress, "WebRTC · PQC");
    private void Complete(string? transferId, string? name, ClassicFileTransferResult? result, Exception? failure)
    {
        if (failure is ClassicFilePausedException && transferId != null)
        {
            lock (_state) _active.Remove(transferId);
            SetStatus(failure.Message);
            return;
        }
        var item = FileTransferHistoryItem.FromCompletion(transferId, name ?? _text("FileTransferLiveIncoming"),
            result, failure, _text("FileTransferLiveReceiptVerified"));
        lock (_state)
        {
            if (transferId is not null) _active.Remove(transferId);
            _status = failure?.Message ?? _text("FileTransferLiveCompleted");

        }
        _history.Record(item);
        TransferCompleted?.Invoke(item);
        Publish();
    }

    internal FileTransferWorkspaceSnapshot Snapshot()
    {
        lock (_state) return new(DateTimeOffset.UtcNow, _active.Values.ToArray(), _history.Snapshot().Entries,
            [new(_text("FileTransferLiveConnectionLabel"), _connected.Count.ToString(), _text("FileTransferLiveProtocol")),
             new(_text("FileTransferLiveDestinationLabel"), _destinationDirectory ?? _text("FileTransferLiveDestinationPending"), _text("FileTransferLiveReceiptVerified"))]);
    }
    private FileTransferWorkspaceActionResult Result(string key) { SetStatus(_text(key)); return new(_text(key), _text(key), ""); }
    private void SetStatus(string status) { lock (_state) _status = status; Publish(); }
    private void Publish() { var snapshot = Snapshot(); Changed?.Invoke(snapshot, BuildCompletedStatus(snapshot)); }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _lifetime.Cancel();
        _connectionsLifetime.Cancel();
        await _outbound.WaitAsync();
        try
        {
            await StopPassiveOwnerAsync();
            if (_listener is { } listener) { await listener.DisposeAsync(); _listener = null; }
            await _listenerObservation;
            await _workspace.DisconnectControlSessionsAsync();
            await Task.WhenAll(_observations);
            await _history.DrainAsync().ConfigureAwait(false);
            _history.Changed -= Publish;
            _disposed = true;
            _lifetime.Dispose();
            _connectionsLifetime.Dispose();
        }
        finally { _outbound.Release(); }
    }

    private sealed class TransferProgress(Action<ClassicFileTransferProgress> report) : IProgress<ClassicFileTransferProgress>
    { public void Report(ClassicFileTransferProgress value) => report(value); }
}
