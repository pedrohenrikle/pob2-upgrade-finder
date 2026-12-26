using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public partial class MarketCurrencyService
{
    private readonly AppConfigService _config;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private static readonly string[] PriorityIds =
    [
        "exalted", "chaos", "divine", "regal", "alch", "vaal", "annul",
        "chance", "aug", "transmute", "artificers",
        "greater-exalted-orb", "perfect-exalted-orb",
        "greater-chaos-orb", "perfect-chaos-orb",
        "greater-regal-orb", "perfect-regal-orb"
    ];

    private static readonly Dictionary<string, string> ShortLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        [""] = "ex eq.",
        ["exalted"] = "ex",
        ["chaos"] = "chaos",
        ["divine"] = "div",
        ["regal"] = "regal",
        ["alch"] = "alch",
        ["vaal"] = "vaal",
        ["annul"] = "annul",
        ["chance"] = "chance",
        ["aug"] = "aug",
        ["transmute"] = "transm.",
        ["artificers"] = "artif.",
        ["mirror"] = "mirror",
        ["fracturing-orb"] = "fract.",
        ["hinekoras-lock"] = "lock"
    };

    private static readonly Dictionary<string, double> FallbackRatesInEx = new(StringComparer.OrdinalIgnoreCase)
    {
        ["exalted"] = 1.0,
        ["chaos"] = 4.0,
        ["divine"] = 100.0,
        ["regal"] = 0.25,
        ["alch"] = 0.5,
        ["vaal"] = 0.5,
        ["annul"] = 3.0,
        ["aug"] = 0.05,
        ["transmute"] = 0.03
    };

    [GeneratedRegex(@"\[""([^""]+)""\]\s*=\s*""([^""]+)""")]
    private static partial Regex LuaKvRegex();

    public MarketCurrencyService(AppConfigService config, IHttpClientFactory httpFactory)
    {
        _config = config;
        _http = httpFactory.CreateClient("PoE");
    }

    public async Task<MarketCurrenciesResponse> GetCurrenciesAsync(string league, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var staticList = await LoadStaticCurrenciesAsync(ct);
            var (rates, ratesFromLive) = await LoadRatesInExaltedAsync(league, staticList, ct);

            var options = new List<MarketCurrencyOption>
            {
                new()
                {
                    Id = "",
                    Text = "Exalted Orb Equivalent (qualquer moeda)",
                    ShortLabel = "ex eq.",
                    IsRelative = true,
                    RateInExalted = 1.0
                }
            };

            foreach (var entry in staticList)
            {
                var id = entry.Id;
                var rate = rates.TryGetValue(id, out var r) && r > 0 ? r : (double?)null;
                options.Add(new MarketCurrencyOption
                {
                    Id = id,
                    Text = entry.Text,
                    ShortLabel = ShortLabels.TryGetValue(id, out var sl) ? sl : id,
                    Image = entry.Image,
                    IsRelative = false,
                    RateInExalted = rate
                });
            }

            return new MarketCurrenciesResponse
            {
                League = league,
                RatesLive = ratesFromLive,
                Currencies = options,
                RatesInExalted = rates
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    public static string GetShortLabel(string? currencyId)
    {
        var key = (currencyId ?? "").Trim();
        if (ShortLabels.TryGetValue(key, out var sl)) return sl;
        return string.IsNullOrEmpty(key) ? "ex eq." : key;
    }

    public static double ConvertAmount(double amount, string? fromCurrencyId, string? targetCurrencyId, Dictionary<string, double> ratesInEx)
    {
        if (amount <= 0) return 0;
        var from = (fromCurrencyId ?? "").Trim().ToLowerInvariant();
        var target = (targetCurrencyId ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(target)) target = "exalted";
        if (string.IsNullOrEmpty(from)) from = "exalted";
        if (from == target) return amount;

        if (!ratesInEx.TryGetValue(from, out var fromRate) || fromRate <= 0)
            return -1; // unknown currency rate
        if (!ratesInEx.TryGetValue(target, out var targetRate) || targetRate <= 0)
            return -1;

        var inEx = amount * fromRate;
        return inEx / targetRate;
    }

    private async Task<List<StaticCurrencyEntry>> LoadStaticCurrenciesAsync(CancellationToken ct)
    {
        var cachePath = Path.Combine(_config.CacheDir, "static_currencies.json");
        if (File.Exists(cachePath) && (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(cachePath)).TotalHours < 6)
        {
            var cached = JsonSerializer.Deserialize<List<StaticCurrencyEntry>>(await File.ReadAllTextAsync(cachePath, ct), JsonOpts);
            if (cached is { Count: > 0 }) return cached;
        }

        var list = new List<StaticCurrencyEntry>();
        try
        {
            var resp = await _http.GetStringAsync("https://www.pathofexile.com/api/trade2/data/static", ct);
            using var doc = JsonDocument.Parse(resp);
            var root = doc.RootElement;
            if (root.TryGetProperty("result", out var groups) && groups.ValueKind == JsonValueKind.Array)
            {
                var curGroup = groups.EnumerateArray().FirstOrDefault(g => g.TryGetProperty("id", out var gid) && gid.GetString() == "Currency");
                if (curGroup.ValueKind == JsonValueKind.Object && curGroup.TryGetProperty("entries", out var entries))
                {
                    foreach (var e in entries.EnumerateArray())
                    {
                        var id = e.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                        if (string.IsNullOrEmpty(id) || id == "sep") continue;
                        var text = e.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? id : id;
                        var img = e.TryGetProperty("image", out var iEl) ? iEl.GetString() : null;
                        if (!string.IsNullOrEmpty(img) && img.StartsWith('/'))
                            img = "https://web.poecdn.com" + img;
                        list.Add(new StaticCurrencyEntry(id, text, img));
                    }
                }
            }

            // Order common currencies first while keeping GGG's remaining list intact
            list = list
                .OrderBy(e =>
                {
                    var idx = Array.IndexOf(PriorityIds, e.Id);
                    return idx >= 0 ? idx : 1000;
                })
                .ThenBy(e => e.Text, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (list.Count > 0)
                await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(list, JsonOpts), new UTF8Encoding(false), ct);
        }
        catch
        {
            if (File.Exists(cachePath))
            {
                var stale = JsonSerializer.Deserialize<List<StaticCurrencyEntry>>(await File.ReadAllTextAsync(cachePath, ct), JsonOpts);
                if (stale is { Count: > 0 }) return stale;
            }
            list =
            [
                new("exalted", "Exalted Orb", null),
                new("chaos", "Chaos Orb", null),
                new("divine", "Divine Orb", null),
                new("regal", "Regal Orb", null),
                new("alch", "Orb of Alchemy", null),
                new("vaal", "Vaal Orb", null),
                new("annul", "Orb of Annulment", null),
                new("aug", "Orb of Augmentation", null),
                new("transmute", "Orb of Transmutation", null),
                new("artificers", "Artificer's Orb", null)
            ];
        }

        return list;
    }

    private async Task<(Dictionary<string, double> Rates, bool Live)> LoadRatesInExaltedAsync(
        string league,
        List<StaticCurrencyEntry> staticList,
        CancellationToken ct)
    {
        var safeLeague = Regex.Replace(league ?? "default", @"[^a-zA-Z0-9_-]", "_").ToLowerInvariant();
        var cachePath = Path.Combine(_config.CacheDir, $"rates_{safeLeague}.json");
        if (File.Exists(cachePath) && (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(cachePath)).TotalMinutes < 60)
        {
            var cached = JsonSerializer.Deserialize<CachedRates>(await File.ReadAllTextAsync(cachePath, ct), JsonOpts);
            if (cached?.Rates is { Count: > 0 })
                return (cached.Rates, cached.Live);
        }

        var rates = new Dictionary<string, double>(FallbackRatesInEx, StringComparer.OrdinalIgnoreCase);
        var live = false;

        try
        {
            var metaToShort = BuildMetadataToShortIdMap(staticList);
            var baseHour = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600;

            const string exMeta = "Metadata/Items/Currency/CurrencyAddModToRare";
            const string chaosMeta = "Metadata/Items/Currency/CurrencyRerollRare";
            const string divMeta = "Metadata/Items/Currency/CurrencyModValues";

            foreach (var offset in new[] { 1L, 2L })
            {
                try
                {
                    var hour = (baseHour - offset) * 3600;
                    var url = $"https://web.poecdn.com/api/currency-exchange/poe2/{hour}";
                    var json = await _http.GetStringAsync(url, ct);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    var directEx = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["exalted"] = 1.0 };
                    var directChaos = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["chaos"] = 1.0 };
                    var directDiv = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["divine"] = 1.0 };

                    if (root.TryGetProperty("markets", out var markets) && markets.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in markets.EnumerateArray())
                        {
                            if (!m.TryGetProperty("league", out var lg) || !string.Equals(lg.GetString(), league, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (!m.TryGetProperty("volume_traded", out var vt) || !m.TryGetProperty("market_pair", out var mp) || mp.GetArrayLength() != 2)
                                continue;

                            var a = mp[0].GetString() ?? "";
                            var b = mp[1].GetString() ?? "";
                            var volA = vt.TryGetProperty(a, out var va) ? va.GetDouble() : 0;
                            var volB = vt.TryGetProperty(b, out var vb) ? vb.GetDouble() : 0;
                            if (volA <= 0 || volB <= 0) continue;

                            // Volume-weighted average price: b per 1 a = volB / volA
                            void Record(Dictionary<string, double> dict, string targetMeta, string x, string y, double vx, double vy)
                            {
                                if (y == targetMeta && metaToShort.TryGetValue(x, out var shortId))
                                    dict[shortId] = vy / vx;
                                else if (x == targetMeta && metaToShort.TryGetValue(y, out var shortId2))
                                    dict[shortId2] = vx / vy;
                            }

                            Record(directEx, exMeta, a, b, volA, volB);
                            Record(directChaos, chaosMeta, a, b, volA, volB);
                            Record(directDiv, divMeta, a, b, volA, volB);
                        }
                    }

                    if (directEx.Count > 1)
                    {
                        rates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (k, v) in directEx) rates[k] = v;

                        if (rates.TryGetValue("chaos", out var chaosInEx))
                        {
                            foreach (var (k, v) in directChaos)
                                if (!rates.ContainsKey(k)) rates[k] = v * chaosInEx;
                        }
                        if (rates.TryGetValue("divine", out var divInEx))
                        {
                            foreach (var (k, v) in directDiv)
                                if (!rates.ContainsKey(k)) rates[k] = v * divInEx;
                        }
                        live = true;
                        break;
                    }
                }
                catch
                {
                    // Try previous hour bucket before falling back to static estimates
                }
            }
        }
        catch
        {
            // Keep fallback rates
        }

        rates["exalted"] = 1.0;
        await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(new CachedRates(rates, live), JsonOpts), new UTF8Encoding(false), ct);
        return (rates, live);
    }

    private Dictionary<string, string> BuildMetadataToShortIdMap(List<StaticCurrencyEntry> staticList)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Metadata/Items/Currency/CurrencyAddModToRare"] = "exalted",
            ["Metadata/Items/Currency/CurrencyRerollRare"] = "chaos",
            ["Metadata/Items/Currency/CurrencyModValues"] = "divine",
            ["Metadata/Items/Currency/CurrencyUpgradeMagicToRare"] = "regal",
            ["Metadata/Items/Currency/CurrencyUpgradeToRare"] = "alch",
            ["Metadata/Items/Currency/CurrencyCorrupt"] = "vaal",
            ["Metadata/Items/Currency/CurrencyRemoveMod"] = "annul",
            ["Metadata/Items/Currency/CurrencyAddModToMagic"] = "aug",
            ["Metadata/Items/Currency/CurrencyUpgradeToMagic"] = "transmute",
            ["Metadata/Items/Currency/CurrencyUpgradeRandomly"] = "chance",
            ["Metadata/Items/Currency/CurrencyAddEquipmentSocket"] = "artificers"
        };

        var pobDir = _config.Config.PoBInstallDir;
        if (string.IsNullOrWhiteSpace(pobDir)) return map;
        var luaPath = Path.Combine(pobDir, "Data", "CurrencyNames.lua");
        if (!File.Exists(luaPath)) return map;

        var textToId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in staticList)
            textToId.TryAdd(e.Text, e.Id);

        foreach (Match m in LuaKvRegex().Matches(File.ReadAllText(luaPath)))
        {
            var metaId = m.Groups[1].Value;
            var name = m.Groups[2].Value;
            if (textToId.TryGetValue(name, out var shortId))
                map[metaId] = shortId;
        }
        return map;
    }

    private record StaticCurrencyEntry(string Id, string Text, string? Image);
    private record CachedRates(Dictionary<string, double> Rates, bool Live);
}
