using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Skybridge.WinClient.Services.RemoteControl;

internal enum WebRtcDesktopDecision { Decline, View, Control, ViewWithSound, ControlWithSound }
internal sealed record WebRtcDesktopPrompt(WindowsWebRtcFileRecipient Peer, bool CanControl, bool ClipboardRequested,
    bool SoundRequested);

/// A one-use invitation opened from the current account's screen picker.
/// No capture factory runs before the host's separate, local approval.
internal sealed class WebRtcDesktopHost : WebRtcDesktopSession
{
    private readonly RemoteControlHostStreamFactory _factory;
    private readonly Func<WebRtcDesktopPrompt, CancellationToken, Task<WebRtcDesktopDecision>> _approve;
    private readonly RemoteClipboardRequest? _clipboard;
    private readonly Action<RemoteControlAccess, bool> _present;
    private IRemoteControlHostStream? _stream;
    private ulong _sequence;
    internal bool SharesAudio { get; private set; }

    internal WebRtcDesktopHost(WebRtcDesktopLink link, RemoteControlHostStreamFactory factory,
        Func<WebRtcDesktopPrompt, CancellationToken, Task<WebRtcDesktopDecision>> approve,
        RemoteClipboardRequest? clipboard, Action<RemoteControlAccess, bool> present) : base(link)
    {
        _factory = factory;
        _approve = approve;
        _clipboard = clipboard;
        _present = present;
    }

    private async Task<RemoteStreamConfiguration> ReadRequestAsync(CancellationToken token)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        waiting.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            using var first = await Link.ReadAsync(waiting.Token).ConfigureAwait(false);
            var message = WebRtcDesktopWire.DecodeMessage(first);
            try
            {
                if (message.Type != "streamConfiguration")
                    throw new InvalidDataException("The invited viewer did not start with a screen request.");
                var request = RemoteControlWire.Decode<RemoteStreamConfiguration>(message.Payload);
                SentOrReceivedConfiguration = true;
                WebRtcDesktopWire.Validate(request, Link.Peer.DeviceId);
                return request;
            }
            finally { CryptographicOperations.ZeroMemory(message.Payload); }
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && waiting.IsCancellationRequested)
        { throw new TimeoutException("This 90-second screen invitation expired.", error); }
    }

    private async Task<WebRtcDesktopDecision> ConfirmAsync(WebRtcDesktopPrompt prompt, RemoteStreamTransaction transaction, CancellationToken token)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        waiting.CancelAfter(TimeSpan.FromSeconds(45));
        var next = Link.WaitForPacketAsync(waiting.Token);
        try
        {
            var approval = _approve(prompt, waiting.Token);
            if (await Task.WhenAny(approval, next).ConfigureAwait(false) == next)
                await waiting.CancelAsync().ConfigureAwait(false);
            var decision = await approval.ConfigureAwait(false);
            waiting.Token.ThrowIfCancellationRequested();
            Link.RequireQuiet();
            return decision;
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && waiting.IsCancellationRequested)
        {
            if (next.IsCompletedSuccessfully && next.Result)
            {
                using var early = await Link.ReadAsync(token).ConfigureAwait(false);
                var message = WebRtcDesktopWire.DecodeMessage(early);
                try
                {
                    if (TryStop(message, transaction)) return WebRtcDesktopDecision.Decline;
                    throw new IOException("The viewer changed the request before approval.", error);
                }
                finally { CryptographicOperations.ZeroMemory(message.Payload); }
            }
            throw new TimeoutException("Local screen approval expired.", error);
        }
        finally
        {
            await waiting.CancelAsync().ConfigureAwait(false);
            try { await next.ConfigureAwait(false); }
            catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
        }
    }

    protected override async Task ExchangeAsync(CancellationToken token)
    {
        var request = await ReadRequestAsync(token).ConfigureAwait(false);
        if (request.IsStop) { PeerStopped = true; return; }
        bool canControl = request.KeyboardCodeNamespace == WebRtcDesktopWire.Keyboard &&
            (!request.ClipboardSyncEnabled || (_clipboard is not null && _clipboard.Hub.Allows(_clipboard)));
        bool sound = request.AudioRedirectionEnabled == true;
        // Reserve the UUID under the current room while approval is pending.
        // Network and capture resources are acquired only after local consent.
        using var audio = sound ? Link.OpenAudio(
            request.MediaSessionId ?? throw new InvalidDataException("Missing approved audio identity."), sending: true) : null;
        using var review = CancellationTokenSource.CreateLinkedTokenSource(token, audio?.Permission ?? CancellationToken.None);
        var decision = await ConfirmAsync(new(Link.Peer, canControl, request.ClipboardSyncEnabled, sound),
            request.StreamConfigurationTransaction, review.Token).ConfigureAwait(false);
        if (decision == WebRtcDesktopDecision.Decline) return;
        review.Token.ThrowIfCancellationRequested();
        var control = decision is WebRtcDesktopDecision.Control or WebRtcDesktopDecision.ControlWithSound;
        var approvedSound = decision is WebRtcDesktopDecision.ViewWithSound or WebRtcDesktopDecision.ControlWithSound;
        if (!Enum.IsDefined(decision) || (control && !canControl) || sound != approvedSound)
            throw new InvalidOperationException("The local decision is outside the requested access.");
        if (audio is null)
            await ShareAsync(request, control, null, token).ConfigureAwait(false);
        else
            await audio.RunAsync(active => ShareAsync(request, control, audio, active), token).ConfigureAwait(false);
    }

    private async Task ShareAsync(RemoteStreamConfiguration request, bool control, WebRtcDesktopAudio? audio, CancellationToken token)
    {
        bool clipboard = control && request.ClipboardSyncEnabled;
        if (clipboard) Clipboard.Request(_clipboard ?? throw new InvalidOperationException("Desktop clipboard permission expired."));
        var ack = WebRtcDesktopWire.Accept(request, control);
        var access = ack.ControlAccess ?? throw new InvalidDataException("A screen grant is required.");
        Link.RequireQuiet();
        token.ThrowIfCancellationRequested();
        ValueTask SendAudio(WindowsOpusAudioFrame frame, CancellationToken capture)
        {
            capture.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (audio is null || Access != access || request.AudioMode is null)
                throw new InvalidOperationException("An unapproved audio stream was started.");
            return audio.SendAsync(frame, request.AudioMode, capture);
        }
        _stream = _factory(request, SendPictureAsync, SendAudio);
        Exception? failure = null;
        try
        {
            using var preparation = CancellationTokenSource.CreateLinkedTokenSource(token);
            preparation.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                await _stream.PrepareAsync(preparation.Token).ConfigureAwait(false);
                await Link.SendControlAsync("streamConfigurationAck", ack, preparation.Token, Link.RequireQuiet).ConfigureAwait(false);
            }
            catch (OperationCanceledException error) when (preparation.IsCancellationRequested && !token.IsCancellationRequested)
            { throw new TimeoutException("The shared desktop was not ready in time.", error); }
            token.ThrowIfCancellationRequested();
            SharesAudio = audio is not null;
            Commit(access, clipboard);
            _present(access, clipboard);
            _stream.Start();
            await ReceiveAsync(_stream, request, ack, token).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }
        finally { Revoke(); SharesAudio = false; }
        try { await CleanupAsync().ConfigureAwait(false); }
        catch (Exception cleanup) when (failure is not null)
        { throw new AggregateException("WebRTC desktop and native resource cleanup both failed.", failure, cleanup); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal bool HasNativeOwner => _stream is not null;

    internal async Task CleanupAsync()
    {
        if (_stream is not { } owner) return;
        await owner.DisposeAsync().ConfigureAwait(false);
        _stream = null;
    }

    private Task SendPictureAsync(WindowsDesktopEncodedFrame frame, CancellationToken token)
    {
        var grant = Access ?? throw new OperationCanceledException("Screen sharing ended.", token);
        if (_sequence == 0 && !frame.IsKeyFrame)
            throw new InvalidDataException("A WebRTC desktop must begin with a complete decoder refresh.");
        var data = WebRtcDesktopWire.PictureMessage(frame, checked(++_sequence));
        return Link.SendPictureAsync(data, token, () =>
        {
            if (Access != grant) throw new OperationCanceledException("Screen sharing ended before frame admission.", token);
        });
    }

    private static bool SameRequest(RemoteStreamConfiguration a, RemoteStreamConfiguration b) =>
        JsonSerializer.SerializeToUtf8Bytes(a, RemoteControlWire.JsonOptions).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b, RemoteControlWire.JsonOptions));

    private async Task ReceiveAsync(IRemoteControlHostStream stream, RemoteStreamConfiguration request,
        RemoteStreamAcknowledgement ack, CancellationToken token)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (true)
        {
            var next = Link.ReadAsync(reading.Token);
            if (await Task.WhenAny(next, stream.Completion).ConfigureAwait(false) == stream.Completion)
            {
                await reading.CancelAsync().ConfigureAwait(false);
                try { using var late = await next.ConfigureAwait(false); }
                catch (OperationCanceledException) when (reading.IsCancellationRequested) { }
                await stream.Completion.ConfigureAwait(false);
                throw new IOException("Screen capture stopped before the current desktop ended.");
            }
            using var packet = await next.ConfigureAwait(false);
            var message = WebRtcDesktopWire.DecodeMessage(packet);
            try
            {
                if (TryStop(message, request.StreamConfigurationTransaction)) return;
                if (message.Type == "streamConfiguration")
                {
                    var refresh = RemoteControlWire.Decode<RemoteStreamConfiguration>(message.Payload);
                    if (!SameRequest(request, refresh))
                    {
                        var stable = refresh with { StreamConfigurationTransaction = request.StreamConfigurationTransaction,
                            StreamRefreshToken = request.StreamRefreshToken, SentAt = request.SentAt };
                        if (refresh.StreamConfigurationTransaction == request.StreamConfigurationTransaction ||
                            refresh.StreamRefreshToken is null || refresh.StreamRefreshToken == request.StreamRefreshToken ||
                            !SameRequest(request, stable)) throw new InvalidDataException("Request a new invitation to change desktop settings.");
                        ack = ack with { Transaction = refresh.StreamConfigurationTransaction,
                            StreamRefreshToken = refresh.StreamRefreshToken, AcceptedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d };
                        request = refresh;
                        stream.RequestKeyFrame();
                    }
                    await Link.SendControlAsync("streamConfigurationAck", ack, token).ConfigureAwait(false);
                    continue;
                }
                if (message.Type == "clipboard")
                {
                    await PasteAsync(message.Payload, token).ConfigureAwait(false);
                    continue;
                }
                token.ThrowIfCancellationRequested();
                Link.RequireCurrent();
                if (Access is not { AllowsInput: true }) throw new InvalidDataException("An observer cannot control this desktop.");
                switch (message.Type)
                {
                    case "mouseEvent":
                        var point = RemoteControlWire.Decode<RemotePointerEvent>(message.Payload);
                        RemoteControlHostSession.ApplyPointer(stream, WebRtcDesktopWire.ToPixels(point, stream.Width, stream.Height));
                        break;
                    case "keyboardEvent":
                        var key = RemoteControlWire.Decode<WebRtcDesktopWire.PhysicalKey>(message.Payload);
                        RemoteControlHostSession.ApplyKey(stream, WebRtcDesktopWire.FromWire(key));
                        break;
                    default: throw new InvalidDataException("Unsupported WebRTC viewer operation.");
                }
            }
            finally { CryptographicOperations.ZeroMemory(message.Payload); }
        }
    }
}
