using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

/// <summary>
/// Localhost-only WebSocket bridge to the user's Chrome/Brave/Edge/Firefox Companion Extension.
/// Never reads, receives, or stores cookies or POESESSID — requests execute inside the user's own browser session.
/// </summary>
public sealed class CompanionBridgeService
{
    public sealed record CompanionHttpResponse(int StatusCode, Dictionary<string, string> Headers, string Body);

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CompanionHttpResponse>> _pending = new(StringComparer.Ordinal);
    private readonly object _stateLock = new();

    private WebSocket? _socket;
    private bool _loggedIn;
    private string _browser = "";
    private string _version = "";
    private DateTimeOffset? _connectedAt;
    private int _requestsHandled;

    public bool IsConnected
    {
        get
        {
            lock (_stateLock)
                return _socket is { State: WebSocketState.Open };
        }
    }

    public bool IsAuthenticated
    {
        get
        {
            lock (_stateLock)
                return _socket is { State: WebSocketState.Open } && _loggedIn;
        }
    }

    public CompanionStatus GetStatus(string extensionDir)
    {
        lock (_stateLock)
        {
            var connected = _socket is { State: WebSocketState.Open };
            return new CompanionStatus
            {
                Connected = connected,
                LoggedIn = connected && _loggedIn,
                Browser = connected ? _browser : "",
                Version = connected ? _version : "",
                RequestsHandled = Volatile.Read(ref _requestsHandled),
                ExtensionDir = extensionDir,
                ConnectedAt = connected ? _connectedAt : null
            };
        }
    }

    public static bool IsAllowedHandshake(HttpRequest request)
    {
        var host = request.Host.Host;
        if (!string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (request.Headers.TryGetValue("Origin", out var originVals))
        {
            var origin = originVals.FirstOrDefault() ?? "";
            if (!string.IsNullOrEmpty(origin))
            {
                var ok = origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                    || origin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase)
                    || origin.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase)
                    || origin.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase);
                if (!ok) return false;
            }
        }
        return true;
    }

    public async Task HandleConnectionAsync(WebSocket ws, CancellationToken ct)
    {
        WebSocket? previous;
        lock (_stateLock)
        {
            previous = _socket;
            _socket = ws;
            _loggedIn = false;
            _browser = "";
            _version = "";
            _connectedAt = DateTimeOffset.UtcNow;
        }

        if (previous != null && previous != ws)
        {
            FailAllPending("Extensão reconectada.");
            try
            {
                if (previous.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await previous.CloseAsync(WebSocketCloseStatus.NormalClosure, "Replaced", CancellationToken.None);
            }
            catch { }
            try { previous.Dispose(); } catch { }
        }

        try
        {
            await SendRawAsync(ws, new
            {
                type = "welcome",
                appVersion = AppUpdateService.CurrentVersion
            }, ct);

            var buffer = new byte[16 * 1024];
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    if (result.Count > 0)
                        ms.Write(buffer, 0, result.Count);
                    if (ms.Length > 4 * 1024 * 1024)
                        throw new InvalidOperationException("Mensagem da extensão excedeu o limite de 4 MB.");
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || ms.Length == 0)
                    continue;

                var text = Encoding.UTF8.GetString(ms.ToArray());
                HandleIncomingMessage(text);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch { }
        finally
        {
            var cleared = false;
            lock (_stateLock)
            {
                if (ReferenceEquals(_socket, ws))
                {
                    _socket = null;
                    _loggedIn = false;
                    _browser = "";
                    _version = "";
                    _connectedAt = null;
                    cleared = true;
                }
            }
            if (cleared)
                FailAllPending("Extensão do navegador desconectada.");
            try { ws.Dispose(); } catch { }
        }
    }

    public async Task<CompanionHttpResponse> SendTradeRequestAsync(
        string bucket,
        HttpMethod method,
        string url,
        string? jsonBody,
        CancellationToken ct)
    {
        WebSocket? ws;
        lock (_stateLock)
            ws = _socket;

        if (ws is not { State: WebSocketState.Open })
            throw new InvalidOperationException("Extensão não conectada.");

        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<CompanionHttpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        try
        {
            await SendRawAsync(ws, new
            {
                type = "trade_request",
                id,
                bucket,
                method = method.Method,
                url,
                body = jsonBody
            }, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
            using var reg = timeoutCts.Token.Register(() =>
                tcs.TrySetCanceled(timeoutCts.Token));

            var resp = await tcs.Task;
            Interlocked.Increment(ref _requestsHandled);
            return resp;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public void MarkLoggedOut()
    {
        lock (_stateLock)
            _loggedIn = false;
    }

    private void HandleIncomingMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";

        switch (type)
        {
            case "hello":
                lock (_stateLock)
                {
                    if (root.TryGetProperty("browser", out var bEl)) _browser = (bEl.GetString() ?? "").Trim();
                    if (root.TryGetProperty("version", out var vEl)) _version = (vEl.GetString() ?? "").Trim();
                    if (root.TryGetProperty("loggedIn", out var lEl)) _loggedIn = lEl.ValueKind == JsonValueKind.True;
                }
                break;

            case "auth_status":
            case "pong":
                lock (_stateLock)
                {
                    if (root.TryGetProperty("loggedIn", out var lEl))
                        _loggedIn = lEl.ValueKind == JsonValueKind.True;
                }
                break;

            case "trade_response":
                var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(id) || !_pending.TryRemove(id, out var tcs))
                    break;

                if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
                {
                    var errMsg = errEl.GetString();
                    if (!string.IsNullOrWhiteSpace(errMsg))
                    {
                        tcs.TrySetException(new InvalidOperationException($"Extensão: {errMsg}"));
                        break;
                    }
                }

                var status = root.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.Number
                    ? sEl.GetInt32()
                    : 500;
                var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("headers", out var hEl) && hEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in hEl.EnumerateObject())
                    {
                        var val = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : prop.Value.ToString();
                        headers[prop.Name] = val;
                    }
                }
                tcs.TrySetResult(new CompanionHttpResponse(status, headers, body));
                break;
        }
    }

    private async Task SendRawAsync(WebSocket ws, object payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void FailAllPending(string message)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(new InvalidOperationException(message));
        }
    }
}
