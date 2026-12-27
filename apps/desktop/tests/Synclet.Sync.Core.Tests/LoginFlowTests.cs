using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Auth;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

public sealed class LoginFlowTests : IDisposable
{
    private static readonly Uri Origin = new("https://files.example.com/");
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    private static readonly LoginOptions Options = new("linux", "linux", "0.0.1", "Jens's Laptop", "abc");

    private const string AccountJson = """
        {"userId":"u1","email":null,"displayName":"Jens K","organizationId":"srv:u1","slug":"jens",
         "canWrite":true,"quotaBytes":0,"usedBytes":0,"maxUploadBytes":0,"cursor":"1"}
        """;

    private static readonly string RegistrationJson = $$"""
        {"device":{"id":"d1","name":"Jens's Laptop","platform":"linux","appVersion":"0.0.1",
         "createdAt":"2026-11-29T10:00:00.000Z","lastSeenAt":null},
         "token":"syd_new","account":{{AccountJson.Replace("Jens K", "From Registration")}}}
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "synclet-login-" + Guid.NewGuid().ToString("N"));
    private readonly StubHttpHandler _server = new();
    private readonly MemoryVault _vault = new();
    private readonly AccountStore _store;
    private readonly LoginFlow _flow;
    private readonly HttpClient _browser = new(new SocketsHttpHandler { UseProxy = false });

    public LoginFlowTests()
    {
        _store = new AccountStore(_dir);
        _flow = new LoginFlow((_, _) => new HttpClient(_server), _store, _vault, new FixedClock(Now));
    }

    public void Dispose()
    {
        _browser.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The "browser": reads redirect_uri and state from the login page URL and calls the redirect.</summary>
    private Func<Uri, Task> Browser(Func<string, string> query, List<Uri>? opened = null, List<HttpStatusCode>? answers = null) =>
        async uri =>
        {
            opened?.Add(uri);
            var q = ParseQuery(uri.Query);
            using var res = await _browser.GetAsync(q["redirect_uri"] + "?" + query(q["state"]), Ct);
            answers?.Add(res.StatusCode);
        };

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

    private void RespondTokens() =>
        _server.Respond(HttpStatusCode.OK, """{"accessToken":"jwt_access","refreshToken":"syr_refresh","user":{"id":"u1"}}""");

    /// <summary>The code exchange and the account of the login session, asked for before the device is registered.</summary>
    private void RespondLogin()
    {
        RespondTokens();
        _server.Respond(HttpStatusCode.OK, AccountJson);
    }

    private void RespondHappyPath(bool withPrevious = false)
    {
        RespondLogin();
        _server.Respond(HttpStatusCode.Created, RegistrationJson);
        _server.Respond(HttpStatusCode.OK, AccountJson);
        if (withPrevious) _server.Respond(HttpStatusCode.NoContent);
        _server.Respond(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Sign_in_registers_device_and_stores_token()
    {
        RespondHappyPath();
        var opened = new List<Uri>();
        var answers = new List<HttpStatusCode>();

        var account = await _flow.SignInAsync(Origin, "jens", Options, Browser(s => $"code=c1&state={s}", opened, answers), Ct);

        var page = Assert.Single(opened);
        Assert.Equal("https://files.example.com/app-login", page.GetLeftPart(UriPartial.Path));
        var q = ParseQuery(page.Query);
        Assert.Equal("linux", q["client_id"]);
        Assert.Matches(@"^http://127\.0\.0\.1:\d+/callback$", q["redirect_uri"]);
        Assert.Equal(43, q["code_challenge"].Length);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal("jens", q["login_hint"]);
        Assert.Equal([HttpStatusCode.OK], answers);

        var token = _server.Requests[0];
        Assert.Equal("https://files.example.com/api/auth/app/token", token.Uri.AbsoluteUri);
        using (var body = JsonDocument.Parse(token.BodyText))
        {
            Assert.Equal("c1", body.RootElement.GetProperty("code").GetString());
            Assert.Equal("linux", body.RootElement.GetProperty("clientId").GetString());
            Assert.Equal(q["redirect_uri"], body.RootElement.GetProperty("redirectUri").GetString());
            var verifier = body.RootElement.GetProperty("codeVerifier").GetString()!;
            Assert.Equal(q["code_challenge"], Pkce.ChallengeFor(verifier));
        }

        Assert.Equal("https://files.example.com/api/sync/v1/account", _server.Requests[1].Uri.AbsoluteUri);
        Assert.Equal("Bearer jwt_access", _server.Requests[1].Header("Authorization"));

        var register = _server.Requests[2];
        Assert.Equal(HttpMethod.Post, register.Method);
        Assert.Equal("https://files.example.com/api/sync/v1/devices", register.Uri.AbsoluteUri);
        Assert.Equal("Bearer jwt_access", register.Header("Authorization"));
        using (var body = JsonDocument.Parse(register.BodyText))
        {
            Assert.Equal("Jens's Laptop", body.RootElement.GetProperty("name").GetString());
            Assert.Equal("linux", body.RootElement.GetProperty("platform").GetString());
            Assert.Equal("0.0.1", body.RootElement.GetProperty("appVersion").GetString());
            Assert.Equal(InstallationId.From("abc"), body.RootElement.GetProperty("installationId").GetString());
        }

        Assert.Equal("https://files.example.com/api/sync/v1/account", _server.Requests[3].Uri.AbsoluteUri);
        Assert.Equal("Bearer syd_new", _server.Requests[3].Header("Authorization"));
        Assert.Equal("https://files.example.com/api/auth/logout", _server.Requests[4].Uri.AbsoluteUri);
        Assert.Equal(5, _server.Requests.Count);

        Assert.Equal("syd_new", await _vault.GetAsync("srv:u1"));
        Assert.Equal(new Account("srv:u1", "0c0d69c1eb2ad7df", Origin, "u1", "jens", "Jens K", "Jens's Laptop", Now), account);
        Assert.Equal(account, Assert.Single(_store.Load()));
    }

    [Fact]
    public async Task Account_falls_back_to_registration_when_account_call_fails()
    {
        RespondLogin();
        _server.Respond(HttpStatusCode.Created, RegistrationJson);
        _server.Respond(HttpStatusCode.BadGateway, "<html>proxy</html>", "text/html");
        _server.Respond(HttpStatusCode.NoContent);

        var account = await _flow.SignInAsync(Origin, null, Options, Browser(s => $"code=c1&state={s}"), Ct);

        Assert.Equal("From Registration", account.DisplayName);
        Assert.Equal("syd_new", await _vault.GetAsync("srv:u1"));
    }

    [Fact]
    public async Task Wrong_state_is_rejected()
    {
        var answers = new List<HttpStatusCode>();

        var e = await Assert.ThrowsAsync<LoginException>(() =>
            _flow.SignInAsync(Origin, null, Options, Browser(_ => "code=c1&state=forged", answers: answers), Ct));

        Assert.Equal(LoginFailure.StateMismatch, e.Failure);
        Assert.Empty(_server.Requests);
        Assert.Equal([HttpStatusCode.BadRequest], answers);
        Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Error_parameter_fails_login()
    {
        var e = await Assert.ThrowsAsync<LoginException>(() =>
            _flow.SignInAsync(Origin, null, Options, Browser(s => $"error=access_denied&state={s}"), Ct));

        Assert.Equal(LoginFailure.Denied, e.Failure);
        Assert.Equal("access_denied", e.Error);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task Missing_code_fails_login()
    {
        var e = await Assert.ThrowsAsync<LoginException>(() =>
            _flow.SignInAsync(Origin, null, Options, Browser(s => $"state={s}"), Ct));

        Assert.Equal(LoginFailure.MissingCode, e.Failure);
    }

    [Fact]
    public async Task Vault_failure_unregisters_device()
    {
        _vault.FailOnSet = true;
        RespondLogin();
        _server.Respond(HttpStatusCode.Created, RegistrationJson);
        _server.Respond(HttpStatusCode.OK, AccountJson);
        _server.Respond(HttpStatusCode.NoContent); // DELETE /devices/current
        _server.Respond(HttpStatusCode.NoContent); // logout

        await Assert.ThrowsAsync<IOException>(() =>
            _flow.SignInAsync(Origin, null, Options, Browser(s => $"code=c1&state={s}"), Ct));

        var unregister = _server.Requests[4];
        Assert.Equal(HttpMethod.Delete, unregister.Method);
        Assert.Equal("https://files.example.com/api/sync/v1/devices/current", unregister.Uri.AbsoluteUri);
        Assert.Equal("Bearer syd_new", unregister.Header("Authorization"));
        Assert.Equal("https://files.example.com/api/auth/logout", _server.Requests[5].Uri.AbsoluteUri);
        Assert.Empty(_store.Load());
    }

    [Fact]
    public async Task Relogin_revokes_previous_token()
    {
        var earlier = new Account("srv:u1", AccountStore.Key16("srv:u1"), new Uri("https://old.example.com/"), "u1", "jens",
            "Jens", "Old", Now.AddDays(-3));
        _store.Save(earlier);
        await _vault.SetAsync("srv:u1", "syd_old");
        RespondHappyPath(withPrevious: true);

        var account = await _flow.SignInAsync(Origin, null, Options, Browser(s => $"code=c1&state={s}"), Ct, null, "srv:u1");

        var revoke = _server.Requests[4];
        Assert.Equal(HttpMethod.Delete, revoke.Method);
        Assert.Equal("https://old.example.com/api/sync/v1/devices/current", revoke.Uri.AbsoluteUri);
        Assert.Equal("Bearer syd_old", revoke.Header("Authorization"));
        Assert.Equal("syd_new", await _vault.GetAsync("srv:u1"));
        Assert.Equal(Origin, account.Origin);
        Assert.Equal(earlier.AddedAt, account.AddedAt);
        Assert.Equal(earlier.Origin, account.FolderOrigin);
        Assert.Equal(account, Assert.Single(_store.Load()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other:u1")] // another account is signed in again
    public async Task Account_stored_with_another_address_is_left_alone_unless_it_is_signed_in_again(string? signInAgainKey)
    {
        var stored = new Account("srv:u1", AccountStore.Key16("srv:u1"), new Uri("https://nas.local/"), "u1", "jens", "Jens", "Old", Now);
        _store.Save(stored);
        await _vault.SetAsync("srv:u1", "syd_old");
        RespondLogin();
        _server.Respond(HttpStatusCode.NoContent); // logout

        var e = await Assert.ThrowsAsync<AccountAtOtherAddressException>(() =>
            _flow.SignInAsync(Origin, "jens", Options, Browser(s => $"code=c1&state={s}"), Ct, null, signInAgainKey));

        Assert.Equal(stored, e.Existing);
        Assert.Equal(stored, Assert.Single(_store.Load()));
        Assert.Equal("syd_old", await _vault.GetAsync("srv:u1"));
        // Not even registered: at the same server that would revoke the device of the stored account.
        Assert.Equal(["/api/auth/app/token", "/api/sync/v1/account", "/api/auth/logout"], _server.Requests.Select(r => r.Uri.AbsolutePath));
    }

    [Fact]
    public async Task Account_that_changes_after_the_registration_does_not_replace_a_stored_one()
    {
        var stored = new Account("srv:u1", AccountStore.Key16("srv:u1"), new Uri("https://nas.local/"), "u1", "jens", "Jens", "Old", Now);
        _store.Save(stored);
        await _vault.SetAsync("srv:u1", "syd_old");
        RespondTokens();
        _server.Respond(HttpStatusCode.OK, AccountJson.Replace("srv:u1", "srv2:u1"));
        _server.Respond(HttpStatusCode.Created, RegistrationJson);
        _server.Respond(HttpStatusCode.OK, AccountJson);
        _server.Respond(HttpStatusCode.NoContent); // DELETE /devices/current
        _server.Respond(HttpStatusCode.NoContent); // logout

        await Assert.ThrowsAsync<AccountAtOtherAddressException>(() =>
            _flow.SignInAsync(Origin, "jens", Options, Browser(s => $"code=c1&state={s}"), Ct));

        Assert.Equal(stored, Assert.Single(_store.Load()));
        Assert.Equal("syd_old", await _vault.GetAsync("srv:u1"));
        Assert.Equal("Bearer syd_new", _server.Requests[4].Header("Authorization"));
        Assert.Equal(HttpMethod.Delete, _server.Requests[4].Method);
    }

    [Fact]
    public async Task Signing_in_again_at_another_address_keeps_the_sync_folder()
    {
        var http = new Uri("http://192.168.1.5:8080/");
        _store.Save(new Account("srv:u1", AccountStore.Key16("srv:u1"), http, "u1", "jens", "Jens", "Old", Now));

        RespondHappyPath();
        var account = await _flow.SignInAsync(Origin, "jens", Options, Browser(s => $"code=c1&state={s}"), Ct, null, "srv:u1");
        Assert.Equal((Origin, http), (account.Origin, account.FolderOrigin));

        // It stays so at the next sign-in, however it was started.
        await _vault.DeleteAsync("srv:u1");
        RespondHappyPath();
        account = await _flow.SignInAsync(Origin, null, Options, Browser(s => $"code=c1&state={s}"), Ct);
        Assert.Equal(http, account.FolderOrigin);
        Assert.Equal(account, Assert.Single(new AccountStore(_dir).Load()));
    }

    [Fact]
    public async Task Relogin_succeeds_when_previous_token_cannot_be_revoked()
    {
        _store.Save(new Account("srv:u1", AccountStore.Key16("srv:u1"), Origin, "u1", "jens", "Jens", "Old", Now));
        await _vault.SetAsync("srv:u1", "syd_old");
        RespondLogin();
        _server.Respond(HttpStatusCode.Created, RegistrationJson);
        _server.Respond(HttpStatusCode.OK, AccountJson);
        _server.Respond(HttpStatusCode.Unauthorized, """{"statusCode":401,"code":"device_revoked","message":"revoked"}""");
        _server.Respond(HttpStatusCode.NoContent);

        await _flow.SignInAsync(Origin, null, Options, Browser(s => $"code=c1&state={s}"), Ct);

        Assert.Equal("syd_new", await _vault.GetAsync("srv:u1"));
    }

    [Fact]
    public async Task Session_is_ended_with_refresh_cookie()
    {
        RespondHappyPath();

        await _flow.SignInAsync(Origin, null, Options, Browser(s => $"code=c1&state={s}"), Ct);

        var logout = _server.Requests[^1];
        Assert.Equal(HttpMethod.Post, logout.Method);
        Assert.Equal("https://files.example.com/api/auth/logout", logout.Uri.AbsoluteUri);
        Assert.Equal("synclet_refresh=syr_refresh", logout.Header("Cookie"));
        Assert.Null(logout.Header("Authorization"));
    }

    [Fact]
    public async Task End_session_ignores_errors()
    {
        _server.Respond(_ => throw new HttpRequestException("connection refused"));
        var auth = new AuthClient(new HttpClient(_server), Origin);

        await auth.EndSessionAsync("syr_refresh", Ct);

        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task Device_name_is_truncated_on_char_boundary()
    {
        _server.Respond(HttpStatusCode.Created, RegistrationJson);
        var auth = new AuthClient(new HttpClient(_server), Origin);
        var name = new string('a', 99) + "😀" + "tail";
        var version = new string('1', 39) + "é" + "x"; // precomposed é: one UTF-16 unit, fits exactly
        var combining = new string('2', 39) + "é"; // e + combining acute: one text element, two units

        await auth.RegisterDeviceAsync("jwt", name, "linux", version, null, Ct);

        using var body = JsonDocument.Parse(_server.Last.BodyText);
        Assert.Equal(new string('a', 99), body.RootElement.GetProperty("name").GetString());
        Assert.Equal(new string('1', 39) + "é", body.RootElement.GetProperty("appVersion").GetString());
        Assert.False(body.RootElement.TryGetProperty("installationId", out _));
        Assert.Equal(new string('2', 39), AuthClient.Truncate(combining, 40));
        Assert.Equal("short", AuthClient.Truncate("short", 40));
    }

    [Fact]
    public void Installation_id_matches_reference()
    {
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synclet-sync-installation:abc")));

        Assert.Equal("f1df8e1b20cc5caf08811e2ae9db3656288089840646dc67651840d94b6b447d", expected);
        Assert.Equal(expected, InstallationId.From("abc"));
        Assert.Equal(expected, InstallationId.From("abc\n")); // /etc/machine-id ends with a newline
        Assert.Null(InstallationId.From("  "));
    }

    [Fact]
    public void Pkce_values_have_reference_format()
    {
        var (verifier, challenge, state) = Pkce.Create();

        Assert.Matches("^[A-Za-z0-9_-]{43}$", verifier);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", challenge);
        Assert.Matches("^[A-Za-z0-9_-]{22}$", state);
        Assert.Equal(challenge, Pkce.ChallengeFor(verifier));
        // RFC 7636 appendix B.
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", Pkce.ChallengeFor("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }

    [Fact]
    public async Task Receiver_ignores_other_paths_and_stops_on_cancel()
    {
        await using var receiver = LoopbackReceiver.Start();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var wait = receiver.WaitForCodeAsync("s", cts.Token);

        using var other = await _browser.GetAsync(receiver.RedirectUri + "/favicon.ico", Ct);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.False(wait.IsCompleted);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    [Theory]
    [InlineData("?state=%ZZ&code=a", LoginFailure.StateMismatch)]
    [InlineData("?state=s1%&code=a", LoginFailure.StateMismatch)]
    [InlineData("?%ZZ=%&state=s1", LoginFailure.MissingCode)]
    [InlineData("?state=s1&error=%E4%", LoginFailure.Denied)]
    public async Task Receiver_refuses_a_malformed_redirect(string query, LoginFailure expected)
    {
        await using var receiver = LoopbackReceiver.Start();
        var wait = receiver.WaitForCodeAsync("s1", Ct);

        // Raw: HttpClient would escape the lone percent signs.
        var uri = new Uri(receiver.RedirectUri);
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, uri.Port, Ct);
        await using var stream = client.GetStream();
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
            $"GET {uri.AbsolutePath}{query} HTTP/1.1\r\nHost: {uri.Authority}\r\nConnection: close\r\n\r\n"), Ct);
        using var reader = new StreamReader(stream);
        var status = await reader.ReadLineAsync(Ct);

        Assert.StartsWith("HTTP/1.1 400", status);
        var e = await Assert.ThrowsAsync<LoginException>(() => wait.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Equal(expected, e.Failure);
    }

    [Fact]
    public async Task Receiver_answers_with_close_page()
    {
        await using var receiver = LoopbackReceiver.Start();
        var wait = receiver.WaitForCodeAsync("s1", Ct);

        using var res = await _browser.GetAsync(receiver.RedirectUri + "?code=a%2Bb&state=s1", Ct);

        Assert.Equal("a+b", await wait);
        Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
        var html = await res.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Du kannst dieses Fenster schließen", html);
        Assert.Contains("You can close this window", html);
    }

    [Fact]
    public async Task Sign_out_deletes_device_token_and_account()
    {
        var account = new Account("srv:u1", AccountStore.Key16("srv:u1"), Origin, "u1", "jens", "Jens", "Laptop", Now);
        _store.Save(account);
        var data = _store.DataDirectory(account);
        await File.WriteAllTextAsync(Path.Combine(data, "state.db"), "x", Ct);
        await _vault.SetAsync("srv:u1", "syd_tok");
        _server.Respond(HttpStatusCode.NoContent);

        await _flow.SignOutAsync(account, Ct);

        Assert.Equal(HttpMethod.Delete, _server.Last.Method);
        Assert.Equal("https://files.example.com/api/sync/v1/devices/current", _server.Last.Uri.AbsoluteUri);
        Assert.Equal("Bearer syd_tok", _server.Last.Header("Authorization"));
        Assert.Null(await _vault.GetAsync("srv:u1"));
        Assert.Empty(_store.Load());
        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public async Task Sign_out_succeeds_offline()
    {
        var account = new Account("srv:u1", AccountStore.Key16("srv:u1"), Origin, "u1", "jens", "Jens", "Laptop", Now);
        _store.Save(account);
        await _vault.SetAsync("srv:u1", "syd_tok");
        _server.Respond(_ => throw new HttpRequestException("offline"));

        await _flow.SignOutAsync(account, Ct);

        Assert.Null(await _vault.GetAsync("srv:u1"));
        Assert.Empty(_store.Load());
    }

    [Fact]
    public void Account_store_survives_reload()
    {
        var a = new Account("srv:u1", AccountStore.Key16("srv:u1"), Origin, "u1", "jens", "Jens", "Laptop",
            new DateTimeOffset(2026, 11, 29, 10, 0, 0, 123, TimeSpan.FromHours(1)));
        var b = a with { Key = "srv:u2", Key16 = AccountStore.Key16("srv:u2"), UserId = "u2", Slug = "anna" };
        _store.Save(a);
        _store.Save(b);
        _store.Save(a with { DisplayName = "Jens Neu" });

        var reloaded = new AccountStore(_dir).Load();

        Assert.Equal([a with { DisplayName = "Jens Neu" }, b], reloaded);
        Assert.Equal(["accounts.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
        Assert.Equal(Path.Combine(_dir, a.Key16) + Path.DirectorySeparatorChar, _store.DataDirectory(a));

        _store.Remove("srv:u1");
        Assert.Equal([b], new AccountStore(_dir).Load());
    }

    [Fact]
    public void Tampered_key16_cannot_escape_store()
    {
        var outside = Path.Combine(_dir, "x");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "x");
        var store = new AccountStore(Path.Combine(_dir, "store"));
        var tampered = new Account("srv:u1", "../x", Origin, "u1", "jens", "Jens", "Laptop", Now);

        store.Save(tampered);
        var data = store.DataDirectory(tampered);
        store.Remove("srv:u1");
        store.Save(tampered with { Key = "srv:u2" });

        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        Assert.Equal(Path.Combine(_dir, "store", AccountStore.Key16("srv:u1")) + Path.DirectorySeparatorChar, data);
        Assert.Equal(AccountStore.Key16("srv:u2"), Assert.Single(store.Load()).Key16);
    }

    [Fact]
    public void Tampered_file_key16_is_recomputed_on_load()
    {
        var account = new Account("srv:u1", AccountStore.Key16("srv:u1"), Origin, "u1", "jens", "Jens", "Laptop", Now);
        _store.Save(account);
        var file = Path.Combine(_dir, "accounts.json");
        File.WriteAllText(file, File.ReadAllText(file).Replace(account.Key16, "../../evil"));

        Assert.Equal(account, Assert.Single(new AccountStore(_dir).Load()));
    }

    [Fact]
    public async Task Cancelled_account_fetch_unregisters_device()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        RespondLogin();
        _server.Respond(HttpStatusCode.Created, RegistrationJson);
        _server.Respond(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        _server.Respond(HttpStatusCode.NoContent); // DELETE /devices/current
        _server.Respond(HttpStatusCode.NoContent); // logout

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _flow.SignInAsync(Origin, null, Options, Browser(s => $"code=c1&state={s}"), cts.Token));

        var unregister = _server.Requests[4];
        Assert.Equal(HttpMethod.Delete, unregister.Method);
        Assert.Equal("https://files.example.com/api/sync/v1/devices/current", unregister.Uri.AbsoluteUri);
        Assert.Equal("Bearer syd_new", unregister.Header("Authorization"));
        Assert.Equal("https://files.example.com/api/auth/logout", _server.Requests[5].Uri.AbsoluteUri);
        Assert.Empty(_vault.Tokens);
        Assert.Empty(_store.Load());
    }

    [Theory]
    [InlineData("linux", "Linux")]
    [InlineData("windows", "Windows")]
    public async Task Empty_device_name_falls_back_to_platform(string platform, string expected)
    {
        RespondHappyPath();

        await _flow.SignInAsync(Origin, null, Options with { Platform = platform, ClientId = platform, DeviceName = "  " },
            Browser(s => $"code=c1&state={s}"), Ct);

        using var body = JsonDocument.Parse(_server.Requests[2].BodyText);
        Assert.Equal(expected, body.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void Empty_store_loads_nothing() => Assert.Empty(new AccountStore(_dir).Load());

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
