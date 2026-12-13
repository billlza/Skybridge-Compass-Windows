using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Skybridge.WinClient.Services;

public sealed partial class SupabaseAuthClient
{
    private const int MaxProfileReply = 128 * 1024;
    private static readonly JsonSerializerOptions ProfileJson = new() { AllowDuplicateProperties = false, MaxDepth = 32 };

    async Task<ProfileReply> IAccountProfileClient.SaveProfileAsync(
        string subject, string accessToken, ProfileChange change, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(subject))
            return new(ProfileStatus.SessionChanged);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return change.Photo is { } jpeg
                ? await PublishAvatarAsync(subject, accessToken, jpeg, deadline.Token).ConfigureAwait(false)
                : await UpdateDetailsAsync(subject, accessToken, change, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (IsAuthBoundaryException(error))
        {
            // A timeout after dispatch can follow a committed write. Do not automatically resend.
            return new(ProfileStatus.Unconfirmed);
        }
    }

    private async Task<HttpResponseMessage> SendProfileAsync(HttpMethod method, string relative,
        string accessToken, HttpContent? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, $"{_baseUrl}/{relative}") { Content = body };
        request.Headers.Add("apikey", _publishableKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
    }

    private static async Task<T?> ProfileBodyAsync<T>(HttpResponseMessage response, CancellationToken token) where T : class
    {
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is > MaxProfileReply)
            return null;
        await response.Content.LoadIntoBufferAsync(MaxProfileReply, token).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<T>(ProfileJson, token).ConfigureAwait(false);
    }

    private static ProfileStatus FailedWrite(HttpResponseMessage response) =>
        (int)response.StatusCode is >= 400 and <= 499 and not 408
            ? ProfileStatus.Rejected : ProfileStatus.Unconfirmed;

    private async Task<ProfileReply> UpdateDetailsAsync(string subject, string accessToken,
        ProfileChange change, CancellationToken token)
    {
        var metadata = new Dictionary<string, string>();
        var fields = new Dictionary<string, object>();
        if (change.Name is not null) metadata.Add("display_name", change.Name);
        // This is the same contact field as the Mac editor, never a login or OTP credential.
        if (change.Phone is not null) metadata.Add("phone_number", change.Phone);
        if (metadata.Count != 0) fields.Add("data", metadata);
        if (change.Email is not null) fields.Add("email", change.Email);
        if (fields.Count == 0) return new(ProfileStatus.Unchanged);

        const string endpoint = "auth/v1/user";
        using var write = await SendProfileAsync(HttpMethod.Put, endpoint, accessToken,
            JsonContent.Create(fields), token).ConfigureAwait(false);
        if (!write.IsSuccessStatusCode) return new(FailedWrite(write));
        var accepted = await ProfileBodyAsync<AuthUser>(write, token).ConfigureAwait(false);
        if (accepted?.Id != subject) return new(ProfileStatus.Unconfirmed);

        using var read = await SendProfileAsync(HttpMethod.Get, endpoint, accessToken, null, token).ConfigureAwait(false);
        var actual = await ProfileBodyAsync<AuthUser>(read, token).ConfigureAwait(false);
        if (actual?.Id != subject ||
            (change.Name is not null && change.Name != actual.UserMetadata?.DisplayName) ||
            (change.Phone is not null && change.Phone != actual.UserMetadata?.ContactPhone))
            return new(ProfileStatus.Unconfirmed);
        if (change.Email is null || string.Equals(actual.Email, change.Email, StringComparison.OrdinalIgnoreCase))
            return new(ProfileStatus.Saved);
        return new(string.Equals(actual.NewEmail ?? accepted.NewEmail, change.Email, StringComparison.OrdinalIgnoreCase)
            ? ProfileStatus.ConfirmEmail : ProfileStatus.Unconfirmed);
    }

    private sealed class AvatarReceipt
    {
        [JsonPropertyName("avatar_id")] public Guid AvatarId { get; init; }
        [JsonPropertyName("auth_user_id")] public Guid AccountId { get; init; }
        [JsonPropertyName("universal_user_id")] public Guid UniversalUserId { get; init; }
        [JsonPropertyName("storage_path")] public string? Path { get; init; }
        [JsonPropertyName("avatar_url")] public string? Url { get; init; }
        [JsonPropertyName("is_active")] public bool Active { get; init; }
        [JsonPropertyName("auth_metadata_mirrored")] public bool? Mirrored { get; init; }
        [JsonPropertyName("projection_status")] public string? Projection { get; init; }
    }

    private sealed class ProjectedAvatar
    {
        [JsonPropertyName("id")] public string? Id { get; init; }
        [JsonPropertyName("avatar_url")] public string? Url { get; init; }
    }

    private async Task<ProfileReply> PublishAvatarAsync(string subject, string accessToken,
        byte[] photo, CancellationToken token)
    {
        if (!Guid.TryParseExact(subject, "D", out var owner) || owner == Guid.Empty || owner.ToString("D") != subject)
            return new(ProfileStatus.SessionChanged);
        var path = $"{owner:D}/{Guid.NewGuid():D}.jpg";
        var endpoint = $"storage/v1/object/avatars/{path}";
        var url = $"{_baseUrl}/storage/v1/object/public/avatars/{path}";
        var body = new ByteArrayContent(photo);
        body.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        using var upload = await SendProfileAsync(HttpMethod.Post, endpoint, accessToken, body, token).ConfigureAwait(false);
        if (!upload.IsSuccessStatusCode) return new(FailedWrite(upload));

        using var finish = await SendProfileAsync(HttpMethod.Post, "functions/v1/avatar-finalize", accessToken,
            JsonContent.Create(new { storage_path = path, mime_type = "image/jpeg", file_size = photo.Length }),
            token).ConfigureAwait(false);
        if (FailedWrite(finish) == ProfileStatus.Rejected)
        {
            // A definite pre-commit rejection leaves only this newly allocated object.
            // The function handles its own database rollback. Never delete on a lost reply.
            using var cleanup = await SendProfileAsync(HttpMethod.Delete, endpoint, accessToken, null, token).ConfigureAwait(false);
            return new(cleanup.IsSuccessStatusCode || cleanup.StatusCode == HttpStatusCode.NotFound
                ? ProfileStatus.Rejected : ProfileStatus.AvatarNotPublished);
        }
        var receipt = await ProfileBodyAsync<AvatarReceipt>(finish, token).ConfigureAwait(false);
        if (receipt is not { Active: true } || receipt.AccountId != owner || receipt.AvatarId == Guid.Empty ||
            receipt.UniversalUserId == Guid.Empty || receipt.Path != path || receipt.Url != url ||
            (receipt.Mirrored, receipt.Projection) is not ((true, "projected_and_mirrored") or (false, "projected_only")))
            return new(ProfileStatus.Unconfirmed);
        using var projection = await SendProfileAsync(HttpMethod.Get,
            $"rest/v1/user_profiles?id=eq.{owner:D}&select=id,avatar_url&limit=2", accessToken, null, token).ConfigureAwait(false);
        var rows = await ProfileBodyAsync<ProjectedAvatar[]>(projection, token).ConfigureAwait(false);
        if (rows is not [{ } row] || row.Id != subject || row.Url != url) return new(ProfileStatus.Unconfirmed);
        return new(receipt.Mirrored is true ? ProfileStatus.Saved : ProfileStatus.AvatarProjected, url);
    }
}
