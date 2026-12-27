using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Synclet.Sync.Core.Tests.Fakes;

/// <summary>Certificates made for one test run; nothing is stored.</summary>
public static class TestCertificates
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public static string Fingerprint(X509Certificate2 certificate) => Convert.ToHexString(SHA256.HashData(certificate.RawData));

    /// <summary>For localhost and 127.0.0.1, unless <paramref name="name"/> says otherwise.</summary>
    public static X509Certificate2 SelfSigned(string? name = null, int fromDays = -10, int toDays = 90)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Usable(Request(key, name).CreateSelfSigned(Now.AddDays(fromDays), Now.AddDays(toDays)));
    }

    public static X509Certificate2 Authority()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Synclet Test CA " + Guid.NewGuid().ToString("N"), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return request.CreateSelfSigned(Now.AddDays(-20), Now.AddDays(200));
    }

    public static X509Certificate2 IssuedBy(X509Certificate2 authority, string? name = null, int fromDays = -10, int toDays = 90)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var issued = Request(key, name).Create(authority, Now.AddDays(fromDays), Now.AddDays(toDays), RandomNumberGenerator.GetBytes(12));
        return Usable(issued.CopyWithPrivateKey(key));
    }

    private static CertificateRequest Request(ECDsa key, string? name)
    {
        var request = new CertificateRequest("CN=" + (name ?? "localhost"), key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name ?? "localhost");
        if (name is null) names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        return request;
    }

    /// <summary>Windows cannot serve TLS with an ephemeral key.</summary>
    private static X509Certificate2 Usable(X509Certificate2 certificate)
    {
        using (certificate) return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
    }
}

/// <summary>
/// A real TLS server on a free port of 127.0.0.1 that answers HTTP/1.1 with a handler (404 without one).
/// Every request has its own connection, so a new <see cref="Certificate"/> counts from the next request on.
/// <see cref="Requests"/> holds the head of whatever arrived after a handshake.
/// </summary>
public sealed class TlsServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly HttpMessageInvoker? _handler;
    private readonly ConcurrentDictionary<TcpClient, bool> _open = new();
    private readonly Task _accepting;
    private volatile X509Certificate2 _certificate;
    private int _connections;

    public TlsServer(X509Certificate2 certificate, HttpMessageHandler? handler = null)
    {
        _certificate = certificate;
        _handler = handler is null ? null : new HttpMessageInvoker(handler, disposeHandler: false);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public Uri Origin => new($"https://localhost:{Port}/");

    public ConcurrentQueue<string> Requests { get; } = new();

    public int Connections => Volatile.Read(ref _connections);

    public string Fingerprint => TestCertificates.Fingerprint(_certificate);

    /// <summary>Shows another certificate from now on and ends the open connections.</summary>
    public void Change(X509Certificate2 certificate)
    {
        _certificate = certificate;
        foreach (var client in _open.Keys) client.Close();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                Interlocked.Increment(ref _connections);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        _open[client] = true;
        try
        {
            await using var tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
            if (await ReadHeadAsync(tls) is not { } head) return; // the client refused the certificate
            Requests.Enqueue(head);
            using var request = await ReadRequestAsync(tls, head);
            using var response = _handler is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : await _handler.SendAsync(request, _stop.Token);
            await WriteAsync(tls, response, request.Method == HttpMethod.Head);
            await tls.ShutdownAsync();
        }
        catch (Exception)
        {
            // Refused by the client, or the connection was ended.
        }
        finally
        {
            _open.TryRemove(client, out _);
            client.Dispose();
        }
    }

    private async Task<string?> ReadHeadAsync(Stream stream)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, _stop.Token) == 1)
        {
            head.Add(one[0]);
            if (head.Count >= 4 && head[^1] == '\n' && head[^2] == '\r' && head[^3] == '\n')
                return Encoding.ASCII.GetString([.. head]);
        }
        return head.Count == 0 ? null : Encoding.ASCII.GetString([.. head]);
    }

    private async Task<HttpRequestMessage> ReadRequestAsync(Stream stream, string head)
    {
        var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var start = lines[0].Split(' ');
        var headers = lines.Skip(1).Select(l => l.Split(": ", 2)).ToList();
        string? Value(string name) => headers.FirstOrDefault(h => h[0].Equals(name, StringComparison.OrdinalIgnoreCase))?[1];
        var body = new MemoryStream();
        if (Value("Transfer-Encoding") == "chunked")
        {
            while (true)
            {
                var size = int.Parse(await ReadLineAsync(stream), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                await CopyAsync(stream, body, size);
                await ReadLineAsync(stream);
                if (size == 0) break;
            }
        }
        else if (Value("Content-Length") is { } length)
        {
            await CopyAsync(stream, body, long.Parse(length, CultureInfo.InvariantCulture));
        }
        body.Position = 0;
        var request = new HttpRequestMessage(new HttpMethod(start[0]), new Uri(Origin, start[1])) { Content = new StreamContent(body) };
        foreach (var h in headers)
            if (!request.Headers.TryAddWithoutValidation(h[0], h[1])) request.Content.Headers.TryAddWithoutValidation(h[0], h[1]);
        request.Content.Headers.ContentLength = body.Length;
        return request;
    }

    private async Task<string> ReadLineAsync(Stream stream)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, _stop.Token) == 1 && one[0] != '\n') line.Append((char)one[0]);
        return line.ToString().TrimEnd('\r');
    }

    private async Task CopyAsync(Stream from, Stream to, long count)
    {
        var buffer = new byte[8192];
        while (count > 0)
        {
            var read = await from.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), _stop.Token);
            if (read == 0) throw new IOException("The request broke off.");
            await to.WriteAsync(buffer.AsMemory(0, read));
            count -= read;
        }
    }

    /// <summary>The body ends with the connection, so an event stream can stay open.</summary>
    private async Task WriteAsync(Stream stream, HttpResponseMessage response, bool headOnly)
    {
        var head = new StringBuilder($"HTTP/1.1 {(int)response.StatusCode} X\r\nConnection: close\r\n");
        foreach (var h in response.Headers.Concat(response.Content.Headers))
            foreach (var v in h.Value)
                head.Append(h.Key).Append(": ").Append(v).Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.Append("\r\n").ToString()), _stop.Token);
        await stream.FlushAsync(_stop.Token);
        if (headOnly) return;
        await using var body = await response.Content.ReadAsStreamAsync(_stop.Token);
        var buffer = new byte[8192];
        int read;
        while ((read = await body.ReadAsync(buffer, _stop.Token)) > 0)
        {
            await stream.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            await stream.FlushAsync(_stop.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _accepting;
        foreach (var client in _open.Keys) client.Close();
        _handler?.Dispose();
    }
}
