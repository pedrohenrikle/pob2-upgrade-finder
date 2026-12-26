using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public partial class CraftingMarketService
{
    private readonly AppConfigService _config;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false, PropertyNameCaseInsensitive = true };

    private static readonly Dictionary<string, double> DefaultCurrencyPricesEx = new(StringComparer.OrdinalIgnoreCase)
    {
        ["artificers"] = 1.0,
        ["whetstone"] = 1.5,
        ["scrap"] = 2.0,
        ["etcher"] = 1.5,
        ["bauble"] = 2.0,
        ["vaal"] = 6.0
    };

    private static readonly (string Key, string NinjaId, string NinjaName)[] CurrencyMap =
    [
        ("artificers", "artificers", "Artificer's Orb"),
        ("whetstone", "whetstone", "Blacksmith's Whetstone"),
        ("scrap", "scrap", "Armourer's Scrap"),
        ("etcher", "etcher", "Arcanist's Etcher"),
        ("bauble", "bauble", "Glassblower's Bauble"),
        ("vaal", "vaal", "Vaal Orb")
    ];

    private static readonly Dictionary<string, string> FallbackMetaToKey = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Metadata/Items/Currency/CurrencyAddEquipmentSocket"] = "artificers",
        ["Metadata/Items/Currency/CurrencyWeaponQuality"] = "whetstone",
        ["Metadata/Items/Currency/CurrencyArmourQuality"] = "scrap",
        ["Metadata/Items/Currency/CurrencyMagicQuality"] = "etcher",
        ["Metadata/Items/Currency/CurrencyFlaskQuality"] = "bauble",
        ["Metadata/Items/Currency/CurrencyCorrupt"] = "vaal"
    };

    [GeneratedRegex(@"^\t\[""([^""]+)""\]\s*=\s*\{", RegexOptions.Multiline)]
    private static partial Regex ModRuneKeyRegex();

    public CraftingMarketService(AppConfigService config, IHttpClientFactory httpFactory)
    {
        _config = config;
        _http = httpFactory.CreateClient("PoE");
    }

    public async Task<CraftingMarketResponse> GetCraftingMarketAsync(string league, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var safeLeague = Regex.Replace(league ?? "default", @"[^a-zA-Z0-9_-]", "_").ToLowerInvariant();
            var cachePath = Path.Combine(_config.CacheDir, $"crafting_{safeLeague}.json");
            if (File.Exists(cachePath) && (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(cachePath)).TotalMinutes < 60)
            {
                var cached = JsonSerializer.Deserialize<CraftingMarketResponse>(await File.ReadAllTextAsync(cachePath, ct), JsonOpts);
                if (cached != null && cached.CurrencyPricesEx.Count > 0)
                    return cached;
            }

            var currencyPrices = new Dictionary<string, double>(DefaultCurrencyPricesEx, StringComparer.OrdinalIgnoreCase);
            var augments = new List<AugmentMarketPrice>();
            var live = false;

            var leagueEnc = Uri.EscapeDataString(string.IsNullOrWhiteSpace(league) ? "Conquerors of Wraeclast" : league.Trim());
            var validRuneNames = LoadPoBRuneNames();

            try
            {
                var ninjaCur = await FetchNinjaOverviewAsync(leagueEnc, "Currency", ct);
                if (ninjaCur.HasValue)
                {
                    var (exPerPrimary, itemsById, lines) = ninjaCur.Value;
                    if (exPerPrimary > 0)
                    {
                        var matchedAny = false;
                        foreach (var line in lines)
                        {
                            if (!itemsById.TryGetValue(line.Id, out var meta)) continue;
                            foreach (var (key, ninjaId, ninjaName) in CurrencyMap)
                            {
                                if (string.Equals(line.Id, ninjaId, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(meta.Name, ninjaName, StringComparison.OrdinalIgnoreCase))
                                {
                                    var exPrice = line.PrimaryValue * exPerPrimary;
                                    if (exPrice > 0)
                                    {
                                        currencyPrices[key] = Math.Round(exPrice, 4);
                                        matchedAny = true;
                                    }
                                }
                            }
                        }
                        if (matchedAny) live = true;
                    }
                }
            }
            catch
            {
                // Fallback handled below via official GGG currency exchange API.
            }

            if (!live)
            {
                var gggPrices = await FetchFallbackGggCurrencyPricesAsync(league ?? "", ct);
                if (gggPrices.Count > 0)
                {
                    foreach (var (k, v) in gggPrices)
                        currencyPrices[k] = Math.Round(v, 4);
                    live = true;
                }
            }

            var seenAugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ninjaType, isSoulCore) in new[] { ("Runes", false), ("SoulCores", true) })
            {
                try
                {
                    var overview = await FetchNinjaOverviewAsync(leagueEnc, ninjaType, ct);
                    if (!overview.HasValue) continue;
                    var (exPerPrimary, itemsById, lines) = overview.Value;
                    if (exPerPrimary <= 0) continue;

                    foreach (var line in lines)
                    {
                        if (line.PrimaryValue <= 0 || line.VolumePrimaryValue <= 0) continue;
                        if (!itemsById.TryGetValue(line.Id, out var meta) || string.IsNullOrWhiteSpace(meta.Name)) continue;
                        if (validRuneNames.Count > 0 && !validRuneNames.Contains(meta.Name)) continue;
                        if (!seenAugs.Add(meta.Name)) continue;

                        var exPrice = line.PrimaryValue * exPerPrimary;
                        if (exPrice <= 0) continue;

                        augments.Add(new AugmentMarketPrice
                        {
                            Name = meta.Name,
                            PriceEx = Math.Round(exPrice, 4),
                            IsSoulCore = isSoulCore
                        });
                    }
                    if (augments.Count > 0) live = true;
                }
                catch
                {
                    // Keep remaining augments if one endpoint fails.
                }
            }

            augments = augments.OrderBy(a => a.PriceEx).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();

            var result = new CraftingMarketResponse
            {
                League = league ?? "",
                Live = live,
                CurrencyPricesEx = currencyPrices,
                Augments = augments
            };

            if (live || !File.Exists(cachePath))
                await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(result, JsonOpts), new UTF8Encoding(false), ct);

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(double ExPerPrimary, Dictionary<string, NinjaItem> Items, List<NinjaLine> Lines)?> FetchNinjaOverviewAsync(
        string leagueEnc,
        string type,
        CancellationToken ct)
    {
        var url = $"https://poe.ninja/poe2/api/economy/exchange/current/overview?league={leagueEnc}&type={Uri.EscapeDataString(type)}";
        var json = await _http.GetStringAsync(url, ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var exPerPrimary = 0.0;
        if (root.TryGetProperty("core", out var core)
            && core.TryGetProperty("rates", out var rates)
            && rates.TryGetProperty("exalted", out var exEl)
            && exEl.ValueKind == JsonValueKind.Number)
        {
            exPerPrimary = exEl.GetDouble();
        }

        if (exPerPrimary <= 0
            && root.TryGetProperty("core", out var core2)
            && core2.TryGetProperty("primary", out var priEl)
            && string.Equals(priEl.GetString(), "exalted", StringComparison.OrdinalIgnoreCase))
        {
            exPerPrimary = 1.0;
        }

        var items = new Dictionary<string, NinjaItem>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in itemsEl.EnumerateArray())
            {
                var id = it.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var name = it.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                if (!string.IsNullOrEmpty(id))
                    items[id] = new NinjaItem(id, name);
            }
        }

        var lines = new List<NinjaLine>();
        if (root.TryGetProperty("lines", out var linesEl) && linesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var ln in linesEl.EnumerateArray())
            {
                var id = ln.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var pv = ln.TryGetProperty("primaryValue", out var pvEl) && pvEl.ValueKind == JsonValueKind.Number ? pvEl.GetDouble() : 0;
                var vol = ln.TryGetProperty("volumePrimaryValue", out var vEl) && vEl.ValueKind == JsonValueKind.Number ? vEl.GetDouble() : 0;
                if (!string.IsNullOrEmpty(id))
                    lines.Add(new NinjaLine(id, pv, vol));
            }
        }

        return (exPerPrimary, items, lines);
    }

    private async Task<Dictionary<string, double>> FetchFallbackGggCurrencyPricesAsync(string league, CancellationToken ct)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var baseHour = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600;
        const string exMeta = "Metadata/Items/Currency/CurrencyAddModToRare";

        foreach (var offset in new[] { 1L, 2L })
        {
            try
            {
                var hour = (baseHour - offset) * 3600;
                var json = await _http.GetStringAsync($"https://web.poecdn.com/api/currency-exchange/poe2/{hour}", ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("markets", out var markets) || markets.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var m in markets.EnumerateArray())
                {
                    if (!m.TryGetProperty("league", out var lg) || !string.Equals(lg.GetString(), league, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!m.TryGetProperty("volume_traded", out var vt) || !m.TryGetProperty("market_pair", out var mp) || mp.GetArrayLength() != 2)
                        continue;

                    var a = mp[0].GetString() ?? "";
                    var b = mp[1].GetString() ?? "";
                    var va = vt.TryGetProperty(a, out var vaEl) ? vaEl.GetDouble() : 0;
                    var vb = vt.TryGetProperty(b, out var vbEl) ? vbEl.GetDouble() : 0;
                    if (va <= 0 || vb <= 0) continue;

                    if (b == exMeta && FallbackMetaToKey.TryGetValue(a, out var k1))
                        result[k1] = vb / va;
                    else if (a == exMeta && FallbackMetaToKey.TryGetValue(b, out var k2))
                        result[k2] = va / vb;
                }

                if (result.Count > 0)
                    break;
            }
            catch
            {
                // Try earlier hour bucket.
            }
        }

        return result;
    }

    private HashSet<string> LoadPoBRuneNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pobDir = _config.Config.PoBInstallDir;
        if (string.IsNullOrWhiteSpace(pobDir)) return set;
        var path = Path.Combine(pobDir, "Data", "ModRunes.lua");
        if (!File.Exists(path)) return set;

        try
        {
            var text = File.ReadAllText(path);
            foreach (Match m in ModRuneKeyRegex().Matches(text))
                set.Add(m.Groups[1].Value);
        }
        catch
        {
            // Ignore unreadable file; leave set empty to accept all names.
        }
        return set;
    }

    private record NinjaItem(string Id, string Name);
    private record NinjaLine(string Id, double PrimaryValue, double VolumePrimaryValue);
}
