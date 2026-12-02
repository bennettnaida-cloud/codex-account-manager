using System.Collections.Concurrent;
using System.Text.Json;

namespace CodexAccountManager;

internal static partial class CodexNativeFastBridge
{
    // Hold only a new renderer's initial execution while exact response filters
    // are installed. This never uses Page.reload and never pauses an existing
    // renderer. The browser is already bound to the verified official process.
    private sealed class RendererStartupGate : IAsyncDisposable
    {
        internal sealed record PendingTarget(string SessionId, CdpTarget? Target);
        private readonly CdpConnection _browser;
        private readonly int _port;
        private readonly ConcurrentQueue<PendingTarget> _pending = new();
        private readonly ConcurrentDictionary<string, byte> _sessions = new();
        private readonly ConcurrentDictionary<string, byte> _adopted = new();
        private int _disarmed;

        private RendererStartupGate(CdpConnection browser, int port)
        {
            _browser = browser;
            _port = port;
            browser.EventReceived += OnEvent;
        }

        internal static async Task<RendererStartupGate?> TryConnectAsync(
            Uri socket, int port, CancellationToken token)
        {
            RendererStartupGate? gate = null;
            try
            {
                gate = new RendererStartupGate(await CdpConnection.ConnectAsync(socket, token), port);
                await gate._browser.SendAsync("Target.setAutoAttach", new
                {
                    autoAttach = true, waitForDebuggerOnStart = true, flatten = true,
                    filter = new object[] { new { type = "page", exclude = false }, new { exclude = true } }
                }, TimeSpan.FromSeconds(3), token);
                return gate;
            }
            catch (Exception ex)
            {
                if (gate != null) await gate.DisposeAsync();
                Log("renderer_startup_gate_unavailable", $"error_type={ex.GetType().Name}; reload=false");
                return null;
            }
        }

        private void OnEvent(string method, JsonElement parameters)
        {
            if (method != "Target.attachedToTarget" ||
                !parameters.TryGetProperty("sessionId", out var sessionValue) ||
                sessionValue.GetString() is not { Length: > 0 } session) return;
            _sessions.TryAdd(session, 0);
            var waiting = parameters.TryGetProperty("waitingForDebugger", out var value) &&
                          value.ValueKind == JsonValueKind.True;
            CdpTarget? target = null;
            if (waiting && parameters.TryGetProperty("targetInfo", out var info))
            {
                var type = info.TryGetProperty("type", out var t) ? t.GetString() : null;
                var id = info.TryGetProperty("targetId", out var i) ? i.GetString() : null;
                var url = info.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (type == "page" && id != null && BrowserIdentityPattern.IsMatch(id) &&
                    (string.IsNullOrEmpty(url) || url == "about:blank" ||
                     url == "app://-/index.html"))
                    target = new CdpTarget(id, "app://-/index.html",
                        ValidateWebSocketUrl($"ws://127.0.0.1:{_port}/devtools/page/{id}", _port, "page", id));
            }
            var pending = new PendingTarget(session, target);
            if (Volatile.Read(ref _disarmed) != 0)
                _ = ResumeAsync([pending]);
            else
                _pending.Enqueue(pending);
        }

        internal PendingTarget[] TakePending()
        {
            var pending = new List<PendingTarget>();
            while (_pending.TryDequeue(out var target)) pending.Add(target);
            return pending.ToArray();
        }

        internal CdpConnection? CreateConnectionFor(string targetId, IEnumerable<PendingTarget> targets)
        {
            var target = targets.FirstOrDefault(t => t.Target?.Id == targetId);
            if (target == null) return null;
            _adopted.TryAdd(target.SessionId, 0);
            return new CdpConnection(_browser, target.SessionId);
        }

        internal async Task ResumeAsync(IEnumerable<PendingTarget> targets)
        {
            foreach (var target in targets)
            {
                if (!_sessions.TryRemove(target.SessionId, out _)) continue;
                try
                {
                    await _browser.SendAsync("Runtime.runIfWaitingForDebugger", new { },
                        TimeSpan.FromSeconds(2), CancellationToken.None, target.SessionId);
                }
                catch { /* A destroyed target needs no resumption. */ }
                if (_adopted.ContainsKey(target.SessionId)) continue;
                try
                {
                    await _browser.SendAsync("Target.detachFromTarget", new { sessionId = target.SessionId },
                        TimeSpan.FromSeconds(2), CancellationToken.None);
                }
                catch { }
            }
        }

        internal async Task DisarmAsync()
        {
            if (Interlocked.Exchange(ref _disarmed, 1) != 0) return;
            await ResumeAsync(_sessions.Keys.Select(id => new PendingTarget(id, null)));
            try
            {
                await _browser.SendAsync("Target.setAutoAttach", new
                { autoAttach = true, waitForDebuggerOnStart = false, flatten = true,
                    filter = new object[] { new { type = "page", exclude = false }, new { exclude = true } } },
                    TimeSpan.FromSeconds(2), CancellationToken.None);
            }
            catch { }
        }

        public async ValueTask DisposeAsync()
        {
            await DisarmAsync();
            _browser.EventReceived -= OnEvent;
            await _browser.DisposeAsync();
        }
    }
}
