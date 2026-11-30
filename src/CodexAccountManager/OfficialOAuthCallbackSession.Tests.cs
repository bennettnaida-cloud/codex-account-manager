using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CodexAccountManager;

internal static class OfficialOAuthCallbackTests
{
    private static string LoginUrl(int port = 1455) =>
        "https://auth.openai.com/oauth/authorize?state=fixture-state&redirect_uri=" +
        Uri.EscapeDataString($"http://localhost:{port}/auth/callback");
    private static string Callback(int port = 1455) =>
        $"http://localhost:{port}/auth/callback?code=fixture%2Bcode&state=fixture-state&scope=ignored";

    internal static async Task ValidateAsync()
    {
        using var session = OfficialOAuthCallbackSession.TryCreate(LoginUrl(), default)
            ?? throw new InvalidOperationException("Callback session missing.");
        var uri = session.ValidateCallback(Callback());
        if (uri.Host != "127.0.0.1" || uri.Query.Contains("scope") || !uri.Query.Contains("fixture%2Bcode"))
            throw new InvalidOperationException("Callback must use trusted destination and encode the code once.");
        using var wrapped = OfficialOAuthCallbackSession.TryCreate(
            "https://chatgpt.com/codex/desktop-auth?authorize_url=" + Uri.EscapeDataString(LoginUrl()), default);
        if (wrapped == null) throw new InvalidOperationException("Wrapped authorization URL rejected.");
        foreach (var invalid in new[]
        {
            Callback().Replace("fixture-state", "old-state"), Callback().Replace(":1455", ":1456"),
            Callback().Replace("localhost", "example.com"), Callback().Replace("localhost", "localhost.example.com"),
            Callback().Replace("http:", "https:"), Callback().Replace("/auth/callback", "/success"),
            Callback() + "&state=fixture-state", Callback() + "&code=duplicate", Callback() + "#fragment",
            Callback().Replace("localhost", "name@localhost"), Callback().Replace("code=fixture%2Bcode", "code="),
            Callback() + "&error=access_denied", "fixture-code", LoginUrl()
        })
        {
            try { session.ValidateCallback(invalid); }
            catch (InvalidOperationException) { continue; }
            throw new InvalidOperationException("Invalid callback was accepted.");
        }
        if (OfficialOAuthCallbackSession.TryCreate(LoginUrl().Replace("localhost", "example.com"), default) != null ||
            OfficialOAuthCallbackSession.TryCreate("https://auth.openai.com/oauth/authorize", default) != null)
            throw new InvalidOperationException("Unbound manual callback must stay unavailable.");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            foreach (var step in new[] { "callback", "success" })
            {
                using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
                using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(timeout.Token);
                if (request == null || (step == "callback" &&
                    (!request.StartsWith("GET /auth/callback?code=fixture%2Bcode&state=fixture-state ") || request.Contains("scope"))) ||
                    (step == "success" && !request.StartsWith("GET /success?fixture=yes ")))
                    throw new InvalidOperationException("Unexpected callback relay request.");
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
                var response = step == "callback"
                    ? $"HTTP/1.1 302 Found\r\nLocation: http://localhost:{port}/success?fixture=yes\r\n"
                    : "HTTP/1.1 200 OK\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response + "Content-Length: 0\r\nConnection: close\r\n\r\n"), timeout.Token);
            }
        }, timeout.Token);
        using var networkSession = OfficialOAuthCallbackSession.TryCreate(LoginUrl(port), timeout.Token)!;
        await networkSession.SubmitAsync(Callback(port));
        await server;
        await MustRejectAsync(() => networkSession.SubmitAsync(Callback(port)));
        networkSession.Dispose();
        await MustRejectAsync(() => networkSession.SubmitAsync(Callback(port)));

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new CallbackHandler(async token =>
        {
            entered.SetResult();
            await gate.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.Found)
            { Headers = { Location = new Uri("https://example.invalid/must-not-follow") } };
        });
        using var concurrent = OfficialOAuthCallbackSession.TryCreate(LoginUrl(), default, handler)!;
        var first = concurrent.SubmitAsync(Callback());
        await entered.Task;
        await MustRejectAsync(() => concurrent.SubmitAsync(Callback()));
        gate.SetResult();
        await first;
        if (handler.Calls != 1) throw new InvalidOperationException("External redirect or duplicate was sent.");

        using var canceled = new CancellationTokenSource();
        using var cancelSession = OfficialOAuthCallbackSession.TryCreate(LoginUrl(), canceled.Token,
            new CallbackHandler(async token => { await Task.Delay(Timeout.Infinite, token); return new(HttpStatusCode.OK); }))!;
        var pending = cancelSession.SubmitAsync(Callback());
        canceled.Cancel();
        await MustRejectAsync(() => pending);
        await MustRejectAsync(() => cancelSession.SubmitAsync(Callback()));
        Console.WriteLine("OAuth callback: binding, malformed links, loopback exchange, local success, replay, concurrency and cancellation passed.");
    }

    private static async Task MustRejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidOperationException ex)
        {
            if (ex.Message.Contains("fixture-state") || ex.Message.Contains("fixture+code"))
                throw new InvalidOperationException("Callback secret leaked into error.");
            return;
        }
        throw new InvalidOperationException("Inactive or duplicate callback was accepted.");
    }

    private sealed class CallbackHandler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return send(cancellationToken);
        }
    }
}
