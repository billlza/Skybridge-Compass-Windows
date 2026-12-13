using Skybridge.WinClient.Services.Messaging;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Skybridge.WinClient.Services;

internal sealed partial class LanProductControlSession
{
    private readonly TaskCompletionSource<DeviceMailbox> _messageOwner = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _messageSignal = new(0, 1);
    private readonly Task _messageDelivery;
    private readonly Task _messageReceiver;
    // A blocked history transaction must not stall heartbeat, file route or
    // media frames on the shared MAIN reader. Overflow is never acknowledged.
    private readonly Channel<LanControlMessage> _incomingMessages = Channel.CreateBounded<LanControlMessage>(
        new BoundedChannelOptions(16) { SingleWriter = true, SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private bool _reportedOverflow;

    internal void AttachMessages(DeviceMailbox mailbox)
    {
        mailbox.RequireCurrent();
        if (!IsReady || mailbox.Peer.Id != PeerDeviceId ||
            !mailbox.Peer.Fingerprint.Equals(PeerHandshakeIdentity.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Message peer is not the approved MAIN signer.");
        if (!_messageOwner.TrySetResult(mailbox) && !OwnsMessages(mailbox))
            throw new UnauthorizedAccessException("Message session already belongs to another account.");
    }

    private DirectClipboard? _directClipboard;
    internal void UseDirectClipboard(DirectClipboard? owner) => Volatile.Write(ref _directClipboard, owner);

    internal async Task SubmitClipboardAsync(FollowApproval approval, DirectClipboard owner,
        DirectClipboardPayload payload, Func<bool> current, CancellationToken token)
    {
        var bytes = LanProductControlMessages.Encode(LanControlMessageKind.Clipboard, payload);
        try
        {
            await _transport.SendAdmittedAsync(() =>
            {
                approval.RequireCurrent();
                if (!IsReady || IsUsb || !OwnsMessages(approval.Mailbox) ||
                    approval.Mode != FollowMode.ConnectWithClipboard || !ReferenceEquals(Volatile.Read(ref _directClipboard), owner) || !current())
                    throw new UnauthorizedAccessException("The direct clipboard grant has ended.");
                return ProductControlTrafficPadding.Wrap(WebRtcControlChannelCodec.EncryptAppleLegacyAppPayload(bytes, _appKeys));
            }, token).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal FollowApproval? Automatic { get; private set; }
    internal void StartAutomatic(FollowApproval approval)
    {
        approval.RequireCurrent();
        if (IsUsb || LocalFileTransferPort.HasValue || Automatic is not null)
            throw new UnauthorizedAccessException("Invalid background session.");
        AttachMessages(approval.Mailbox);
        Automatic = approval;
    }

    internal bool OwnsMessages(DeviceMailbox mailbox) =>
        _messageOwner.Task.IsCompletedSuccessfully && ReferenceEquals(_messageOwner.Task.Result.Owner, mailbox.Owner) &&
        _messageOwner.Task.Result.Peer.Digest == mailbox.Peer.Digest;

    internal bool IsConnectionFor(Audio.AccountAudioAuthorization account, RemoteControl.RemoteControlIdentityStore.RememberedPeer selected)
    {
        if (!IsReady || !account.IsCurrent || !_messageOwner.Task.IsCompletedSuccessfully) return false;
        var box = _messageOwner.Task.Result;
        return ReferenceEquals(box.Owner, account) && (selected.LanFiles || selected.RemoteControl) &&
            box.Peer.Id == selected.Id && box.Peer.Instance == selected.Instance &&
            box.Peer.Fingerprint.Equals(selected.Fingerprint, StringComparison.OrdinalIgnoreCase);
    }

    internal void WakeMessages(DeviceMailbox mailbox)
    {
        lock (_stateGate)
        {
            if (IsReady && OwnsMessages(mailbox) && _messageSignal.CurrentCount == 0) _messageSignal.Release();
        }
    }

    private static void ReportMessageFailure(Exception error) =>
        WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "messages",
            $"Message operation stopped ({error.GetType().Name}). Delivery not confirmed.");

    // This callback runs only after acquiring the shared TCP writer. A revoked
    // message never reaches the wire, even if its claim was already committed.
    private async Task SubmitMessageAsync<T>(DeviceMailbox mailbox, long version, LanControlMessageKind kind, T value)
    {
        byte[] bytes = LanProductControlMessages.Encode(kind, value);
        try
        {
            await _transport.SendAdmittedAsync(() =>
            {
                if (!IsReady || !OwnsMessages(mailbox))
                    throw new UnauthorizedAccessException("The MAIN session has ended.");
                mailbox.RequireSubmission(version);
                return ProductControlTrafficPadding.Wrap(WebRtcControlChannelCodec.EncryptAppleLegacyAppPayload(bytes, _appKeys));
            }, Lifetime).ConfigureAwait(false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or Audio.AudioAccountRevokedException or ObjectDisposedException)
        {
            ReportMessageFailure(error);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task DeliverMessagesAsync()
    {
        var token = Lifetime;
        var mailbox = await _messageOwner.Task.WaitAsync(token).ConfigureAwait(false);
        while (!token.IsCancellationRequested)
        {
            // Only currently authenticated sessions drive offline delivery. Bound work per wake
            // so a full queue cannot monopolize the shared control writer.
            for (int i = 0; i < 8 && IsReady; i++)
            {
                DeviceText? next;
                long permission;
                try
                {
                    permission = mailbox.PermissionVersion();
                    next = await Task.Run(mailbox.Claim, token).ConfigureAwait(false);
                    if (next is null) break;
                    mailbox.RequireCurrent();
                }
                catch (Exception error) when (DeviceMailbox.IsStoreFailure(error))
                {
                    ReportMessageFailure(error);
                    break;
                }
                token.ThrowIfCancellationRequested();
                // The claim was committed before submitting the frame. An interrupted
                // transport leaves it awaiting the exact receipt, never marked delivered.
                await SubmitMessageAsync(mailbox, permission, LanControlMessageKind.DeviceText, next).ConfigureAwait(false);
            }
            await _messageSignal.WaitAsync(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        }
    }

    private void OfferMessage(LanControlMessage frame, int byteCount)
    {
        if (IsReady && _messageOwner.Task.IsCompletedSuccessfully && byteCount <= 524_288 &&
            _incomingMessages.Writer.TryWrite(frame))
        {
            _reportedOverflow = false;
            return;
        }
        if (!_reportedOverflow)
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "messages", "Device message not admitted or queue full. No receipt issued.");
            _reportedOverflow = true;
        }
    }

    private async Task ConsumeMessagesAsync()
    {
        var mailbox = await _messageOwner.Task.WaitAsync(Lifetime).ConfigureAwait(false);
        await foreach (var frame in _incomingMessages.Reader.ReadAllAsync(Lifetime).ConfigureAwait(false))
        {
            Lifetime.ThrowIfCancellationRequested();
            await ReceiveMessageAsync(mailbox, frame).ConfigureAwait(false);
        }
    }

    private async Task ReceiveMessageAsync(DeviceMailbox mailbox, LanControlMessage frame)
    {
        var token = Lifetime;
        DeviceTextReceipt? response;
        long permission;
        try
        {
            permission = mailbox.PermissionVersion();
            if (frame.Kind == LanControlMessageKind.TextReceipt)
            {
                var receipt = LanProductControlMessages.Payload<DeviceTextReceipt>(frame);
                await Task.Run(() => mailbox.Confirm(receipt), token).ConfigureAwait(false);
                return;
            }
            var incoming = LanProductControlMessages.Payload<DeviceText>(frame);
            response = await Task.Run(() => mailbox.Accept(incoming), token).ConfigureAwait(false);
            mailbox.RequireCurrent();
        }
        catch (Exception error) when (DeviceMailbox.IsStoreFailure(error))
        {
            // Isolation matters: an unavailable message store must not terminate a file or
            // revoke a desktop sharing session already using the same live connection.
            ReportMessageFailure(error);
            return;
        }
        if (response is not null)
            await SubmitMessageAsync(mailbox, permission, LanControlMessageKind.TextReceipt, response).ConfigureAwait(false);
    }
}
