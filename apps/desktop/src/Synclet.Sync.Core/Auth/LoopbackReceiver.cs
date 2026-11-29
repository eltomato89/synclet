using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Synclet.Sync.Core.Auth;

/// <summary>
/// Receives the browser's return of the login (RFC 8252 loopback redirect) on
/// <c>http://127.0.0.1:&lt;free port&gt;/callback</c>. The explicit IP prefix needs no URL reservation on Windows.
/// </summary>
public sealed class LoopbackReceiver : IAsyncDisposable
{
    private const int StartAttempts = 3;

    private readonly HttpListener _listener = new();

    private LoopbackReceiver(int port)
    {
        RedirectUri = $"http://127.0.0.1:{port}/callback";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/callback/");
    }

    /// <summary><c>http://127.0.0.1:&lt;port&gt;/callback</c> – exactly what the server accepts for <c>windows</c>/<c>linux</c>.</summary>
    public string RedirectUri { get; }

    /// <summary>
    /// Listens on a free port. If the port was taken between the search and the start, another one is tried
    /// (3 attempts).
    /// </summary>
    public static LoopbackReceiver Start()
    {
        for (var attempt = 1; ; attempt++)
        {
            var receiver = new LoopbackReceiver(FreePort());
            try
            {
                receiver._listener.Start();
                return receiver;
            }
            catch (Exception e) when (e is HttpListenerException or SocketException)
            {
                // Managed Linux reports a port conflict as either.
                receiver._listener.Close();
                if (attempt >= StartAttempts) throw;
            }
        }
    }

    /// <summary>
    /// Waits for <c>/callback?…</c> and returns <c>code</c>. Checks <c>state</c> first (mismatch → forged redirect),
    /// then <c>error</c>, then <c>code</c>; each failure throws <see cref="LoginException"/>. The browser gets a short
    /// page either way. Requests to other paths (favicon) get 404 and do not end the wait.
    /// </summary>
    public async Task<string> WaitForCodeAsync(string expectedState, CancellationToken ct)
    {
        using var registration = ct.Register(() =>
        {
            try { _listener.Stop(); } catch (ObjectDisposedException) { }
        });
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (ct.IsCancellationRequested && e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                throw new OperationCanceledException(ct);
            }

            var path = context.Request.Url?.AbsolutePath.TrimEnd('/');
            if (path != "/callback")
            {
                await RespondAsync(context.Response, HttpStatusCode.NotFound, null).ConfigureAwait(false);
                continue;
            }

            var query = ParseQuery(context.Request.Url?.Query);
            LoginException? failure = null;
            string? code = null;
            if (!query.TryGetValue("state", out var state) || state != expectedState)
                failure = new LoginException(LoginFailure.StateMismatch, null, "The login redirect has a wrong state.");
            else if (query.TryGetValue("error", out var error))
                failure = new LoginException(LoginFailure.Denied, error, $"The login was refused: {error}.");
            else if (!query.TryGetValue("code", out code) || code.Length == 0)
                failure = new LoginException(LoginFailure.MissingCode, null, "The login redirect has no code.");

            await RespondAsync(context.Response, failure == null ? HttpStatusCode.OK : HttpStatusCode.BadRequest,
                failure == null).ConfigureAwait(false);
            if (failure != null) throw failure;
            return code!;
        }
    }

    public ValueTask DisposeAsync()
    {
        try { _listener.Close(); } catch (ObjectDisposedException) { }
        return ValueTask.CompletedTask;
    }

    private static async Task RespondAsync(HttpListenerResponse response, HttpStatusCode status, bool? success)
    {
        try
        {
            response.StatusCode = (int)status;
            if (success is { } ok)
            {
                var (de, en) = ok
                    ? ("Du bist angemeldet. Du kannst dieses Fenster schließen.", "You are signed in. You can close this window.")
                    : ("Die Anmeldung ist fehlgeschlagen. Bitte starte sie in Synclet erneut.",
                        "Signing in failed. Please start it again in Synclet.");
                var html = "<!doctype html><html><head><meta charset=\"utf-8\"><title>Synclet</title></head>"
                    + "<body style=\"font-family:system-ui,sans-serif;margin:48px\"><h1>Synclet</h1>"
                    + $"<p lang=\"de\">{de}</p><p lang=\"en\">{en}</p></body></html>";
                var bytes = Encoding.UTF8.GetBytes(html);
                response.ContentType = "text/html; charset=utf-8";
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            }
            response.Close();
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException)
        {
            // The browser went away; the result counts anyway.
        }
    }

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            var key = Unescape(pair[0]);
            // The first occurrence wins, so an appended duplicate cannot override state or code.
            result.TryAdd(key, pair.Length > 1 ? Unescape(pair[1]) : "");
        }
        return result;
    }

    private static string Unescape(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    private static int FreePort()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        try
        {
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        finally
        {
            socket.Stop();
        }
    }
}

/// <summary>Why the browser's return did not yield a code.</summary>
public enum LoginFailure
{
    /// <summary><c>state</c> differs – possible forgery; nothing was exchanged.</summary>
    StateMismatch,
    /// <summary>The redirect carried <c>error=…</c> (user cancelled, client refused).</summary>
    Denied,
    /// <summary>The redirect carried no <c>code</c>.</summary>
    MissingCode,
}

/// <summary>The browser login failed before any token was issued.</summary>
public sealed class LoginException(LoginFailure failure, string? error, string message) : Exception(message)
{
    public LoginFailure Failure { get; } = failure;

    /// <summary>The <c>error</c> parameter for <see cref="LoginFailure.Denied"/>.</summary>
    public string? Error { get; } = error;
}
