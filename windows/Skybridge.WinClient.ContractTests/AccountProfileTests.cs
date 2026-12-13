using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.ViewModels;

internal static class AccountProfileTests
{
    private const string Origin = "https://profiles.invalid";
    private const string User = "72c071e4-1936-48a5-bf49-db65b00d5669";
    private const string Other = "ed44fe1b-cc91-44c3-9b11-45505e361393";
    // These bytes exercise the transport. The native image test exercises the actual transcoder.
    private static readonly byte[] Payload = [0xff, 0xd8, 1, 2, 3, 0xff, 0xd9];

    internal static (string Name, Func<Task> Run)[] Cases(Func<string, SessionAuthority, string> access) =>
    [
        ("account edits confirm the same user and distinguish a pending email from a login change", () => Details(access)),
        ("account edit invalidation survives same-user reauthentication and concurrent saves", () => Invalidate(access)),
        ("account edits reject interrupted, wrong-subject and ambiguous profile responses", () => Refusal(access)),
        ("account profile persistence failure does not publish speculative identity", () => StorageFailure(access)),
        ("account avatar upload requires a bound finalize receipt and independently queried projection", () => Avatar(access)),
        ("account avatar finalization distinguishes precommit rejection from uncertain delivery", () => LostAvatar(access))
    ];

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static HttpResponseMessage Response(object data, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(data) };

    // All requests pass through the production auth client, serialization, readback and owner.
    // No live tenant, keyring or endpoint is contacted.
    private sealed class Server : HttpMessageHandler
    {
        internal readonly FakeSessionStore Store = new();
        internal readonly List<string> Operations = [];
        internal string Phase = "pending";
        private string? _object;
        private string? _url;
        internal string Path => _object ?? throw new InvalidOperationException("Expected upload");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("No endpoint");
            Require(uri.GetLeftPart(UriPartial.Authority) == Origin &&
                request.Headers.Authorization?.Scheme == "Bearer" &&
                request.Headers.GetValues("apikey").Single() == "test-publishable", "Wrong profile request boundary");
            var operation = request.Method.Method + " " + uri.AbsolutePath;
            Operations.Add(operation);
            if (operation == "GET /auth/v1/user" && _object is null && !Operations.Contains("PUT /auth/v1/user"))
                return Response(new { id = User, email = "before@example.org", user_metadata = new { display_name = "Before" } });
            if (operation == "PUT /auth/v1/user")
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
                var root = doc.RootElement;
                var data = root.GetProperty("data");
                Require(data.GetProperty("display_name").GetString() == "周宁", "Nickname lost");
                if (Phase == "pending")
                {
                    Require(root.GetProperty("email").GetString() == "changed@example.org" &&
                        data.GetProperty("phone_number").GetString() == "+44123456789" &&
                        root.EnumerateObject().Count() == 2 && data.EnumerateObject().Count() == 2,
                        "Profile contact was incorrectly sent as a login field");
                }
                else Require(root.EnumerateObject().Count() == 1 && data.EnumerateObject().Count() == 1, "Unedited field submitted");
                if (Phase == "reject") return Response(new { }, HttpStatusCode.Forbidden);
                if (Phase == "interrupted") throw new HttpRequestException("Connection lost");
                if (Phase == "duplicate")
                    return new(HttpStatusCode.OK) { Content = new StringContent($"{{\"id\":\"{Other}\",\"id\":\"{User}\"}}") };
                if (Phase == "oversize") return Response(new { id = User, text = new string('a', 160000) });
                return Response(new { id = Phase == "swap" ? Other : User });
            }
            if (operation == "GET /auth/v1/user")
                return Response(new
                {
                    id = Phase == "swap-read" ? Other : User, email = "before@example.org",
                    new_email = "changed@example.org",
                    user_metadata = new { display_name = Phase == "stale" ? "Before" : "周宁", phone_number = "+44123456789" }
                });
            if (operation.StartsWith($"POST /storage/v1/object/avatars/{User}/", StringComparison.Ordinal))
            {
                Require(_object is null && uri.AbsolutePath.EndsWith(".jpg") && uri.Segments.Length == 7 &&
                    Guid.TryParseExact(uri.Segments.Last()[..^4], "D", out _) && request.Content?.Headers.ContentType?.MediaType == "image/jpeg" &&
                    (await request.Content.ReadAsByteArrayAsync(token)).SequenceEqual(Payload), "Not a fresh user-owned JPEG");
                _object = uri.AbsolutePath["/storage/v1/object/avatars/".Length..];
                _url = Origin + "/storage/v1/object/public/avatars/" + _object;
                return Response(new { }, HttpStatusCode.Created);
            }
            if (operation == "POST /functions/v1/avatar-finalize")
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
                var input = doc.RootElement;
                Require(input.GetProperty("storage_path").GetString() == Path &&
                    input.GetProperty("file_size").GetInt32() == Payload.Length &&
                    input.GetProperty("mime_type").GetString() == "image/jpeg", "Wrong finalize request");
                if (Phase == "rejected") return Response(new { }, HttpStatusCode.BadRequest);
                if (Phase == "lost") throw new HttpRequestException("Reply lost");
                return Response(new
                {
                    auth_user_id = Phase == "foreign" ? Other : User, avatar_id = Guid.NewGuid(),
                    storage_path = Phase == "wrong-path" ? "different.jpg" : Path,
                    avatar_url = Phase == "wrong-url" ? "https://different.invalid/photo.jpg" : _url,
                    universal_user_id = Guid.NewGuid(), is_active = Phase != "inactive",
                    auth_metadata_mirrored = Phase != "projection", projection_status = Phase == "projection" ? "projected_only" : "projected_and_mirrored"
                });
            }
            if (operation == "DELETE /storage/v1/object/avatars/" + Path && Phase == "rejected")
                return Response(new { });
            if (operation == "GET /rest/v1/user_profiles")
            {
                Require(uri.Query == $"?id=eq.{User}&select=id,avatar_url&limit=2", "Wrong projection filter");
                var row = new { id = Phase == "foreign-projection" ? Other : User, avatar_url = Phase == "stale" ? null : _url };
                return Response(Phase == "many" ? new[] { row, row } : new[] { row });
            }
            throw new InvalidOperationException("Unexpected profile request");
        }
    }

    private sealed class Fixture(Func<string, SessionAuthority, string> access, string phase) : IDisposable
    {
        internal readonly Server Server = new() { Phase = phase };
        private HttpClient? _client;
        private AccountSessionCoordinator? _owner;
        internal AccountSessionCoordinator Owner => _owner ?? throw new InvalidOperationException("Sign in first");
        internal ProfileSnapshot Start => Owner.OpenProfile() ?? throw new InvalidOperationException("No editor");

        internal async Task SignIn()
        {
            _client ??= new HttpClient(Server);
            _owner ??= new AccountSessionCoordinator(new SupabaseAuthClient(_client, Origin, "test-publishable"), Server.Store);
            var result = await Owner.ApplyAuthAsync(new AuthToken
            {
                AccessToken = access(User, Owner.AuthClient.SessionAuthority), RefreshToken = "local-test", User = new AuthUser { Id = User }
            });
            Require(result.Success && Owner.DisplayName == "Before", "Fixture initialization failed");
        }

        internal Task<ProfileStatus> Rename(ProfileSnapshot? initial = null) =>
            Owner.SaveProfileAsync(initial ?? Start, "周宁", "before@example.org", "", null, default);
        internal Task<ProfileStatus> ChangeAvatar() =>
            Owner.SaveProfileAsync(Start, "Before", "before@example.org", "", Payload, default);

        public void Dispose() { _client?.Dispose(); Server.Dispose(); }
    }

    private static async Task Details(Func<string, SessionAuthority, string> access)
    {
        using var f = new Fixture(access, "pending");
        await f.SignIn();
        var owner = f.Owner;
        var initial = f.Start;
        Require(await owner.SaveProfileAsync(initial, "Before", initial.Email, "", null, default) == ProfileStatus.Unchanged &&
            await owner.SaveProfileAsync(initial, "Bad\nLabel", initial.Email, "", null, default) == ProfileStatus.Invalid &&
            await owner.SaveProfileAsync(initial, "Before", "bad", "", null, default) == ProfileStatus.Invalid &&
            await owner.SaveProfileAsync(initial, "Before", initial.Email, "123", null, default) == ProfileStatus.Invalid &&
            await owner.SaveProfileAsync(initial, "Before", initial.Email, "", [1, 2], default) == ProfileStatus.Invalid &&
            f.Server.Operations.Count == 1, "Invalid change contacted server");
        var auth = owner.RequireAudioAuthorization();
        int published = 0;
        owner.IdentityChanged += (_, _) => published++;
        Require(await owner.SaveProfileAsync(initial, " 周宁 ", "changed@example.org", "+44123456789", null, default)
            == ProfileStatus.ConfirmEmail, "Confirmation lost");
        Require(owner.DisplayName == "周宁" && owner.Email == initial.Email && owner.PhoneNumber == "+44123456789" &&
            f.Server.Store.LastSaved?.DisplayName == "周宁" && published == 1 && auth == owner.RequireAudioAuthorization(),
            "Incorrect committed fields or unrelated authorization change");
    }

    private static async Task Invalidate(Func<string, SessionAuthority, string> access)
    {
        using var f = new Fixture(access, "normal");
        await f.SignIn();
        var original = f.Start;
        await f.SignIn();
        Require(await f.Rename(original) == ProfileStatus.SessionChanged, "Same-user login retained an earlier draft");
        var draft = f.Start;
        var results = await Task.WhenAll(f.Rename(draft), f.Rename(draft));
        Require(results.SequenceEqual([ProfileStatus.Saved, ProfileStatus.SessionChanged]) &&
            f.Server.Operations.Count(op => op.StartsWith("PUT ")) == 1, "Repeated write");
    }

    private static async Task Refusal(Func<string, SessionAuthority, string> access)
    {
        foreach (string mode in new[] { "reject", "interrupted", "duplicate", "oversize", "swap", "swap-read", "stale" })
        {
            using var f = new Fixture(access, mode);
            await f.SignIn();
            Require(await f.Rename() == (mode == "reject" ? ProfileStatus.Rejected : ProfileStatus.Unconfirmed) &&
                f.Owner.DisplayName == "Before" && f.Server.Store.SaveCalls == 1, mode);
        }
    }

    private static async Task StorageFailure(Func<string, SessionAuthority, string> access)
    {
        using var f = new Fixture(access, "normal");
        await f.SignIn();
        f.Server.Store.SaveResult = SessionStoreWriteResult.IoFailure();
        var draft = f.Start;
        Require(await f.Rename(draft) == ProfileStatus.LocalWriteFailed && f.Owner.DisplayName == "Before" &&
            await f.Rename(draft) == ProfileStatus.SessionChanged, "Partial commit was published");
    }

    private static async Task Avatar(Func<string, SessionAuthority, string> access)
    {
        foreach (string phase in new[] { "mirrored", "projection" })
        {
            using var f = new Fixture(access, phase);
            await f.SignIn();
            Require(await f.ChangeAvatar() == (phase == "projection" ? ProfileStatus.AvatarProjected : ProfileStatus.Saved)
                && f.Owner.AvatarUrl == Origin + "/storage/v1/object/public/avatars/" + f.Server.Path &&
                f.Server.Store.LastSaved?.AvatarUrl == f.Owner.AvatarUrl, "Wrong avatar result");
        }
    }

    private static async Task LostAvatar(Func<string, SessionAuthority, string> access)
    {
        foreach (string phase in new[] { "stale", "many", "foreign-projection", "foreign", "inactive", "wrong-url", "wrong-path", "rejected", "lost" })
        {
            using var f = new Fixture(access, phase);
            await f.SignIn();
            Require(await f.ChangeAvatar() == (phase == "rejected" ? ProfileStatus.Rejected : ProfileStatus.Unconfirmed)
                && f.Owner.AvatarUrl.Length == 0 && f.Server.Store.SaveCalls == 1, phase);
            Require(f.Server.Operations.Any(op => op.StartsWith("DELETE ")) == (phase == "rejected"), "Wrong cleanup");
        }
    }
}
