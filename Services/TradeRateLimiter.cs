using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public class TradeRateLimiter
{
    private const double BufferSeconds = 2.0;
    private const double MaxInlineWaitSeconds = 25.0;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateLock = new();
    private readonly string _stateFilePath;

    private DateTimeOffset _nextSearchAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextFetchAt = DateTimeOffset.MinValue;
    private DateTimeOffset _penaltyUntil = DateTimeOffset.MinValue;
    private string _lastSummary = "Pronto";
    private Dictionary<string, List<RuleWindow>> _buckets = CreateDefaultBuckets();

    public TradeRateLimiter(AppConfigService config)
        : this(Path.Combine(config.DataDir, "rate_limit_state.json"))
    {
    }

    public TradeRateLimiter(string stateFilePath)
    {
        _stateFilePath = stateFilePath;
        LoadState();
    }

    public RateLimitStatus GetStatus()
    {
        var now = DateTimeOffset.UtcNow;
        int wait;
        bool isSoft;
        int used5m = 0, safeCap5m = 0, hardCap5m = 0;
        string summary;

        lock (_stateLock)
        {
            PruneAll(now);
            var hardWait = Math.Max(0, (int)Math.Ceiling((_penaltyUntil - now).TotalSeconds));
            var (softWait, softRule) = GetMaxRuleWait("search", now);

            var rule5m = GetSearch5mRule();
            if (rule5m != null)
            {
                used5m = rule5m.Timestamps.Count;
                hardCap5m = rule5m.MaxHits;
                safeCap5m = ComputeSafeCap(rule5m.MaxHits);
            }

            wait = Math.Max(hardWait, softWait);
            isSoft = hardWait == 0 && softWait > 0;

            if (hardWait > 0)
            {
                summary = $"Cooldown da API (HTTP 429): {hardWait}s";
            }
            else if (isSoft && softRule != null)
            {
                summary = $"Proteção anti-ban: {softRule.Timestamps.Count}/{softRule.MaxHits} em {softRule.PeriodSeconds}s (aguarde {softWait}s)";
            }
            else if (hardCap5m > 0)
            {
                summary = $"{used5m}/{safeCap5m} buscas (5m) · limite GGG {hardCap5m}";
            }
            else
            {
                summary = _lastSummary;
            }
        }

        return new RateLimitStatus
        {
            IsRateLimited = wait > 0,
            IsSoftLimited = isSoft,
            WaitSeconds = wait,
            SearchUsed5m = used5m,
            SearchSafeCap5m = safeCap5m,
            SearchHardCap5m = hardCap5m,
            Summary = summary
        };
    }

    public async Task WaitTurnAsync(string bucket, CancellationToken ct)
    {
        var normBucket = NormalizeBucket(bucket);
        await _gate.WaitAsync(ct);
        try
        {
            while (true)
            {
                TimeSpan? delay = null;
                lock (_stateLock)
                {
                    var now = DateTimeOffset.UtcNow;
                    PruneAll(now);

                    if (_penaltyUntil > now)
                    {
                        var hardRem = _penaltyUntil - now;
                        if (hardRem.TotalSeconds > MaxInlineWaitSeconds)
                            throw new InvalidOperationException(
                                $"API do Trade em cooldown (HTTP 429) por mais {(int)Math.Ceiling(hardRem.TotalSeconds)}s. Use o cache ou aguarde.");
                        delay = hardRem;
                    }

                    var (softSec, softRule) = GetMaxRuleWait(normBucket, now);
                    var rules = GetBucketRules(normBucket);
                    if (softSec > 0 && softRule != null)
                    {
                        if (softSec > MaxInlineWaitSeconds)
                            throw new InvalidOperationException(
                                $"Proteção anti-ban ativa ({softRule.Timestamps.Count}/{softRule.MaxHits} em {softRule.PeriodSeconds}s — reservando margem pro navegador). Aguarde {softSec}s ou use \"Recalcular no cache\".");

                        var softTarget = GetRuleWaitUntil(softRule);
                        var softDelay = softTarget - now;
                        if (delay == null || softDelay > delay.Value)
                            delay = softDelay;
                    }

                    var baseNext = normBucket == "search" ? _nextSearchAt : _nextFetchAt;
                    if (baseNext > now)
                    {
                        var spacingDelay = baseNext - now;
                        if (delay == null || spacingDelay > delay.Value)
                            delay = spacingDelay;
                    }

                    if (delay == null || delay.Value <= TimeSpan.Zero)
                    {
                        // Reserve this turn inside all sliding windows of the bucket
                        foreach (var r in rules)
                        {
                            r.Timestamps.Add(now);
                        }

                        var spacing = ComputeSpacing(normBucket, rules);
                        var next = now.Add(spacing);
                        if (normBucket == "search")
                        {
                            if (next > _nextSearchAt) _nextSearchAt = next;
                        }
                        else
                        {
                            if (next > _nextFetchAt) _nextFetchAt = next;
                        }

                        SaveStateLocked();
                        return;
                    }
                }

                await Task.Delay(delay.Value, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void UpdateFromHeaders(string bucket, HttpResponseHeaders headers, int statusCode)
    {
        UpdateFromHeaderLookup(bucket, name => headers.TryGetValues(name, out var vals) ? vals : null, statusCode);
    }

    public void UpdateFromHeaders(string bucket, IDictionary<string, string> headers, int statusCode)
    {
        UpdateFromHeaderLookup(bucket, name =>
        {
            if (headers.TryGetValue(name, out var v)) return [v];
            foreach (var kv in headers)
            {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                    return [kv.Value];
            }
            return null;
        }, statusCode);
    }

    private void UpdateFromHeaderLookup(string bucket, Func<string, IEnumerable<string>?> lookup, int statusCode)
    {
        var normBucket = NormalizeBucket(bucket);
        var now = DateTimeOffset.UtcNow;

        lock (_stateLock)
        {
            PruneAll(now);

            var sawActivePenalty = false;
            if (statusCode == 429)
            {
                sawActivePenalty = true;
                var seconds = 60;
                var raVals = lookup("Retry-After");
                if (raVals != null && int.TryParse(raVals.FirstOrDefault(), out var ra))
                {
                    seconds = Math.Max(ra, 1);
                }

                var penaltyEnd = now.AddSeconds(seconds + BufferSeconds);
                if (penaltyEnd > _penaltyUntil) _penaltyUntil = penaltyEnd;
                _lastSummary = $"HTTP 429 — Retry-After {seconds}s";
            }

            var ruleGroups = new List<string>();
            var ruleVals = lookup("X-Rate-Limit-Rules");
            if (ruleVals != null)
            {
                var raw = string.Join(",", ruleVals);
                foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!ruleGroups.Contains(part, StringComparer.OrdinalIgnoreCase))
                        ruleGroups.Add(part);
                }
            }
            if (ruleGroups.Count == 0)
                ruleGroups.Add("Ip");

            var bucketRules = GetBucketRules(normBucket);
            var parsedAnyState = false;
            var summaryParts = new List<string>();

            foreach (var group in ruleGroups)
            {
                var capHeader = $"X-Rate-Limit-{group}";
                var stateHeader = $"X-Rate-Limit-{group}-State";

                var caps = new Dictionary<int, (int MaxHits, int Penalty)>();
                var capVals = lookup(capHeader);
                if (capVals != null)
                {
                    var rawCap = string.Join(",", capVals);
                    foreach (var part in rawCap.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var seg = part.Split(':');
                        if (seg.Length == 3 &&
                            int.TryParse(seg[0], out var maxHits) &&
                            int.TryParse(seg[1], out var period) &&
                            int.TryParse(seg[2], out var penalty) &&
                            maxHits > 0 && period > 0)
                        {
                            caps[period] = (maxHits, Math.Max(0, penalty));
                        }
                    }
                }

                var stateVals = lookup(stateHeader);
                if (stateVals != null)
                {
                    var rawState = string.Join(",", stateVals);
                    summaryParts.Add($"{group}:{rawState}");

                    foreach (var part in rawState.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var seg = part.Split(':');
                        if (seg.Length != 3 ||
                            !int.TryParse(seg[0], out var serverHits) ||
                            !int.TryParse(seg[1], out var period) ||
                            !int.TryParse(seg[2], out var activePenalty) ||
                            period <= 0)
                        {
                            continue;
                        }

                        parsedAnyState = true;

                        if (activePenalty > 0)
                        {
                            sawActivePenalty = true;
                            var penaltyEnd = now.AddSeconds(activePenalty + BufferSeconds);
                            if (penaltyEnd > _penaltyUntil) _penaltyUntil = penaltyEnd;
                        }

                        var existing = bucketRules.FirstOrDefault(r =>
                            string.Equals(r.RuleGroup, group, StringComparison.OrdinalIgnoreCase) &&
                            r.PeriodSeconds == period);

                        if (existing == null)
                        {
                            var (maxHits, penalty) = caps.TryGetValue(period, out var c)
                                ? c
                                : (Math.Max(serverHits + 1, 1), Math.Max(activePenalty, 60));

                            existing = new RuleWindow
                            {
                                RuleGroup = group,
                                MaxHits = maxHits,
                                PeriodSeconds = period,
                                PenaltySeconds = penalty,
                                Timestamps = []
                            };
                            bucketRules.Add(existing);
                        }
                        else if (caps.TryGetValue(period, out var c))
                        {
                            existing.MaxHits = c.MaxHits;
                            existing.PenaltySeconds = c.Penalty;
                        }

                        PruneRule(existing, now);
                        ReconcileTimestamps(existing, Math.Max(0, serverHits), now);
                    }
                }
                else
                {
                    // Even without state header, update caps for known periods
                    foreach (var (period, c) in caps)
                    {
                        var existing = bucketRules.FirstOrDefault(r =>
                            string.Equals(r.RuleGroup, group, StringComparison.OrdinalIgnoreCase) &&
                            r.PeriodSeconds == period);
                        if (existing != null)
                        {
                            existing.MaxHits = c.MaxHits;
                            existing.PenaltySeconds = c.Penalty;
                        }
                    }
                }
            }

            if (statusCode >= 200 && statusCode < 300 && !sawActivePenalty)
                _penaltyUntil = DateTimeOffset.MinValue;

            if (statusCode != 429 && parsedAnyState)
                _lastSummary = $"OK ({string.Join(" | ", summaryParts)})";

            SaveStateLocked();
        }
    }

    public static int ComputeSafeCap(int maxHits)
    {
        if (maxHits <= 10) return Math.Max(1, maxHits - 2);
        if (maxHits <= 20) return Math.Max(1, maxHits - 3);
        if (maxHits <= 100) return Math.Max(1, maxHits - 10);
        return Math.Max(1, maxHits - Math.Max(15, maxHits / 10));
    }

    private static string NormalizeBucket(string bucket) =>
        string.Equals(bucket, "search", StringComparison.OrdinalIgnoreCase) ? "search" : "fetch";

    private List<RuleWindow> GetBucketRules(string normBucket)
    {
        if (!_buckets.TryGetValue(normBucket, out var list))
        {
            list = [];
            _buckets[normBucket] = list;
        }
        return list;
    }

    private RuleWindow? GetSearch5mRule()
    {
        var rules = GetBucketRules("search");
        return rules.FirstOrDefault(r => r.PeriodSeconds == 300 && string.Equals(r.RuleGroup, "Account", StringComparison.OrdinalIgnoreCase))
            ?? rules.FirstOrDefault(r => r.PeriodSeconds == 300 && string.Equals(r.RuleGroup, "Ip", StringComparison.OrdinalIgnoreCase))
            ?? rules.Where(r => r.PeriodSeconds == 300).OrderByDescending(r => r.MaxHits).FirstOrDefault();
    }

    private static TimeSpan ComputeSpacing(string normBucket, List<RuleWindow> rules)
    {
        if (normBucket != "search")
            return TimeSpan.FromMilliseconds(1200);

        // Ramp spacing smoothly when long windows (>= 3m) are >= 70% of safe cap
        foreach (var r in rules)
        {
            if (r.PeriodSeconds >= 180)
            {
                var safeCap = ComputeSafeCap(r.MaxHits);
                if (safeCap > 0 && r.Timestamps.Count >= safeCap * 0.7)
                    return TimeSpan.FromMilliseconds(4500);
            }
        }
        return TimeSpan.FromMilliseconds(1800);
    }

    private static DateTimeOffset GetRuleWaitUntil(RuleWindow rule)
    {
        var safeCap = ComputeSafeCap(rule.MaxHits);
        if (rule.Timestamps.Count < safeCap)
            return DateTimeOffset.MinValue;

        var idx = rule.Timestamps.Count - safeCap;
        var oldest = rule.Timestamps[idx];
        return oldest.AddSeconds(rule.PeriodSeconds + BufferSeconds);
    }

    private (int WaitSeconds, RuleWindow? Rule) GetMaxRuleWait(string normBucket, DateTimeOffset now)
    {
        var maxWait = 0;
        RuleWindow? blockingRule = null;

        foreach (var rule in GetBucketRules(normBucket))
        {
            var safeCap = ComputeSafeCap(rule.MaxHits);
            if (rule.Timestamps.Count < safeCap) continue;

            var waitUntil = GetRuleWaitUntil(rule);
            var secs = (int)Math.Ceiling((waitUntil - now).TotalSeconds);
            if (secs > maxWait)
            {
                maxWait = secs;
                blockingRule = rule;
            }
        }

        return (maxWait, blockingRule);
    }

    private void PruneAll(DateTimeOffset now)
    {
        foreach (var rules in _buckets.Values)
        {
            foreach (var r in rules)
                PruneRule(r, now);
        }
    }

    private static void PruneRule(RuleWindow rule, DateTimeOffset now)
    {
        if (rule.Timestamps.Count == 0) return;
        var cutoff = now.AddSeconds(-(rule.PeriodSeconds + BufferSeconds));
        rule.Timestamps.RemoveAll(t => t <= cutoff);
    }

    private static void ReconcileTimestamps(RuleWindow rule, int serverHits, DateTimeOffset now)
    {
        if (serverHits > rule.Timestamps.Count)
        {
            var missing = serverHits - rule.Timestamps.Count;
            for (var i = 0; i < missing; i++)
                rule.Timestamps.Add(now);
        }
        else if (serverHits < rule.Timestamps.Count)
        {
            var excess = rule.Timestamps.Count - serverHits;
            rule.Timestamps.RemoveRange(0, excess);
        }
    }

    private static Dictionary<string, List<RuleWindow>> CreateDefaultBuckets() =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["search"] =
            [
                new RuleWindow { RuleGroup = "Ip", MaxHits = 8, PeriodSeconds = 10, PenaltySeconds = 60 },
                new RuleWindow { RuleGroup = "Ip", MaxHits = 15, PeriodSeconds = 60, PenaltySeconds = 120 },
                new RuleWindow { RuleGroup = "Ip", MaxHits = 60, PeriodSeconds = 300, PenaltySeconds = 1800 },
                new RuleWindow { RuleGroup = "Ip", MaxHits = 600, PeriodSeconds = 21600, PenaltySeconds = 3600 }
            ],
            ["fetch"] =
            [
                new RuleWindow { RuleGroup = "Ip", MaxHits = 12, PeriodSeconds = 4, PenaltySeconds = 10 },
                new RuleWindow { RuleGroup = "Ip", MaxHits = 16, PeriodSeconds = 12, PenaltySeconds = 30 }
            ]
        };

    private void LoadState()
    {
        if (string.IsNullOrWhiteSpace(_stateFilePath) || !File.Exists(_stateFilePath))
            return;

        try
        {
            var json = File.ReadAllText(_stateFilePath, Encoding.UTF8);
            var state = JsonSerializer.Deserialize<PersistedRateLimitState>(json, JsonOpts);
            if (state == null) return;

            var now = DateTimeOffset.UtcNow;
            lock (_stateLock)
            {
                _penaltyUntil = state.PenaltyUntil;
                _nextSearchAt = state.NextSearchAt;
                _nextFetchAt = state.NextFetchAt;
                if (!string.IsNullOrWhiteSpace(state.LastSummary))
                    _lastSummary = state.LastSummary;

                if (state.Buckets is { Count: > 0 })
                {
                    foreach (var (bName, loadedRules) in state.Buckets)
                    {
                        if (loadedRules == null) continue;
                        var targetList = GetBucketRules(NormalizeBucket(bName));
                        foreach (var lr in loadedRules)
                        {
                            if (lr == null || lr.PeriodSeconds <= 0 || lr.MaxHits <= 0) continue;
                            var existing = targetList.FirstOrDefault(r =>
                                string.Equals(r.RuleGroup, lr.RuleGroup, StringComparison.OrdinalIgnoreCase) &&
                                r.PeriodSeconds == lr.PeriodSeconds);
                            var sortedTs = (lr.Timestamps ?? []).OrderBy(t => t).ToList();
                            if (existing == null)
                            {
                                existing = new RuleWindow
                                {
                                    RuleGroup = string.IsNullOrWhiteSpace(lr.RuleGroup) ? "Ip" : lr.RuleGroup,
                                    MaxHits = lr.MaxHits,
                                    PeriodSeconds = lr.PeriodSeconds,
                                    PenaltySeconds = Math.Max(0, lr.PenaltySeconds),
                                    Timestamps = sortedTs
                                };
                                targetList.Add(existing);
                            }
                            else
                            {
                                existing.MaxHits = lr.MaxHits;
                                existing.PenaltySeconds = Math.Max(0, lr.PenaltySeconds);
                                existing.Timestamps = sortedTs;
                            }
                            PruneRule(existing, now);
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable or corrupted state file; keep defaults.
        }
    }

    private void SaveStateLocked()
    {
        if (string.IsNullOrWhiteSpace(_stateFilePath)) return;
        try
        {
            var dir = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var state = new PersistedRateLimitState
            {
                PenaltyUntil = _penaltyUntil,
                NextSearchAt = _nextSearchAt,
                NextFetchAt = _nextFetchAt,
                LastSummary = _lastSummary,
                Buckets = _buckets
            };

            var tmp = _stateFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOpts), new UTF8Encoding(false));
            File.Move(tmp, _stateFilePath, overwrite: true);
        }
        catch
        {
            // Best-effort persistence.
        }
    }

    private sealed class RuleWindow
    {
        public string RuleGroup { get; set; } = "Ip";
        public int MaxHits { get; set; }
        public int PeriodSeconds { get; set; }
        public int PenaltySeconds { get; set; }
        public List<DateTimeOffset> Timestamps { get; set; } = [];
    }

    private sealed class PersistedRateLimitState
    {
        public DateTimeOffset PenaltyUntil { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset NextSearchAt { get; set; } = DateTimeOffset.MinValue;
        public DateTimeOffset NextFetchAt { get; set; } = DateTimeOffset.MinValue;
        public string LastSummary { get; set; } = "Pronto";
        public Dictionary<string, List<RuleWindow>> Buckets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
