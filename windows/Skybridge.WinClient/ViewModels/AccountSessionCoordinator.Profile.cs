using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Skybridge.WinClient.Services;

namespace Skybridge.WinClient.ViewModels;

public sealed partial class AccountSessionCoordinator
{
    private object _profileOwner = new();

    internal ProfileSnapshot? OpenProfile() => IsSignedIn && _userId is not null
        ? new ProfileSnapshot(_profileOwner, DisplayName, Email, PhoneNumber) : null;

    private bool OwnsProfile(ProfileSnapshot start) =>
        IsSignedIn && ReferenceEquals(start.Owner, _profileOwner) && start.Name == DisplayName &&
        start.Phone == PhoneNumber && start.Email == Email && _userId is not null;

    internal async Task<ProfileStatus> SaveProfileAsync(ProfileSnapshot start, string name, string email,
        string phone, byte[]? jpeg, CancellationToken token)
    {
        await _mutationGate.WaitAsync(token).ConfigureAwait(true);
        ProfileChange? change = null;
        try
        {
            if (!OwnsProfile(start) || _authClient is not IAccountProfileClient client)
                return ProfileStatus.SessionChanged;
            var failure = ProfileChange.Prepare(start, name, email, phone, jpeg, out change);
            if (failure.HasValue) return failure.Value;
            if (change is null) throw new InvalidOperationException("Missing verified profile edit.");
            if (!SessionJwtValidator.TryValidate(_accessToken, _authClient.SessionAuthority, _userId,
                requireUnexpired: false, out var claims, out _) || claims is null)
                return ProfileStatus.SessionChanged;
            if (NeedsRefresh(claims.ExpiresAtUnix))
            {
                var refresh = await HydrateFromStoreCoreAsync(requestRefresh: true).ConfigureAwait(true);
                if (!refresh.Success || refresh.SignedOut || !OwnsProfile(start))
                    return ProfileStatus.SessionChanged;
            }
            token.ThrowIfCancellationRequested();
            if (_accessToken is null || _userId is null ||
                !SessionJwtValidator.TryValidate(_accessToken, _authClient.SessionAuthority, _userId,
                    requireUnexpired: true, out _, out _))
                return ProfileStatus.SessionChanged;
            var reply = await client.SaveProfileAsync(_userId, _accessToken, change, token).ConfigureAwait(true);
            if (reply.Status is not (ProfileStatus.Saved or ProfileStatus.ConfirmEmail or ProfileStatus.AvatarProjected))
                return reply.Status;
            if (!OwnsProfile(start)) return ProfileStatus.SessionChanged;
            if ((change.Photo is null) != (reply.AvatarUrl is null)) return ProfileStatus.Unconfirmed;

            // A verified cloud commit still needs to reach the protected local store.
            // Keep the old identity visible and retire the edit on a partial commit.
            var previous = CaptureState();
            _profileOwner = new object();
            if (change.Name is not null) DisplayName = change.Name;
            if (change.Phone is not null) PhoneNumber = change.Phone;
            if (change.Email is not null && reply.Status != ProfileStatus.ConfirmEmail) Email = change.Email;
            if (reply.AvatarUrl is not null) AvatarUrl = reply.AvatarUrl;
            if (!Persist().Succeeded)
            {
                RestoreState(previous);
                return ProfileStatus.LocalWriteFailed;
            }
            RaiseIdentityChanged();
            return reply.Status;
        }
        finally
        {
            if (change?.Photo is { } copy) CryptographicOperations.ZeroMemory(copy);
            _mutationGate.Release();
        }
    }
}
