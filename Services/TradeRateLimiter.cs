using System.Net.Http.Headers;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public class TradeRateLimiter
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private DateTimeOffset _nextSearchAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextFetchAt = DateTimeOffset.MinValue;
    private DateTimeOffset _penaltyUntil = DateTimeOffset.MinValue;
    private string _lastSummary = "Pronto";

    public RateLimitStatus GetStatus()
    {
        var now = DateTimeOffset.UtcNow;
        int wait;
        string summary;
        lock (_stateLock)
        {
            wait = Math.Max(0, (int)Math.Ceiling((_penaltyUntil - now).TotalSeconds));
            summary = wait > 0 ? $"Cooldown da API: {wait}s" : _lastSummary;
        }
        return new RateLimitStatus
        {
            IsRateLimited = wait > 0,
            WaitSeconds = wait,
            Summary = summary
        };
    }

    public async Task WaitTurnAsync(string bucket, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            DateTimeOffset target;
            lock (_stateLock)
            {
                target = bucket == "search" ? _nextSearchAt : _nextFetchAt;
                if (_penaltyUntil > target) target = _penaltyUntil;
            }
            if (target > now)
            {
                var delay = target - now;
                if (delay.TotalSeconds > 30)
                    throw new InvalidOperationException($"API do Trade em cooldown (HTTP 429) por mais {(int)Math.Ceiling(delay.TotalSeconds)}s. Use o cache ou aguarde.");
                await Task.Delay(delay, ct);
            }

            // Conservative baseline spacing so we stay comfortably inside GGG IP rules
            var spacing = bucket == "search" ? TimeSpan.FromMilliseconds(2600) : TimeSpan.FromMilliseconds(1800);
            lock (_stateLock)
            {
                var next = DateTimeOffset.UtcNow.Add(spacing);
                if (bucket == "search") { if (next > _nextSearchAt) _nextSearchAt = next; }
                else { if (next > _nextFetchAt) _nextFetchAt = next; }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void UpdateFromHeaders(string bucket, HttpResponseHeaders headers, int statusCode)
    {
        if (statusCode == 429)
        {
            var seconds = 60;
            if (headers.TryGetValues("Retry-After", out var raVals) && int.TryParse(raVals.FirstOrDefault(), out var ra))
                seconds = Math.Max(ra, 1);
            lock (_stateLock)
            {
                _penaltyUntil = DateTimeOffset.UtcNow.AddSeconds(seconds);
                _lastSummary = $"HTTP 429 — Retry-After {seconds}s";
            }
            return;
        }

        if (headers.TryGetValues("X-Rate-Limit-Ip-State", out var stateVals))
        {
            var state = stateVals.FirstOrDefault();
            if (!string.IsNullOrEmpty(state))
            {
                var backoffSeconds = 0;
                if (headers.TryGetValues("X-Rate-Limit-Ip", out var capVals))
                {
                    var sParts = state.Split(',');
                    var cParts = (capVals.FirstOrDefault() ?? "").Split(',');
                    for (var i = 0; i < Math.Min(sParts.Length, cParts.Length); i++)
                    {
                        var sp = sParts[i].Split(':');
                        var cp = cParts[i].Split(':');
                        if (sp.Length == 3 && cp.Length == 3 &&
                            int.TryParse(sp[0], out var hits) &&
                            int.TryParse(cp[0], out var maxHits) &&
                            int.TryParse(cp[1], out var period))
                        {
                            if (hits >= maxHits - 1)
                            {
                                var suggested = Math.Clamp(period / Math.Max(1, maxHits), 3, 12);
                                if (suggested > backoffSeconds) backoffSeconds = suggested;
                            }
                        }
                    }
                }

                lock (_stateLock)
                {
                    _lastSummary = $"OK ({state})";
                    if (backoffSeconds > 0)
                    {
                        var next = DateTimeOffset.UtcNow.AddSeconds(backoffSeconds);
                        if (bucket == "search") { if (next > _nextSearchAt) _nextSearchAt = next; }
                        else { if (next > _nextFetchAt) _nextFetchAt = next; }
                    }
                }
            }
        }
    }
}
