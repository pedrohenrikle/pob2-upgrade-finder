using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public partial class MarketStatsService
{
    private readonly AppConfigService _config;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<MarketStatEntry>? _memCache;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false, PropertyNameCaseInsensitive = true };

    private static readonly HashSet<string> AllowedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "pseudo", "explicit", "implicit", "enchant"
    };

    private static readonly List<StatPresetOption> Presets =
    [
        new() { Label = "+1 Projéteis", Id = "explicit.stat_1202301673", Text = "# to Level of all Projectile Skills", DefaultMin = 1, DefaultTarget = "Weapons,Amulet" },
        new() { Label = "+1 Ataque", Id = "explicit.stat_3035140377", Text = "# to Level of all Attack Skills", DefaultMin = 1, DefaultTarget = "Weapons,Amulet" },
        new() { Label = "+1 Raio", Id = "explicit.stat_1147690586", Text = "# to Level of all Lightning Skills", DefaultMin = 1, DefaultTarget = "ALL" },
        new() { Label = "+1 Magias", Id = "explicit.stat_124131830", Text = "# to Level of all Spell Skills", DefaultMin = 1, DefaultTarget = "Amulet" },
        new() { Label = "+1 Minions", Id = "explicit.stat_2162097452", Text = "# to Level of all Minion Skills", DefaultMin = 1, DefaultTarget = "Helmet,Amulet" },
        new() { Label = "+Spirit", Id = "explicit.stat_3981240776", Text = "# to Spirit", DefaultMin = 30, DefaultTarget = "Body Armour,Amulet" },
        new() { Label = "+Vel. Movimento", Id = "pseudo.pseudo_increased_movement_speed", Text = "#% increased Movement Speed", DefaultMin = 20, DefaultTarget = "Boots" },
        new() { Label = "+Vel. Ataque", Id = "explicit.stat_681332047", Text = "#% increased Attack Speed", DefaultMin = 7, DefaultTarget = "Weapons,Gloves" },
        new() { Label = "+Dano Ele (Ataques)", Id = "explicit.stat_387439868", Text = "#% increased Elemental Damage with Attacks", DefaultMin = 25, DefaultTarget = "Weapons,Amulet,Ring" },
        new() { Label = "+Dano de Magia", Id = "explicit.stat_2974417149", Text = "#% increased Spell Damage", DefaultMin = 30, DefaultTarget = "Weapons" },
        new() { Label = "+Vel. Conjuração", Id = "explicit.stat_2891184298", Text = "#% increased Cast Speed", DefaultMin = 10, DefaultTarget = "Weapons,Amulet,Ring" },
        new() { Label = "+Raridade", Id = "explicit.stat_3917489142", Text = "#% increased Rarity of Items found", DefaultMin = 15, DefaultTarget = "ALL" }
    ];

    [GeneratedRegex(@"\[""id""\]\s*=\s*""([^""]+)""\s*,\s*\[""text""\]\s*=\s*""([^""]+)""\s*,\s*\[""type""\]\s*=\s*""([^""]+)""", RegexOptions.Singleline)]
    private static partial Regex LuaStatEntryRegex();

    public MarketStatsService(AppConfigService config, IHttpClientFactory httpFactory)
    {
        _config = config;
        _http = httpFactory.CreateClient("PoE");
    }

    public List<StatPresetOption> GetPresets() => Presets;

    public async Task<List<MarketStatEntry>> SearchStatsAsync(string? query, CancellationToken ct)
    {
        var all = await LoadCatalogAsync(ct);
        var q = (query ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(q))
            return all.Where(s => s.Type is "pseudo" or "explicit").Take(25).ToList();

        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return all
            .Select(s =>
            {
                var lower = s.Text.ToLowerInvariant();
                if (!tokens.All(t => lower.Contains(t))) return (Entry: s, Score: -1);
                var score = 0;
                if (lower.StartsWith(q)) score += 30;
                if (lower.Contains(q)) score += 20;
                if (s.Type == "explicit") score += 15;
                else if (s.Type == "pseudo") score += 12;
                else if (s.Type == "implicit") score += 5;
                score -= Math.Min(lower.Length / 4, 15);
                return (Entry: s, Score: score);
            })
            .Where(x => x.Score >= 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.Text.Length)
            .Take(25)
            .Select(x => x.Entry)
            .ToList();
    }

    private async Task<List<MarketStatEntry>> LoadCatalogAsync(CancellationToken ct)
    {
        if (_memCache is { Count: > 0 }) return _memCache;
        await _gate.WaitAsync(ct);
        try
        {
            if (_memCache is { Count: > 0 }) return _memCache;

            var cachePath = Path.Combine(_config.CacheDir, "trade_stats.json");
            if (File.Exists(cachePath) && (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(cachePath)).TotalHours < 24)
            {
                var cached = JsonSerializer.Deserialize<List<MarketStatEntry>>(await File.ReadAllTextAsync(cachePath, ct), JsonOpts);
                if (cached is { Count: > 0 }) { _memCache = cached; return cached; }
            }

            var list = new List<MarketStatEntry>();
            try
            {
                var json = await _http.GetStringAsync("https://www.pathofexile.com/api/trade2/data/stats", ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("result", out var groups) && groups.ValueKind == JsonValueKind.Array)
                {
                    foreach (var g in groups.EnumerateArray())
                    {
                        var catId = g.TryGetProperty("id", out var cid) ? cid.GetString() ?? "" : "";
                        if (!AllowedCategories.Contains(catId)) continue;
                        if (!g.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) continue;

                        foreach (var e in entries.EnumerateArray())
                        {
                            var id = e.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                            var text = e.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(text)) continue;
                            list.Add(new MarketStatEntry { Id = id, Text = text, Type = catId });
                        }
                    }
                }
            }
            catch
            {
                // Offline fallback: parse installed PoB2 Data/TradeSiteStats.lua
                list = LoadFromPoBLua();
            }

            if (list.Count == 0)
                list = LoadFromPoBLua();

            if (list.Count > 0)
            {
                _memCache = list;
                await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(list, JsonOpts), new UTF8Encoding(false), ct);
            }
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<MarketStatEntry> LoadFromPoBLua()
    {
        var list = new List<MarketStatEntry>();
        var pobDir = _config.Config.PoBInstallDir;
        if (string.IsNullOrWhiteSpace(pobDir)) return list;
        var luaPath = Path.Combine(pobDir, "Data", "TradeSiteStats.lua");
        if (!File.Exists(luaPath)) return list;

        var content = File.ReadAllText(luaPath);
        foreach (Match m in LuaStatEntryRegex().Matches(content))
        {
            var type = m.Groups[3].Value;
            if (!AllowedCategories.Contains(type)) continue;
            list.Add(new MarketStatEntry { Id = m.Groups[1].Value, Text = m.Groups[2].Value, Type = type });
        }
        return list;
    }
}
