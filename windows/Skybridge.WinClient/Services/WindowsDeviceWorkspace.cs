using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.Services;

internal sealed class RemoteControlHostGenerationMismatchException()
    : InvalidOperationException("The remote-control host generation changed.");

/// <summary>Application owner of the existing device identity and native feature sessions.</summary>
[SupportedOSPlatform("windows10.0.19041")]
internal sealed partial class WindowsDeviceWorkspace : IAsyncDisposable
{
    private readonly string _stateDirectory;
    private readonly string _displayName;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly SemaphoreSlim _controlOperations = new(1, 1);
    private readonly SemaphoreSlim _mainOperations = new(1, 1);
    private readonly Dictionary<string, LanProductControlSession> _controlSessions = new(StringComparer.Ordinal);
    private readonly object _stateGate = new();
    private RemoteControlIdentityStore? _identity;
    private WindowsRemoteControlHost? _host;
    private WebRtcDesktopHost? _roomHost;
    private Action<WindowsRemoteControlHostStatus>? _hostStatusHandler;
    private CancellationTokenSource? _hostCancellation;
    private Task _hostObservation = Task.CompletedTask;
    private long _generation;
    private volatile bool _disposed;
    private Audio.AudioReceiveHost? _audioReceiveHost;
    private LanProductControlListener? _mainListener;
    private RemoteControlNetworkInterface? _mainNetwork;
    private LanProductControlListener? _audioFileListener;
    internal Audio.AudioOriginalFileReceiveRegistry OriginalAudioFiles { get; }
    private WindowsRemoteControlAdvertisement? _mainAdvertisement, _transferAdvertisement;
    private Task<Exception?> _mainObservation = Task.FromResult<Exception?>(null);
    private bool _mainStarting;
    private bool _fileMain;
    internal Task<Exception?> IncomingMainEnded { get { lock (_stateGate) return _mainObservation; } }
    internal bool HasFileMain { get { lock (_stateGate) return _fileMain && (_mainListener != null || _mainStarting); } }

    internal bool HasIncomingMain { get { lock (_stateGate) return _mainStarting || _mainListener is not null || _audioFileListener is not null; } }
    internal LanProductListenerSnapshot? ReadIncomingMain()
    {
        lock (_stateGate)
        {
            var state = _mainListener?.ReadSnapshot();
            return state is not null && _mainObservation.IsCompletedSuccessfully && _mainObservation.Result is { } error
                ? state with { Failure = error } : state;
        }
    }

    internal LanConnectionInfoPublication PrepareIncomingMainConnectionInfo()
    {
        lock (_stateGate)
        {
            var listener = _mainListener ?? throw new InvalidOperationException("Enable reception before copying connection information.");
            var identity = _identity ?? throw new InvalidOperationException("The local device identity is unavailable.");
            var network = _mainNetwork ?? throw new InvalidOperationException("No current MAIN network.");
            return new(identity.PublicMaterial,
                async token => (await OperatorNetworkInterfacesAsync(token).ConfigureAwait(false)).Contains(network), () =>
            {
                lock (_stateGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_mainStarting || !ReferenceEquals(listener, _mainListener) || !ReferenceEquals(identity, _identity))
                        throw new InvalidOperationException("The MAIN listener owner changed.");
                    identity.RequireCurrentMode();
                    var endpoint = (IPEndPoint)listener.RequireLiveListener().LocalEndpoint;
                    if (!endpoint.Address.Equals(network.Address))
                        throw new InvalidOperationException("The MAIN listener no longer uses the selected address.");
                    return endpoint;
                }
            });
        }
    }

    internal async Task StartIncomingMainAsync(RemoteControlNetworkInterface selected,
        RemoteControlViewerAccount account, Audio.AccountAudioAuthorization authorization,
        ILanPibApprovalPresenter pairingApproval, CancellationToken token, TcpListener? transferListener = null)
    {
        ArgumentNullException.ThrowIfNull(selected); ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(pairingApproval);
        await _mainOperations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this); authorization.RequireCurrent();
            if (_mainListener is not null || _audioFileListener is not null) throw new InvalidOperationException("Stop the current LAN receiver before enabling a different receive mode.");
            lock (_stateGate) { _mainStarting = true; _fileMain = transferListener != null; }
            RemoteControlIdentityStore identity;
            await _operations.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _identity = await OpenIdentityLockedAsync(token).ConfigureAwait(false);
                identity = _identity;
            }
            finally { _operations.Release(); }
            var networks = await OperatorNetworkInterfacesAsync(token).ConfigureAwait(false);
            if (!networks.Contains(selected)) throw new InvalidOperationException("The selected local network changed. Refresh it before receiving.");
            authorization.RequireCurrent();
            var material = identity.PublicMaterial;
            var local = new RemoteControlSecurityIdentity(account.AccountDisplayName, account.NebulaId, material.DeviceId, material.DeviceName);
            local.Validate();
            var osVersion = QPeriaptPeerPlatform.WindowsAppVersion(Environment.OSVersion.Version);
            var refresh = identity.CreateKemRefreshResponder(authorization.RequireCurrent, osVersion, transferListener != null);
            var pairing = identity.CreatePibResponder(pairingApproval, authorization.RequireCurrent, transferListener != null);
            LanProductControlListener? audioListener = null;
            ushort filePort;
            if (transferListener != null)
            {
                if (!transferListener.Server.IsBound || transferListener.LocalEndpoint is not IPEndPoint endpoint ||
                    !endpoint.Address.Equals(selected.Address)) throw new InvalidDataException("The file receiver is not listening on the selected interface.");
                filePort = checked((ushort)endpoint.Port);
            }
            else
            {
                audioListener = new LanProductControlListener((client, cancellation) =>
                    OriginalAudioFiles.ReceiveAsync(client, RequireIncomingControlSession, cancellation),
                    () => !_disposed && authorization.IsCurrent);
                lock (_stateGate) _audioFileListener = audioListener;
                try
                {
                    var privateDirectory = Path.Combine(_stateDirectory, "audio-playback");
                    Directory.CreateDirectory(privateDirectory);
                    audioListener.Start(selected.Address, token);
                    OriginalAudioFiles.Bind(audioListener, privateDirectory);
                    filePort = checked((ushort)((IPEndPoint)audioListener.RequireLiveListener().LocalEndpoint).Port);
                }
                catch (Exception startFailure)
                {
                    try { await ReleaseIncomingMainAsync().ConfigureAwait(false); }
                    catch (Exception cleanup) { throw new AggregateException("Audio file listener start and cleanup failed.", startFailure, cleanup); }
                    throw;
                }
            }
            var listener = new LanProductControlListener((client, cancellation) =>
                RunIncomingMainPeerAsync(client, identity, local, material, refresh, pairing, authorization, filePort, transferListener != null, cancellation),
                () => !_disposed && authorization.IsCurrent);
            var advertisement = new WindowsRemoteControlAdvertisement();
            lock (_stateGate) { _mainListener = listener; _mainNetwork = selected; _mainAdvertisement = advertisement; }
            try
            {
                listener.Start(selected.Address, token);
                var socket = listener.RequireLiveListener();
                var port = ((IPEndPoint)socket.LocalEndpoint).Port;
                var baseFields = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["version"] = "2", ["deviceId"] = material.DeviceId,
                    ["pubKeyFP"] = material.ProtocolPublicKeyFingerprint, ["platform"] = "windows"
                };
                var options = new WindowsRemoteControlAdvertisementOptions(material.DeviceName,
                    WindowsDnsSdAdvertisementBackend.GetLocalHostName(), selected.Address, port, selected.InterfaceIndex,
                    baseFields, WindowsProductAdvertisementService.MainControl);
                await advertisement.StartAsync(socket, options, token).ConfigureAwait(false);
                WindowsRemoteControlAdvertisement? fileAdvertisement = null;
                if (transferListener != null)
                {
                    fileAdvertisement = new WindowsRemoteControlAdvertisement();
                    lock (_stateGate) _transferAdvertisement = fileAdvertisement;
                    var fileOptions = new WindowsRemoteControlAdvertisementOptions(options.InstanceName, options.HostName,
                        selected.Address, filePort, selected.InterfaceIndex, baseFields, WindowsProductAdvertisementService.FileTransfer);
                    await fileAdvertisement.StartAsync(transferListener, fileOptions, token).ConfigureAwait(false);
                }
                authorization.RequireCurrent(); token.ThrowIfCancellationRequested();
                _mainObservation = ObserveIncomingMainEndAsync(listener, audioListener, advertisement, fileAdvertisement);
            }
            catch (Exception startFailure)
            {
                try { await ReleaseIncomingMainAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("MAIN listener start and cleanup failed.", startFailure, cleanup); }
                throw;
            }
        }
        finally
        {
            lock (_stateGate) _mainStarting = false;
            _mainOperations.Release();
        }
    }

    internal async Task StopIncomingMainAsync(bool? filesOnly = null)
    {
        await _mainOperations.WaitAsync().ConfigureAwait(false);
        try { if (filesOnly == null || filesOnly == _fileMain) await ReleaseIncomingMainAsync().ConfigureAwait(false); }
        finally { _mainOperations.Release(); }
    }
    private async Task ReleaseIncomingMainAsync()
    {
        var failures = new List<Exception>();
        Task? fileStop = null;
        var fileListener = _audioFileListener;
        if (fileListener is not null)
        {
            try { OriginalAudioFiles.Unbind(fileListener); } catch (Exception error) { failures.Add(error); }
            fileStop = fileListener.StopAsync(); // Cancel file sockets before awaiting MAIN's playback drain.
        }
        if (_mainListener is { } listener)
        {
            try
            {
                await listener.StopWithPublicationAsync(() => Task.WhenAll(_mainAdvertisement?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                    _transferAdvertisement?.DisposeAsync().AsTask() ?? Task.CompletedTask)).ConfigureAwait(false);
                await listener.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) { failures.Add(error); }
        }
        if (fileStop is not null)
        {
            try { await fileStop.ConfigureAwait(false); await fileListener!.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { failures.Add(error); }
        }
        var observation = await _mainObservation.ConfigureAwait(false);
        if (observation is not null && !failures.Contains(observation)) failures.Add(observation);
        // An observed operational error is reported once; actual unconfirmed owners
        // still throw from their DisposeAsync on every subsequent cleanup attempt.
        _mainObservation = Task.FromResult<Exception?>(null);
        if (failures.Count != 0) throw new AggregateException("Incoming MAIN could not fully stop.", failures);
        lock (_stateGate) { _mainListener = null; _mainNetwork = null; _audioFileListener = null; _mainAdvertisement = null; _transferAdvertisement = null; }
    }
    private async Task<Exception?> ObserveIncomingMainEndAsync(LanProductControlListener listener, LanProductControlListener? fileListener,
        WindowsRemoteControlAdvertisement advertisement, WindowsRemoteControlAdvertisement? fileAdvertisement)
    {
        await Task.WhenAny(listener.NetworkEnded, fileListener?.NetworkEnded ?? listener.NetworkEnded).ConfigureAwait(false);
        var errors = new List<Exception>();
        if (fileListener != null)
            try { OriginalAudioFiles.Unbind(fileListener); } catch (Exception error) { errors.Add(error); }
        var fileStop = fileListener?.StopAsync() ?? Task.CompletedTask;
        var mainStop = listener.StopWithPublicationAsync(() => Task.WhenAll(advertisement.StopAsync(), fileAdvertisement?.StopAsync() ?? Task.CompletedTask));
        foreach (var stopping in new[] { fileStop, mainStop })
            try { await stopping.ConfigureAwait(false); } catch (Exception error) { errors.Add(error); }
        return errors.Count switch { 0 => null, 1 => errors[0], _ => new AggregateException("Audio listener teardown failed.", errors) };
    }

    private async Task RunIncomingMainPeerAsync(TcpClient client, RemoteControlIdentityStore identity,
        RemoteControlSecurityIdentity local, RemoteControlPairingMaterial material,
        SignedLanKemRefreshResponder refresh, LanPibResponder pairing,
        Audio.AccountAudioAuthorization authorization, ushort filePort, bool filesOnly, CancellationToken token)
    {
        LanProductControlSession? session = null;
        bool registered = false;
        Exception? failure = null;
        try
        {
            authorization.RequireCurrent();
            var accepted = await LanProductControlResponder.AcceptWithBootstrapAsync(client, local, material,
                () => { authorization.RequireCurrent(); return filesOnly ? identity.FileTransferPeers : identity.TrustedPeers; },
                () => { authorization.RequireCurrent(); return identity.CreateCryptoProvider(); }, filePort, token, refresh, pairing,
                advertiseGeneralFiles: filesOnly).ConfigureAwait(false);
            if (accepted is LanIncomingControlResult.KemRefreshCompleted or LanIncomingControlResult.PairingExchangeCompleted) return;
            session = accepted is LanIncomingControlResult.Main main ? main.Session
                : throw new InvalidOperationException("Unknown incoming MAIN admission result.");
            await _controlOperations.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this); authorization.RequireCurrent();
                if (!session.IsReady) throw new IOException("Incoming MAIN ended before registration.");
                if (_controlSessions.ContainsKey(session.PeerDeviceId))
                    throw new InvalidOperationException("An existing device owner must disconnect before replacement.");
                if (_controlSessions.Count >= LanProductControlListener.MaximumConnections)
                    throw new InvalidOperationException("Eight device sessions are already open.");
                lock (_stateGate) _controlSessions.Add(session.PeerDeviceId, session);
                registered = true;
                AttachMessages(authorization, session);
                RecentDevices.Observe(authorization, session.PeerDeviceId, session.PeerHandshakeIdentity.Fingerprint, session.PeerDisplayName, session.Completion);
                if (!filesOnly && _audioReceiveHost is { } audio) await audio.AttachAsync(session, token).ConfigureAwait(false);
            }
            finally { _controlOperations.Release(); }
            var ended = await session.Completion.ConfigureAwait(false);
            if (ended is not null) throw new IOException("Incoming MAIN ended with a peer failure.", ended);
        }
        catch (Exception error) { failure = error; }
        if (session is not null)
        {
            await _controlOperations.WaitAsync().ConfigureAwait(false);
            try
            {
                if (registered && !filesOnly && _audioReceiveHost is { } audio)
                {
                    try { await audio.DetachAsync(session).ConfigureAwait(false); }
                    catch (Exception error) when (!audio.OwnsSession(session))
                    {
                        // Detach may report a terminal operation error after actual
                        // release. Preserve it, but do not invent an unreleased owner.
                        failure = failure is null ? error : new AggregateException(failure, error);
                    }
                }
                await session.DisposeAsync().ConfigureAwait(false);
                if (registered) lock (_stateGate)
                    if (_controlSessions.TryGetValue(session.PeerDeviceId, out var current) && ReferenceEquals(current, session))
                        _controlSessions.Remove(session.PeerDeviceId);
            }
            catch (Exception cleanup)
            {
                throw new LanIncomingPeerCleanupException(session, failure is null ? cleanup : new AggregateException(failure, cleanup));
            }
            finally { _controlOperations.Release(); }
        }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal void ConfigureAudioReception(Audio.AudioReceiveHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_audioReceiveHost is not null || _controlSessions.Count != 0)
                throw new InvalidOperationException("Configure audio reception before establishing device sessions.");
            _audioReceiveHost = host;
        }
    }

    public bool HasHost
    {
        get { lock (_stateGate) return _host is not null; }
    }

    public long CurrentGeneration => Interlocked.Read(ref _generation);

    internal (long Generation, bool Enabled, WindowsRemoteControlHostStatus? Status) ReadOperatorHost()
    {
        lock (_stateGate) return (CurrentGeneration, _host is not null, _host?.CurrentStatus);
    }

    internal static Task<IReadOnlyList<RemoteControlNetworkInterface>> OperatorNetworkInterfacesAsync(CancellationToken token)
        => Task.Run(ReadNetworkInterfaces, token);

    internal async Task StopOperatorHostAsync(long expectedGeneration, CancellationToken token)
    {
        await _operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (CurrentGeneration != expectedGeneration)
                throw new RemoteControlHostGenerationMismatchException();
            if (_host is { } host)
            {
                lock (_stateGate) _hostCancellation?.Cancel();
                await host.StopAsync().ConfigureAwait(false);
                await ReleaseHostAsync(host).ConfigureAwait(false);
            }
        }
        finally { _operations.Release(); }
    }

    private readonly Func<string>? _readPqcMode;
    private readonly Func<DesktopStreamPreferences> _desktopPreferences = () => DesktopStreamPreferences.Default;

    private readonly SettingsService? _desktopSettings;
    internal event EventHandler<SettingsChangedEventArgs> DesktopPreferencesChanged
    {
        add { if (_desktopSettings is not null) _desktopSettings.SettingsChanged += value; }
        remove { if (_desktopSettings is not null) _desktopSettings.SettingsChanged -= value; }
    }

    internal CancellationToken RemoteAudioPermission => _desktopSettings?.RemoteAudioPermission ?? new CancellationToken(true);
    internal CancellationToken RoomScreenPermission => _desktopSettings?.RoomScreenPermission ?? new CancellationToken(true);

    internal DesktopStreamPreferences DesktopPreferences() => _desktopPreferences();
    internal DesktopPointerPreferences PointerPreferences() =>
        _desktopSettings is { } settings ? settings.RequirePointerPreferences() : _desktopPreferences().Pointer;

    internal RemoteClipboardHub? RemoteClipboard { get; init; }

    internal WindowsDeviceWorkspace(SettingsService settings) : this()
    {
        _readPqcMode = settings.RequirePqcMode;
        _desktopPreferences = settings.RequireDesktopPreferences;
        _desktopSettings = settings;
    }

    public WindowsDeviceWorkspace()
        : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkyBridge", "remote-control"), Environment.MachineName)
    {
    }

    internal WindowsDeviceWorkspace(string stateDirectory, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        _stateDirectory = stateDirectory;
        OriginalAudioFiles = new(Path.Combine(stateDirectory, "audio-playback"));
        _displayName = displayName;
    }

    public event Action<RemoteControlHostWorkspaceStatus>? StatusChanged;

    internal Task<ProductPeerAuthentication> PrepareViewerAuthenticationAsync(DiscoveryBrowserPeerCandidate candidate,
        RemoteControlViewerAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(account);
        var endpoint = candidate.Routes.RemoteDesktop
            ?? throw new InvalidOperationException("The selected device has no resolved remote-desktop route.");
        return PreparePeerAuthenticationAsync(candidate, account, endpoint, cancellationToken);
    }

    internal Task<ProductPeerAuthentication> PrepareControlAuthenticationAsync(DiscoveryBrowserPeerCandidate candidate,
        RemoteControlViewerAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(account);
        var endpoint = candidate.Routes.Control
            ?? throw new InvalidOperationException("The selected device has no resolved product-control route.");
        return PreparePeerAuthenticationAsync(candidate, account, endpoint, cancellationToken);
    }

    internal async Task<LanProductControlSession> ConnectControlAsync(DiscoveryBrowserPeerCandidate candidate,
        RemoteControlViewerAccount account, ushort? localFileTransferPort, CancellationToken cancellationToken,
        Func<string, string, CancellationToken, Task<bool>>? compareFilePeer = null, Action? requireCurrent = null,
        Messaging.FollowApproval? automatic = null)
    {
        if (automatic is not null)
        {
            if (localFileTransferPort is not null || compareFilePeer is not null || !automatic.Matches(candidate))
                throw new UnauthorizedAccessException("Background route does not match the selected device.");
            requireCurrent = automatic.RequireCurrent;
        }
        await _controlOperations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            requireCurrent?.Invoke(); cancellationToken.ThrowIfCancellationRequested();
            var deviceId = RemoteControlHandshakeBinding.CanonicalDeviceId(candidate.Peer.DeviceId);
            await RetireInactiveSessionsAsync().ConfigureAwait(false);
            if (automatic is null)
                await RetireBackgroundLockedAsync(s => s.Peer.Id == deviceId).ConfigureAwait(false);
            if (_controlSessions.TryGetValue(deviceId, out var existing))
            {
                if (automatic is not null)
                {
                    if (!existing.OwnsMessages(automatic.Mailbox) || !existing.IsReady)
                        throw new UnauthorizedAccessException("An existing MAIN belongs to a different peer or account.");
                    automatic.RequireCurrent();
                    return existing;
                }
                // Reuse only if the currently selected identity and both routes still
                // belong to this exact session. Route changes require an explicit disconnect.
                await existing.ResolveFileRecipientAsync(candidate, cancellationToken).ConfigureAwait(false);
                requireCurrent?.Invoke();
                return existing;
            }
            if (_controlSessions.Count >= 8) throw new InvalidOperationException("Eight device sessions are already open. Disconnect before adding another.");
            ProductPeerAuthentication authority;
            if (compareFilePeer == null && automatic is null) authority = await PrepareControlAuthenticationAsync(candidate, account, cancellationToken).ConfigureAwait(false);
            else
            {
                ArgumentNullException.ThrowIfNull(requireCurrent);
                var route = candidate.Routes.Control ?? throw new InvalidOperationException("The selected device has no resolved control route.");
                var identity = await GetConnectionIdentityAsync(cancellationToken).ConfigureAwait(false);
                var plan = await identity.PrepareLanFilePeerAsync(candidate.Peer.DeviceId, candidate.Peer.PublicKeyFingerprint,
                    route, compareFilePeer, requireCurrent, cancellationToken).ConfigureAwait(false);
                requireCurrent(); cancellationToken.ThrowIfCancellationRequested();
                var local = identity.PublicMaterial;
                var accountDevice = new RemoteControlSecurityIdentity(account.AccountDisplayName, account.NebulaId, local.DeviceId, local.DeviceName);
                accountDevice.Validate();
                var retirement = identity.Retirement(plan.Peer.DeviceId, plan.Peer.ProtocolPublicKeyFingerprint);
                authority = new(route, new(plan.Peer.DeviceId, plan.Peer.ProtocolPublicKeyFingerprint),
                    identity.CreateFileInitiator(plan), accountDevice, local, retirement);
            }
            var session = await LanProductControlSession.ConnectAsync(authority, localFileTransferPort, cancellationToken).ConfigureAwait(false);
            try
            {
                if (compareFilePeer is not null)
                    await session.ResolveFileRecipientAsync(candidate, cancellationToken).ConfigureAwait(false);
                requireCurrent?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                if (automatic is not null) session.StartAutomatic(automatic);
            }
            catch (Exception failure)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException("File connection admission and cleanup failed.", failure, cleanup); }
                throw;
            }
            lock (_stateGate) _controlSessions.Add(deviceId, session);
            // The registered session remains owned even if feature startup fails;
            // explicit disconnect must drain any actual consumer before removal.
            if (compareFilePeer == null && automatic is null && _audioReceiveHost is { } receiver) await receiver.AttachAsync(session, cancellationToken).ConfigureAwait(false);
            return session;
        }
        finally { _controlOperations.Release(); }
    }

    private async Task RetireInactiveSessionsAsync()
    {
        foreach (var stale in _controlSessions.Where(entry => !entry.Value.IsReady).ToArray())
        {
            if (_audioReceiveHost is { } audio) await audio.DetachAsync(stale.Value).ConfigureAwait(false);
            await stale.Value.DisposeAsync().ConfigureAwait(false);
            lock (_stateGate) _controlSessions.Remove(stale.Key);
        }
    }

    internal async Task<LanProductControlSession> ConnectUsbAsync(UsbCableSelection attachment,
        RemoteControlIdentityStore.RememberedPeer selected, RemoteControlViewerAccount account, Action requireCurrent, CancellationToken token)
    {
        await _controlOperations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            requireCurrent();
            var id = RemoteControlHandshakeBinding.CanonicalDeviceId(selected.Id);
            await RetireInactiveSessionsAsync().ConfigureAwait(false);
            await RetireBackgroundLockedAsync(s => s.Peer.Id == id).ConfigureAwait(false);
            if (_controlSessions.ContainsKey(id))
                throw new InvalidOperationException("Disconnect this device's existing connection before switching to USB.");
            if (_controlSessions.Count >= 8) throw new InvalidOperationException("Eight device sessions are already open.");
            var identity = await GetConnectionIdentityAsync(token).ConfigureAwait(false);
            identity.RequireEnrollment(selected);
            identity.RequirePairedCablePeer(id, selected.Fingerprint);
            requireCurrent();
            var cable = await NativeUsbCable.AttachAsync(attachment, id, selected.Fingerprint, token).ConfigureAwait(false);
            LanProductControlSession? session = null;
            bool registered = false;
            try
            {
                var plan = await identity.PrepareUsbPeerAsync(id, selected.Fingerprint, cable, requireCurrent, token).ConfigureAwait(false);
                var local = identity.PublicMaterial;
                var accountDevice = new RemoteControlSecurityIdentity(account.AccountDisplayName, account.NebulaId, local.DeviceId, local.DeviceName);
                accountDevice.Validate();
                session = await LanProductControlSession.ConnectUsbAsync(cable, identity, plan, accountDevice, requireCurrent, token).ConfigureAwait(false);
                lock (_stateGate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    token.ThrowIfCancellationRequested();
                    requireCurrent();
                    if (!session.IsUsb || session.PeerDeviceId != id || session.PeerHandshakeIdentity.Fingerprint != selected.Fingerprint)
                        throw new InvalidDataException("The authenticated USB identity changed during connection.");
                    _controlSessions.Add(id, session);
                    registered = true;
                }
                if (_audioReceiveHost is { } receiver) await receiver.AttachAsync(session, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                requireCurrent();
                if (!session.IsReady) throw new IOException("USB disconnected before feature activation completed.");
                return session;
            }
            catch (Exception failure)
            {
                try
                {
                    if (session is not null && registered) await ReleaseControlSessionAsync(session).ConfigureAwait(false);
                    else if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
                    else cable.Dispose();
                }
                catch (Exception cleanup) { throw new AggregateException("USB connection and cleanup failed.", failure, cleanup); }
                throw;
            }
        }
        finally { _controlOperations.Release(); }
    }

    internal async Task MaintainPairingAsync(Audio.AccountAudioAuthorization owner,
        RemoteControlIdentityStore.RememberedPeer selected, RemoteControlIdentityStore.PairingAction action, CancellationToken token)
    {
        owner.RequireCurrent();
        await _controlOperations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var identity = await GetConnectionIdentityAsync(token).ConfigureAwait(false);
            void RequireCurrent()
            {
                owner.RequireCurrent();
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!ReferenceEquals(_identity, identity)) throw new UnauthorizedAccessException("Device identity changed.");
            }
            await Task.Run(() => identity.MaintainPairing(selected, action, RequireCurrent, token), token).ConfigureAwait(false);
            if (action != RemoteControlIdentityStore.PairingAction.Forget) return;
            RecentDevices.Forget(selected);
            _messagePermissions.TryRemove(Messaging.DeviceMailbox.GrantScope(owner, new Messaging.MessagePeer(selected)), out _);
            if (_controlSessions.TryGetValue(selected.Id, out var session) &&
                session.PeerHandshakeIdentity.Fingerprint == selected.Fingerprint)
                await ReleaseControlSessionAsync(session).ConfigureAwait(false);
        }
        finally { _controlOperations.Release(); }
    }

    internal async Task DisconnectUsbAsync(LanProductControlSession session)
    {
        if (!session.IsUsb) throw new InvalidOperationException("This is not a USB session.");
        await _controlOperations.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateGate)
                if (!_controlSessions.TryGetValue(session.PeerDeviceId, out var current) || !ReferenceEquals(current, session)) return;
            await ReleaseControlSessionAsync(session).ConfigureAwait(false);
        }
        finally { _controlOperations.Release(); }
    }

    // Called only under _controlOperations. Keep the registered owner when a
    // native close is uncertain. A drained listener failure still reaches the
    // caller, but cannot strand an otherwise releasable USB connection.
    private async Task ReleaseControlSessionAsync(LanProductControlSession session)
    {
        Exception? audioFailure = null;
        if (_audioReceiveHost is { } audio)
        {
            try { await audio.DetachAsync(session).ConfigureAwait(false); }
            catch (Exception failure) when (!audio.OwnsSession(session)) { audioFailure = failure; }
        }
        try { await session.DisposeAsync().ConfigureAwait(false); }
        catch (Exception cleanup) when (audioFailure is not null)
        { throw new AggregateException("Device audio and transport cleanup failed.", audioFailure, cleanup); }
        lock (_stateGate)
            if (_controlSessions.TryGetValue(session.PeerDeviceId, out var current) && ReferenceEquals(current, session))
                _controlSessions.Remove(session.PeerDeviceId);
        if (audioFailure is not null) throw new IOException("Device audio listener failed.", audioFailure);
    }

    internal IReadOnlyList<LanFileRecipient> ConnectedFileRecipients(RemoteControlViewerAccount account)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _controlSessions.Values.Where(s => s.Automatic is null && s.LocalIdentity.NebulaId == account.NebulaId)
                .Select(s => s.CurrentFileRecipient()).OfType<LanFileRecipient>().ToArray();
        }
    }

    internal LanProductControlSession RequireConnectedFileRecipient(LanFileRecipient selected, RemoteControlViewerAccount account)
    {
        lock (_stateGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_controlSessions.TryGetValue(selected.DeviceId, out var session) || session.Automatic is not null ||
                session.LocalIdentity.NebulaId != account.NebulaId)
                throw new InvalidOperationException("The selected file receiver is no longer connected to this account.");
            session.RequireFileRecipient(selected);
            return session;
        }
    }

    internal LanProductControlSession RequireIncomingControlSession(string deviceId)
    {
        lock (_stateGate)
        {
            if (_disposed || !_controlSessions.TryGetValue(RemoteControlHandshakeBinding.CanonicalDeviceId(deviceId), out var session) ||
                !session.IsReady || session.Automatic is not null)
                throw new InvalidDataException("This sender does not have an established device session.");
            return session;
        }
    }

    internal async Task DisconnectControlSessionsAsync()
    {
        await _controlOperations.WaitAsync().ConfigureAwait(false);
        try
        {
            var failures = new List<Exception>();
            foreach (var entry in _controlSessions.ToArray())
            {
                try
                {
                    if (_audioReceiveHost is { } audio) await audio.DetachAsync(entry.Value).ConfigureAwait(false);
                    await entry.Value.DisposeAsync().ConfigureAwait(false);
                    lock (_stateGate) _controlSessions.Remove(entry.Key);
                }
                catch (Exception failure) { failures.Add(failure); }
            }
            if (failures.Count > 0) throw new AggregateException("Device sessions could not be fully released.", failures);
        }
        finally { _controlOperations.Release(); }
    }

    private async Task<ProductPeerAuthentication> PreparePeerAuthenticationAsync(DiscoveryBrowserPeerCandidate candidate,
        RemoteControlViewerAccount account, DiscoveryPeerEndpoint endpoint, CancellationToken cancellationToken)
    {
        var identity = await GetConnectionIdentityAsync(cancellationToken).ConfigureAwait(false);
        var local = identity.PublicMaterial;
        var localIdentity = new RemoteControlSecurityIdentity(account.AccountDisplayName, account.NebulaId, local.DeviceId, local.DeviceName);
        localIdentity.Validate();
        var peer = new ProductHandshakePeerContext(RemoteControlHandshakeBinding.CanonicalDeviceId(candidate.Peer.DeviceId),
            candidate.Peer.PublicKeyFingerprint);
        var retirement = identity.Retirement(peer.PeerDeviceId, peer.PeerPublicKeyFingerprint);
        // Wait for network I/O outside the workspace lifecycle lock.
        var crypto = await identity.PrepareTrustedInitiatorAsync(candidate.Peer.DeviceId, candidate.Peer.PublicKeyFingerprint,
            candidate.Routes.Control, cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            retirement.ThrowIfCancellationRequested();
            return new(endpoint, peer, crypto, localIdentity, local, retirement);
        }
        catch
        {
            crypto.Dispose();
            throw;
        }
    }

    internal async Task<CurrentPathProtocolIdentityBinding> AccountIdentityAsync(CancellationToken cancellationToken)
    {
        var material = (await GetConnectionIdentityAsync(cancellationToken).ConfigureAwait(false)).PublicMaterial;
        return new CurrentPathProtocolIdentityBinding(material.DeviceId, CurrentPathProtocolSigningAlgorithm.MLDsa65,
            material.ProtocolPublicKey, material.ProtocolPublicKeyFingerprint);
    }

    internal RecentDeviceConnections RecentDevices { get; } = new();
    internal event Action? RememberedPeersChanged;
    private void OnRememberedPeersChanged() => RememberedPeersChanged?.Invoke();

    // Caller owns _operations. Reuse the live protected store for both sessions and presentation.
    private async Task<RemoteControlIdentityStore> OpenIdentityLockedAsync(CancellationToken token)
    {
        if (_identity is null)
        {
            _identity = await RemoteControlIdentityStore.LoadOrCreateAsync(_stateDirectory, _displayName,
                new DpapiSessionProtector(), AtomicSessionFileCommitter.Instance, token, _readPqcMode).ConfigureAwait(false);
            _identity.RememberedPeersChanged += OnRememberedPeersChanged;
        }
        return _identity;
    }

    internal async Task<IReadOnlyList<RemoteControlIdentityStore.RememberedPeer>> ReadRememberedPeersAsync(CancellationToken token)
    {
        await _operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _identity is null
                ? await RemoteControlIdentityStore.ReadSavedPeersAsync(_stateDirectory, _displayName, token).ConfigureAwait(false)
                : _identity.RememberedPeers();
        }
        finally { _operations.Release(); }
    }

    internal async Task<RemoteControlIdentityStore> GetConnectionIdentityAsync(CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _identity = await OpenIdentityLockedAsync(cancellationToken).ConfigureAwait(false);
            return _identity;
        }
        finally { _operations.Release(); }
    }

    public async Task<RemoteControlHostPreparation> PrepareAsync(CancellationToken cancellationToken = default)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _identity = await OpenIdentityLockedAsync(cancellationToken).ConfigureAwait(false);
            return await BuildPreparationAsync(_identity, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public async Task<RemoteControlHostPreparation> ImportTrustedPeerAsync(RemoteControlPairingMaterial material, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(material);
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_host is not null || _roomHost is not null || HasIncomingMain)
            {
                throw new InvalidOperationException("Stop incoming connections before changing the trusted peer list.");
            }

            _identity = await OpenIdentityLockedAsync(cancellationToken).ConfigureAwait(false);
            // Complete fallible network discovery before committing authority. A
            // later adapter failure must not report an already trusted peer as unimported.
            var preparation = await BuildPreparationAsync(_identity, cancellationToken).ConfigureAwait(false);
            await _identity.ImportTrustedPeerAsync(material, cancellationToken).ConfigureAwait(false);
            return preparation with { TrustedDeviceNames = _identity.TrustedMaterials.Select(peer => peer.DeviceName).ToArray() };
        }
        finally
        {
            _operations.Release();
        }
    }

    // LAN has its own two-viewer handoff coordinator. A room speaks a
    // different input protocol and cannot participate in that handoff.
    // Acquire the local screen once, without holding _operations during UI.
    internal async Task ShareInRoomAsync(WebRtcDesktopHost host, CancellationToken token)
    {
        await _operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_host is not null || _roomHost is not null)
                throw new InvalidOperationException("Finish the current desktop share first.");
            _roomHost = host;
        }
        finally { _operations.Release(); }
        try { await host.RunAsync(token).ConfigureAwait(false); }
        finally
        {
            await _operations.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!host.HasNativeOwner && ReferenceEquals(_roomHost, host)) _roomHost = null;
            }
            finally { _operations.Release(); }
        }
    }

    // Called only after ShareInRoomAsync has returned. A failed release
    // retains the native owner and excludes replacement shares.
    internal async Task FinishRoomShareAsync(WebRtcDesktopHost host)
    {
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_roomHost, host)) return;
            await host.CleanupAsync().ConfigureAwait(false);
            _roomHost = null;
        }
        finally { _operations.Release(); }
    }

    public async Task StartAsync(RemoteControlNetworkInterface selectedInterface, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedInterface);
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_host is not null || _roomHost is not null)
            {
                throw new InvalidOperationException("Remote control already owns a host. Stop it before starting another.");
            }

            var identity = _identity ?? throw new InvalidOperationException("Remote-control identity has not been prepared.");
            if (identity.TrustedMaterials.Count == 0)
            {
                throw new InvalidOperationException("Import a trusted controller before enabling remote control.");
            }

            var networks = await Task.Run(ReadNetworkInterfaces, cancellationToken).ConfigureAwait(false);
            if (!networks.Contains(selectedInterface))
            {
                throw new InvalidOperationException("The selected network is no longer available. Refresh and select the connected network again.");
            }

            var host = new WindowsRemoteControlHost(identity, RemoteClipboard, DesktopPreferences, () => RemoteAudioPermission);
            var generation = Interlocked.Increment(ref _generation);
            Action<WindowsRemoteControlHostStatus> handler = status =>
            {
                lock (_stateGate)
                {
                    if (!ReferenceEquals(_host, host)) return;
                }

                StatusChanged?.Invoke(new RemoteControlHostWorkspaceStatus(generation, status));
            };
            CancellationTokenSource hostCancellation;
            lock (_stateGate)
            {
                hostCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _hostCancellation = hostCancellation;
                _host = host;
                _hostStatusHandler = handler;
            }

            host.StatusChanged += handler;
            try
            {
                await host.StartAsync(selectedInterface.Address, selectedInterface.InterfaceIndex, hostCancellation.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                _hostObservation = ObserveHostCompletionAsync(host, generation, hostCancellation.Token);
            }
            catch (Exception startError)
            {
                try
                {
                    await ReleaseHostAsync(host).ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    throw new AggregateException("Remote-control start and cleanup failed.", startError, cleanupError);
                }

                throw;
            }
        }
        finally
        {
            _operations.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateGate)
        {
            _hostCancellation?.Cancel();
        }

        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_host is { } host)
            {
                await host.StopAsync().ConfigureAwait(false);
                await ReleaseHostAsync(host).ConfigureAwait(false);
            }
        }
        finally
        {
            _operations.Release();
        }
    }

    internal Task ApproveSessionAsync(Guid sessionId, bool allowInput, bool shareClipboard, bool shareAudio,
        WindowsDesktopDisplay display, CancellationToken cancellationToken = default) =>
        RunHostOperationAsync(host => host.ApproveSessionAsync(sessionId, allowInput, shareClipboard, shareAudio, display, cancellationToken), cancellationToken);

    internal Task TransferInputAsync(Guid sessionId, bool shareClipboard, CancellationToken cancellationToken = default) =>
        RunHostOperationAsync(host => host.TransferInputAsync(sessionId, shareClipboard, cancellationToken), cancellationToken);

    public Task DisconnectSessionAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        RunHostOperationAsync(host =>
        {
            host.DisconnectSession(sessionId);
            return Task.CompletedTask;
        }, cancellationToken);

    private async Task RunHostOperationAsync(Func<WindowsRemoteControlHost, Task> operation, CancellationToken cancellationToken)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var host = _host ?? throw new InvalidOperationException("Remote access is not enabled.");
            await operation(host).ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopIncomingMainAsync().ConfigureAwait(false);
        await DisconnectControlSessionsAsync().ConfigureAwait(false);
        await StopAsync().ConfigureAwait(false);
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_roomHost is not null)
                throw new InvalidOperationException("Stop the active WebRTC desktop before releasing the device workspace.");
            if (_identity is not null) _identity.RememberedPeersChanged -= OnRememberedPeersChanged;
            _identity?.Dispose();
            _identity = null;
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task ReleaseHostAsync(WindowsRemoteControlHost host)
    {
        await host.DisposeAsync().ConfigureAwait(false);
        await _hostObservation.ConfigureAwait(false);
        lock (_stateGate)
        {
            if (!ReferenceEquals(_host, host)) return;
            host.StatusChanged -= _hostStatusHandler;
            _hostStatusHandler = null;
            _host = null;
            Interlocked.Increment(ref _generation);
            _hostObservation = Task.CompletedTask;
            _hostCancellation?.Dispose();
            _hostCancellation = null;
        }
    }

    private async Task ObserveHostCompletionAsync(WindowsRemoteControlHost host, long generation, CancellationToken cancellationToken)
    {
        try
        {
            await host.Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // An explicit stop cancels the listener and all session consumers.
        }
        catch (Exception error)
        {
            lock (_stateGate)
            {
                if (!ReferenceEquals(_host, host)) return;
            }

            WindowsRuntimeLog.Write(WindowsLogLevel.Error, "RemoteControlHost", error.Message);
            StatusChanged?.Invoke(new RemoteControlHostWorkspaceStatus(generation,
                host.CurrentStatus with { State = WindowsRemoteControlHostState.Failed, Message = error.Message }));
        }
    }

    private static async Task<RemoteControlHostPreparation> BuildPreparationAsync(RemoteControlIdentityStore identity, CancellationToken cancellationToken)
    {
        var networks = await Task.Run(ReadNetworkInterfaces, cancellationToken).ConfigureAwait(false);
        return new RemoteControlHostPreparation(
            identity.PublicMaterial.ToJson(),
            identity.PublicMaterial.DeviceName,
            identity.PublicMaterial.ProtocolPublicKeyFingerprint,
            identity.TrustedMaterials.Select(material => material.DeviceName).ToArray(),
            networks);
    }

    private static IReadOnlyList<RemoteControlNetworkInterface> ReadNetworkInterfaces()
    {
        var choices = new List<RemoteControlNetworkInterface>();
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up ||
                network.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                !network.Supports(NetworkInterfaceComponent.IPv4))
            {
                continue;
            }

            var properties = network.GetIPProperties();
            var ipv4 = properties.GetIPv4Properties() ?? throw new InvalidOperationException("An active IPv4 network has no interface properties.");
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(unicast.Address) || unicast.Address.Equals(IPAddress.Any))
                {
                    continue;
                }

                choices.Add(new RemoteControlNetworkInterface(network.Id, network.Name, unicast.Address, checked((uint)ipv4.Index)));
            }
        }

        return choices.OrderBy(choice => choice.Name, StringComparer.CurrentCulture).ThenBy(choice => choice.Address.ToString(), StringComparer.Ordinal).ToArray();
    }
}
