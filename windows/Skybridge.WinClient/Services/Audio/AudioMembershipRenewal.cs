using System.Net.Http;

namespace Skybridge.WinClient.Services.Audio;

internal enum AudioRenewalState { Waiting, Checking, RetryPending, Unavailable, Failed, Stopped }
internal sealed record AudioRenewalStatus(AudioRenewalState State, Exception? Cause = null);
internal sealed class TemporaryAudioRegistryException(Exception cause) : IOException("Device registry is temporarily unavailable.", cause);

/// <summary>One scheduler for one approved stream. A network outage can consume
/// remaining time on the current grant. Only the issuer can advance its deadline.</summary>
internal sealed class AudioMembershipRenewal(AudioAccountMembershipProvider provider, AccountAudioMembershipLease lease)
{
    private AudioRenewalStatus _status = new(AudioRenewalState.Waiting);
    private int _started;
    internal AudioRenewalStatus Status => Volatile.Read(ref _status);
    private void Publish(AudioRenewalState state, Exception? cause = null) => Volatile.Write(ref _status, new(state, cause));

    // This classification is used only at the authenticated roster GET boundary.
    // Credential access, TLS, malformed results and explicit denials are terminal.
    internal static bool IsTemporaryRegistryFailure(Exception error) => error switch
    {
        TimeoutException => true,
        HttpRequestException http => http.HttpRequestError is HttpRequestError.NameResolutionError or
            HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded,
        CurrentPathSignalServerException status => (int)status.StatusCode is 429 or 500 or 502 or 503 or 504 &&
            AccountDeviceWire.ErrorCode(status) is not ("device_not_registered" or "device_not_active" or "device_frozen" or
                "device_revoked" or "current_identity_mismatch" or "device_pending" or "auth_rejected" or "forbidden"),
        _ => false
    };

    internal async Task RunAsync(CancellationToken token, Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("This playback is already monitoring account authorization.");
        sleep ??= Task.Delay;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var previous = lease.Evidence;
                Publish(AudioRenewalState.Waiting);
                bool attempted = false, renewed = false;
                Exception? unavailable = null;
                foreach (long lead in new long[] { 120000, 75000, 40000 })
                {
                    long remaining = lease.RemainingMilliseconds(previous);
                    if (attempted && remaining < lead) continue;
                    await sleep(TimeSpan.FromMilliseconds(Math.Max(0, remaining - lead)), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    remaining = lease.RemainingMilliseconds(previous);
                    long budget = Math.Min(35000, remaining - 1);
                    if (budget <= 0) break;
                    attempted = true;
                    Publish(AudioRenewalState.Checking);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    using var timeout = deadline.Token.Register(() =>
                    {
                        if (!token.IsCancellationRequested)
                            lease.FailRenewal(new TimeoutException("Audio verification exceeded its remaining admission budget."));
                    });
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(budget));
                    try
                    {
                        var updated = await provider.RenewAsync(lease, previous, deadline.Token).ConfigureAwait(false);
                        deadline.Token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(lease, updated) || ReferenceEquals(previous, updated.Evidence))
                            throw new AudioMembershipException(AudioMembershipFailure.InvalidResponse);
                        updated.RequireCurrent();
                        renewed = true;
                        break;
                    }
                    catch (TemporaryAudioRegistryException failure)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        _ = lease.RemainingMilliseconds(previous);
                        unavailable = failure;
                        Publish(AudioRenewalState.RetryPending, failure);
                    }
                }
                if (renewed) continue;
                Publish(AudioRenewalState.Unavailable, unavailable);
                return;
            }
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested)
        {
            // The owner joins this task on shutdown, including a noncooperative GET.
            Publish(AudioRenewalState.Stopped, error);
        }
        catch (Exception failure)
        {
            lease.FailRenewal(failure);
            Publish(AudioRenewalState.Failed, failure);
            throw;
        }
    }
}
