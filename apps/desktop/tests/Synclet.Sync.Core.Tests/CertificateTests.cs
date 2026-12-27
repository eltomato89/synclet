using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Synclet.Sync.Core.Accounts;
using Synclet.Sync.Core.Api;
using Synclet.Sync.Core.Auth;
using Synclet.Sync.Core.Engine;
using Synclet.Sync.Core.Hosting;
using Synclet.Sync.Core.State;
using Synclet.Sync.Core.Tests.Fakes;

namespace Synclet.Sync.Core.Tests;

/// <summary>Certificate validation and pinning against a real TLS server with certificates made here.</summary>
public sealed class CertificateTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("synclet-tls-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, Uri uri)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "syd_secret");
        using var response = await client.SendAsync(request, Ct).WaitAsync(Wait, Ct);
        return response.StatusCode;
    }

    /// <summary>The request fails because of the certificate, and the server got nothing of it.</summary>
    private static async Task<ServerCertificate> RefusedAsync(HttpClient client, Uri uri, TlsServer server)
    {
        var (connections, requests) = (server.Connections, server.Requests.Count);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(client, uri));
        var refused = ServerCertificateException.Find(error);
        Assert.NotNull(refused);
        Assert.True(server.Connections > connections);
        Assert.Equal(requests, server.Requests.Count);
        return refused.Certificate;
    }

    // ------------------------------------------------------------ validation

    [Fact]
    public async Task Self_signed_certificate_is_refused_by_default()
    {
        using var certificate = TestCertificates.SelfSigned();
        await using var server = new TlsServer(certificate);
        using var client = SyncHttp.CreateClient();

        var refused = await RefusedAsync(client, server.Origin, server);

        Assert.Equal(new ServerCertificate("localhost", server.Fingerprint, new DateTimeOffset(certificate.NotAfter),
            CertificateIssues.SelfSigned), refused);
        Assert.Same(SyncHttp.Shared, SyncHttp.For(server.Origin, null));
        await RefusedAsync(SyncHttp.Shared, server.Origin, server);
    }

    [Theory]
    [InlineData("self-expired", CertificateIssues.SelfSigned | CertificateIssues.Expired)]
    [InlineData("self-future", CertificateIssues.SelfSigned | CertificateIssues.NotYetValid)]
    [InlineData("self-name", CertificateIssues.SelfSigned | CertificateIssues.WrongName)]
    [InlineData("ca", CertificateIssues.UnknownIssuer)]
    public async Task Untrusted_certificates_are_refused_with_their_reason_and_can_be_accepted(string kind, CertificateIssues issues)
    {
        using var authority = TestCertificates.Authority();
        using var certificate = kind switch
        {
            "self-expired" => TestCertificates.SelfSigned(fromDays: -20, toDays: -2),
            "self-future" => TestCertificates.SelfSigned(fromDays: 2, toDays: 20),
            "self-name" => TestCertificates.SelfSigned("other.example"),
            _ => TestCertificates.IssuedBy(authority),
        };
        await using var server = new TlsServer(certificate);
        using var client = SyncHttp.CreateClient();

        Assert.Equal(issues, (await RefusedAsync(client, server.Origin, server)).Issues);

        using var accepted = SyncHttp.CreateClient(server.Origin, server.Fingerprint);
        Assert.Equal(HttpStatusCode.NotFound, await SendAsync(accepted, server.Origin));
    }

    [Theory]
    [InlineData("good", CertificateIssues.None)]
    [InlineData("name", CertificateIssues.WrongName)]
    [InlineData("expired", CertificateIssues.Expired)]
    public async Task Certificate_of_a_trusted_authority_is_accepted_only_when_valid(string kind, CertificateIssues issues)
    {
        using var authority = TestCertificates.Authority();
        using var certificate = kind switch
        {
            "name" => TestCertificates.IssuedBy(authority, "other.example"),
            "expired" => TestCertificates.IssuedBy(authority, fromDays: -15, toDays: -2),
            _ => TestCertificates.IssuedBy(authority),
        };
        await using var server = new TlsServer(certificate);
        // The machine's trust is not touched: the same callback in a handler that trusts the test authority. A pin of
        // another certificate must not get in the way of a trusted one.
        foreach (var pin in new[] { null, new string('A', 64) })
        {
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            policy.CustomTrustStore.Add(authority);
            using var client = new HttpClient(new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    CertificateChainPolicy = policy,
                    RemoteCertificateValidationCallback = CertificateValidation.Callback(server.Origin, pin),
                },
            });

            if (issues == CertificateIssues.None) Assert.Equal(HttpStatusCode.NotFound, await SendAsync(client, server.Origin));
            else Assert.Equal(issues, (await RefusedAsync(client, server.Origin, server)).Issues);
        }
    }

    // ------------------------------------------------------------ pins

    [Fact]
    public async Task Accepted_certificate_works_and_another_one_of_the_same_host_is_refused()
    {
        using var first = TestCertificates.SelfSigned();
        using var second = TestCertificates.SelfSigned();
        await using var server = new TlsServer(first);
        var client = SyncHttp.For(server.Origin, server.Fingerprint);
        Assert.Same(client, SyncHttp.For(server.Origin, server.Fingerprint.ToLowerInvariant()));

        Assert.Equal(HttpStatusCode.NotFound, await SendAsync(client, server.Origin));
        Assert.Contains("Bearer syd_secret", Assert.Single(server.Requests));

        server.Change(second);
        Assert.Equal(TestCertificates.Fingerprint(second), (await RefusedAsync(client, server.Origin, server)).Sha256);

        server.Change(first);
        Assert.Equal(HttpStatusCode.NotFound, await SendAsync(client, server.Origin));
    }

    [Fact]
    public async Task Accepted_certificate_counts_for_no_other_host_or_port()
    {
        using var certificate = TestCertificates.SelfSigned();
        await using var server = new TlsServer(certificate);
        await using var otherPort = new TlsServer(certificate);
        using var client = SyncHttp.CreateClient(server.Origin, server.Fingerprint);

        Assert.Equal(HttpStatusCode.NotFound, await SendAsync(client, server.Origin));
        await RefusedAsync(client, otherPort.Origin, otherPort);
        await RefusedAsync(client, new Uri($"https://127.0.0.1:{server.Port}/"), server);

        // The handler's callback alone refuses another host as well (a connection to an https proxy).
        using var direct = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = CertificateValidation.Callback(server.Origin, server.Fingerprint),
            },
        });
        Assert.Equal(HttpStatusCode.NotFound, await SendAsync(direct, server.Origin));
        await RefusedAsync(direct, new Uri($"https://127.0.0.1:{server.Port}/"), server);
    }

    [Fact]
    public async Task Accepted_certificate_works_for_an_ip_address()
    {
        using var certificate = TestCertificates.SelfSigned();
        await using var server = new TlsServer(certificate);
        var origin = new Uri($"https://127.0.0.1:{server.Port}/");
        using var client = SyncHttp.CreateClient(origin, server.Fingerprint);

        Assert.Equal(HttpStatusCode.NotFound, await SendAsync(client, origin));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AB")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task Damaged_pin_accepts_nothing(string pin)
    {
        using var certificate = TestCertificates.SelfSigned();
        await using var server = new TlsServer(certificate);
        using var client = SyncHttp.CreateClient(server.Origin, pin);

        await RefusedAsync(client, server.Origin, server);
    }

    [Fact]
    public async Task Redirects_are_not_followed_with_an_accepted_certificate()
    {
        using var certificate = TestCertificates.SelfSigned();
        await using var elsewhere = new TlsServer(certificate);
        await using var server = new TlsServer(certificate, new Answers(_ =>
        {
            var res = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            res.Headers.Location = elsewhere.Origin;
            return res;
        }));
        using var client = SyncHttp.CreateClient(server.Origin, server.Fingerprint);

        Assert.Equal(HttpStatusCode.TemporaryRedirect, await SendAsync(client, server.Origin));
        Assert.Equal(0, elsewhere.Connections);
    }

    [Fact]
    public void Fingerprint_is_shown_like_openssl_prints_it()
    {
        var sha = string.Concat(Enumerable.Range(0, 32).Select(i => i.ToString("x2", CultureInfo.InvariantCulture)));
        Assert.Equal("00:01:02:03:04:05:06:07\n08:09:0A:0B:0C:0D:0E:0F\n10:11:12:13:14:15:16:17\n18:19:1A:1B:1C:1D:1E:1F",
            ServerCertificate.Format(sha));
    }

    // ------------------------------------------------------------ first contact and sign-in

    [Fact]
    public async Task Check_returns_the_untrusted_certificate_and_sends_nothing()
    {
        using var certificate = TestCertificates.SelfSigned();
        await using var server = new TlsServer(certificate);

        var found = await SyncHttp.CheckCertificateAsync(server.Origin, Ct);

        Assert.Equal(server.Fingerprint, found?.Sha256);
        Assert.Empty(server.Requests);
        // Plain http to this device has no certificate; nothing is asked.
        Assert.Null(await SyncHttp.CheckCertificateAsync(new Uri("http://localhost:1/"), Ct));
    }

    [Fact]
    public async Task Check_reports_an_unreachable_server_as_a_network_error()
    {
        var closed = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();

        var error = await Assert.ThrowsAsync<SyncApiException>(() => SyncHttp.CheckCertificateAsync(new Uri($"https://127.0.0.1:{port}/"), Ct));

        Assert.True(error.IsTransport);
        Assert.Null(ServerCertificateException.Find(error));
    }

    [Fact]
    public async Task Sign_in_sends_nothing_before_the_certificate_was_accepted_and_stores_it_after()
    {
        const string account = """{"organizationId":"srv:u1","userId":"u1","slug":"jens","displayName":"Jens","role":"USER","cursor":"0","spaces":[]}""";
        using var certificate = TestCertificates.SelfSigned();
        await using var server = new TlsServer(certificate, new Answers(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/auth/app/token" => Json("""{"accessToken":"jwt_access","refreshToken":"syr_refresh"}"""),
            "/api/sync/v1/devices" => Json("""{"device":{"id":"d1","name":"PC","platform":"windows","appVersion":"1","createdAt":"2026-11-29T10:00:00.000Z","lastSeenAt":null},"token":"syd_new","account":ACCOUNT}""".Replace("ACCOUNT", account)),
            "/api/sync/v1/account" => Json(account),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
        }));
        var store = new AccountStore(_dir);
        var vault = new MemoryVault();
        var login = new LoginFlow(store, vault, TimeProvider.System);
        var options = new LoginOptions("windows", "windows", "1", "PC", "id");
        using var browser = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        async Task Browse(Uri uri)
        {
            var query = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            using var _ = await browser.GetAsync($"{query["redirect_uri"]}?code=c1&state={query["state"]}", Ct);
        }

        var error = await Assert.ThrowsAsync<SyncApiException>(() => login.SignInAsync(server.Origin, null, options, Browse, Ct));
        Assert.NotNull(ServerCertificateException.Find(error));
        Assert.Empty(server.Requests);
        Assert.Empty(store.Load());

        var signedIn = await login.SignInAsync(server.Origin, null, options, Browse, Ct, server.Fingerprint);
        Assert.Equal(server.Fingerprint, signedIn.CertificateSha256);
        Assert.Equal(signedIn, Assert.Single(new AccountStore(_dir).Load()));
        Assert.Equal("syd_new", await vault.GetAsync("srv:u1"));
        Assert.Contains(server.Requests, r => r.Contains("Bearer syd_new", StringComparison.Ordinal));

        // Signing out uses the accepted certificate too.
        var before = server.Requests.Count;
        await login.SignOutAsync(signedIn, Ct);
        Assert.StartsWith("DELETE /api/sync/v1/devices/current", server.Requests.ElementAt(before));
    }

    [Theory]
    [InlineData("http://192.168.1.5:8080/")]
    [InlineData("http://files.example.com/")]
    public async Task Sign_in_refuses_plain_http_to_another_device(string origin)
    {
        var login = new LoginFlow(new AccountStore(_dir), new MemoryVault(), TimeProvider.System);
        await Assert.ThrowsAsync<HttpsRequiredException>(() => login.SignInAsync(new Uri(origin), null,
            new LoginOptions("windows", "windows", "1", "PC", "id"), _ => throw new InvalidOperationException("browser opened"), Ct));
    }

    // ------------------------------------------------------------ stored accounts

    [Fact]
    public void Accounts_of_earlier_versions_load_and_keep_everything_when_a_certificate_is_accepted()
    {
        File.WriteAllText(Path.Combine(_dir, "accounts.json"), """
            {"version":1,"accounts":[{"key":"srv:u1","key16":"0c0d69c1eb2ad7df","origin":"http://192.168.1.5:8080/","userId":"u1",
             "slug":"jens","displayName":"Jens","deviceName":"PC","addedAt":"2026-11-30T09:00:00+00:00"},
             {"key":"srv:u2","key16":"x","origin":"https://nas.local/","userId":"u2","slug":"anna","displayName":"Anna",
             "deviceName":"PC","addedAt":"2026-11-30T09:00:00+00:00"}]}
            """);
        var store = new AccountStore(_dir);

        var accounts = store.Load();
        Assert.All(accounts, a => Assert.True(a.CertificateSha256 is null && a.FolderOrigin is null));
        Assert.True(ServerUrl.IsUnencrypted(accounts[0].Origin)); // stays, with a note in the UI

        var sha = new string('A', 64);
        Assert.Null(store.AcceptCertificate("srv:u2", new Uri("https://nas.local:8443/"), sha));
        Assert.Null(store.AcceptCertificate("srv:u3", accounts[1].Origin, sha));
        Assert.Equal(accounts, store.Load());
        Assert.Equal(accounts[1] with { CertificateSha256 = sha }, store.AcceptCertificate("srv:u2", accounts[1].Origin, sha));
        Assert.Equal([accounts[0], accounts[1] with { CertificateSha256 = sha }], new AccountStore(_dir).Load());
    }

    // ------------------------------------------------------------ a running account

    [Fact]
    public async Task Changed_certificate_pauses_the_account_and_keeps_data_and_queue()
    {
        using var first = TestCertificates.SelfSigned();
        using var second = TestCertificates.SelfSigned();
        var files = new FakeSyncServer();
        files.AddFile("root", "plan.txt", "0123456789");
        await using var server = new TlsServer(first, new FakeServerHttp(files));
        var account = new Account("srv1:u1", "0123456789abcdef", server.Origin, "u1", "anna", "Anna", "PC", DateTimeOffset.UtcNow,
            server.Fingerprint);
        using var db = SyncStateDb.Open(Path.Combine(_dir, "sync.db"));
        var local = Path.Combine(_dir, "new.txt");
        await File.WriteAllTextAsync(local, "queued", Ct);

        await using (var runtime = Runtime(account, db))
        {
            await runtime.StartAsync(Ct);
            await runtime.ListChildrenAsync(SyncIds.PersonalRoot, Ct);
            await Eventually(() => runtime.Status.State == SyncState.Idle);
            Assert.Contains(server.Requests, r => r.Contains("Bearer " + FakeServerHttp.Token, StringComparison.Ordinal));

            // The open event stream ends with the change: its reconnect finds the new certificate.
            server.Change(second);
            await Eventually(() => runtime.Status.State == SyncState.CertificateRefused);
            var requests = server.Requests.Count;
            runtime.EnqueueUpload(new UploadRequest("new", null, "root", "new.txt", local, null));
            runtime.RequestSync();
            var connections = server.Connections;
            await Eventually(() => server.Connections >= connections + 2);

            Assert.Equal(SyncProblem.CertificateRefused, Assert.Single(runtime.Status.Problems).Code);
            Assert.Contains("geändert", runtime.Status.Problems[0].Message);
            Assert.Equal(1, runtime.Status.PendingUploads);
            Assert.Equal(["plan.txt"], runtime.GetChildren(SyncIds.PersonalRoot).Select(c => c.Name));
            Assert.Equal(requests, server.Requests.Count); // no token, no data

            // The accepted certificate is back: goes on without a question.
            server.Change(first);
            runtime.RequestSync();
            await Eventually(() => runtime.Status is { State: SyncState.Idle, Problems.Count: 0 });
            server.Change(second);
            await Eventually(() => runtime.Status.State == SyncState.CertificateRefused);
        }

        // The user accepts the new one: the account starts again on the same state.
        await using (var runtime = Runtime(account with { CertificateSha256 = server.Fingerprint }, db))
        {
            await runtime.StartAsync(Ct);
            await Eventually(() => runtime.Status is { State: SyncState.Idle, PendingUploads: 0, Problems.Count: 0 });
            await Eventually(() => runtime.GetChildren(SyncIds.PersonalRoot).Count == 2);
        }
    }

    private static SyncAccountRuntime Runtime(Account account, SyncStateDb db) =>
        SyncAccountRuntime.Create(account, FakeServerHttp.Token, db, new RecordingHost(), new CultureInfo("de-DE"), "Windows");

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met in time");
            await Task.Delay(20, Ct);
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class Answers(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer(request));
    }
}
