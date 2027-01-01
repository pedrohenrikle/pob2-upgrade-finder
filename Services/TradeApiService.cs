using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public partial class TradeApiService
{
    private readonly AppConfigService _config;
    private readonly TradeRateLimiter _rateLimiter;
    private readonly CompanionBridgeService _companion;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresAt, VerifyListingResponse Resp)> _verifyCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan VerifyCacheTtl = TimeSpan.FromSeconds(90);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions IgnoreNullJsonOpts = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    [GeneratedRegex(@"\[([^\]|]+)\|([^\]]+)\]")]
    private static partial Regex BracketPipeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex BracketSimpleRegex();

    public TradeApiService(AppConfigService config, TradeRateLimiter rateLimiter, CompanionBridgeService companion, IHttpClientFactory httpFactory)
    {
        _config = config;
        _rateLimiter = rateLimiter;
        _companion = companion;
        _http = httpFactory.CreateClient("PoE");
    }

    public record SlotQueryResult(string TradeKey, string Category, string QueryId, int Total, string TradeUrl, bool FromCache, List<TradeCandidate> Items);

    public async Task<SlotQueryResult> SearchSlotAsync(
        string tradeCategory,
        string slotKeyForCustomFilter,
        string archetype,
        string league,
        int maxLevelReq,
        string priceCurrency,
        double maxPrice,
        string status,
        string defenseFocus,
        List<CustomStatFilter>? customStats,
        bool forceRefresh,
        bool onlyCache,
        CancellationToken ct,
        bool allowStaleCache = false)
    {
        var category = string.IsNullOrWhiteSpace(tradeCategory) ? GetCategoryForTradeKey(slotKeyForCustomFilter) : tradeCategory;
        var applicable = FilterCustomStatsForSlot(customStats, slotKeyForCustomFilter);
        var curKey = string.IsNullOrWhiteSpace(priceCurrency) ? "ex_eq" : priceCurrency.Trim().ToLowerInvariant();
        var defKey = NormalizeDefenseFocus(defenseFocus);
        var customKey = applicable.Count == 0
            ? ""
            : "|" + string.Join(",", applicable.Select(s => $"{s.Id}:{s.Min}:{s.Max}"));
        var cacheKey = ComputeCacheKey($"v4|{league}|{category}|{archetype}|{maxLevelReq}|{curKey}|{maxPrice}|{status}|{defKey}{customKey}");
        var cacheFile = Path.Combine(_config.CacheDir, $"{cacheKey}.json");

        if (!forceRefresh && File.Exists(cacheFile))
        {
            var age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(cacheFile);
            if (onlyCache || allowStaleCache || age.TotalMinutes <= _config.Config.CacheMinutes)
            {
                var cached = JsonSerializer.Deserialize<SlotQueryResult>(await File.ReadAllTextAsync(cacheFile, ct), JsonOpts);
                if (cached != null)
                {
                    foreach (var it in cached.Items)
                    {
                        it.DirectTradeUrl = BuildListingDirectUrl(it, league, category, status);
                    }
                    return cached with { FromCache = true };
                }
            }
        }

        if (onlyCache)
            return new SlotQueryResult(category, category, "", 0, "", true, []);

        var leagueEnc = Uri.EscapeDataString(league);
        var searchUrl = $"https://www.pathofexile.com/api/trade2/search/poe2/{leagueEnc}";
        var bodies = BuildQueries(category, archetype, maxLevelReq, priceCurrency, maxPrice, status, defKey, applicable);

        var queryId = "";
        var total = 0;
        var ids = new List<string>();
        var emptyFilterKeys = new HashSet<string>(StringComparer.Ordinal);
        var maxSearchAttempts = _companion.IsAuthenticated ? bodies.Count : Math.Min(2, bodies.Count);
        var searchAttempts = 0;
        string? lastError = null;
        for (var i = 0; i < bodies.Count && searchAttempts < maxSearchAttempts; i++)
        {
            var (body, filterKey) = bodies[i];
            if (emptyFilterKeys.Contains(filterKey))
                continue;

            searchAttempts++;
            try
            {
                var respJson = await SendWithRateLimitAsync("search", HttpMethod.Post, searchUrl, body, ct);
                using var searchDoc = JsonDocument.Parse(respJson);
                var root = searchDoc.RootElement;
                queryId = root.TryGetProperty("id", out var qidEl) ? qidEl.GetString() ?? "" : "";
                total = root.TryGetProperty("total", out var totalEl) ? totalEl.GetInt32() : 0;
                ids.Clear();
                if (root.TryGetProperty("result", out var resEl) && resEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in resEl.EnumerateArray().Take(10))
                    {
                        var id = r.GetString();
                        if (!string.IsNullOrEmpty(id)) ids.Add(id);
                    }
                }
                if (total == 0)
                {
                    emptyFilterKeys.Add(filterKey);
                    if (i < bodies.Count - 1 && searchAttempts < maxSearchAttempts)
                        continue;
                }
                lastError = null;
                break;
            }
            catch (Exception ex) when (ex.Message.Contains("HTTP 400") && i < bodies.Count - 1 && searchAttempts < maxSearchAttempts)
            {
                lastError = ex.Message;
            }
        }
        if (lastError != null) throw new InvalidOperationException(lastError);

        var fallbackTradeUrl = bodies.Count > 0 ? BuildDirectSearchUrl(league, bodies[0].Body) : "";
        var tradeUrl = string.IsNullOrEmpty(queryId) ? fallbackTradeUrl : $"https://www.pathofexile.com/trade2/search/poe2/{leagueEnc}/{queryId}";
        var items = new List<TradeCandidate>();
        if (ids.Count > 0 && !string.IsNullOrEmpty(queryId))
        {
            var fetchUrl = $"https://www.pathofexile.com/api/trade2/fetch/{string.Join(",", ids)}?query={Uri.EscapeDataString(queryId)}";
            var fetchJson = await SendWithRateLimitAsync("fetch", HttpMethod.Get, fetchUrl, null, ct);
            using var fetchDoc = JsonDocument.Parse(fetchJson);
            if (fetchDoc.RootElement.TryGetProperty("result", out var fRes) && fRes.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in fRes.EnumerateArray())
                {
                    if (entry.TryGetProperty("item", out _))
                    {
                        var cand = ConvertTradeEntry(entry, tradeUrl);
                        if (cand != null)
                        {
                            cand.DirectTradeUrl = BuildListingDirectUrl(cand, league, category, status);
                            items.Add(cand);
                        }
                    }
                }
            }
        }

        var result = new SlotQueryResult(category, category, queryId, total, tradeUrl, false, items);
        await File.WriteAllTextAsync(cacheFile, JsonSerializer.Serialize(result, JsonOpts), new UTF8Encoding(false), ct);
        return result;
    }

    public async Task<VerifyListingResponse> VerifyListingAsync(VerifyListingRequest req, CancellationToken ct)
    {
        var leagueEnc = Uri.EscapeDataString(req.League);
        var searchUrl = $"https://www.pathofexile.com/api/trade2/search/poe2/{leagueEnc}";
        var maxPrice = req.MaxPrice > 0 ? req.MaxPrice : 2;
        var cur = (req.PriceCurrency ?? "").Trim();
        var statusOpt = string.IsNullOrWhiteSpace(req.Status) ? "securable" : req.Status;
        var verifyCacheKey = $"{req.League}|{statusOpt}|{req.ListingId}";
        if (_verifyCache.TryGetValue(verifyCacheKey, out var cachedVerify) && cachedVerify.ExpiresAt > DateTimeOffset.UtcNow)
            return cachedVerify.Resp;

        var baseType = !string.IsNullOrWhiteSpace(req.BaseType) ? req.BaseType.Trim() : req.TypeLine.Trim();

        var payloads = new List<(string Body, bool HasAccount)>();

        // 1. Precision exact-item query (WITHOUT account — GGG rejects trade_filters.filters.account for unauthenticated Trade2 searches)
        var rarityLower = (req.Rarity ?? "").Trim().ToLowerInvariant();
        string? rarityFilter = rarityLower is "normal" or "magic" or "rare" or "unique" ? rarityLower : null;
        string? uniqueName = (rarityFilter == "unique" && !string.IsNullOrWhiteSpace(req.ItemName) &&
                              !string.Equals(req.ItemName.Trim(), baseType, StringComparison.OrdinalIgnoreCase))
            ? req.ItemName.Trim()
            : null;

        object exactPriceFilter = req.ExactPrice > 0
            ? (string.IsNullOrEmpty(cur)
                ? new { min = req.ExactPrice, max = req.ExactPrice }
                : new { option = cur, min = req.ExactPrice, max = req.ExactPrice })
            : (string.IsNullOrEmpty(cur)
                ? new { max = maxPrice }
                : new { option = cur, max = maxPrice });

        object fallbackPriceFilter = string.IsNullOrEmpty(cur)
            ? new { max = maxPrice }
            : new { option = cur, max = maxPrice };

        var catLower = (req.Category ?? "").Trim().ToLowerInvariant();
        var supportsQuality = req.Quality > 0 || (!catLower.StartsWith("jewel") && catLower != "flask.charm");
        var supportsSockets = req.Sockets > 0 || catLower.StartsWith("weapon.") || (catLower.StartsWith("armour.") && catLower != "armour.quiver");

        var baseTypeFilters = new Dictionary<string, object>();
        if (rarityFilter != null) baseTypeFilters["rarity"] = new { option = rarityFilter };
        if (req.Ilvl > 0) baseTypeFilters["ilvl"] = new { min = req.Ilvl, max = req.Ilvl };

        var exactTypeFilters = new Dictionary<string, object>(baseTypeFilters);
        if (supportsQuality)
            exactTypeFilters["quality"] = new { min = req.Quality, max = req.Quality };

        var miscFilters = new Dictionary<string, object>
        {
            ["corrupted"] = new { option = req.Corrupted ? "true" : "false" }
        };

        var exactFilters = new Dictionary<string, object>
        {
            ["misc_filters"] = new { filters = miscFilters },
            ["trade_filters"] = new { filters = new { price = exactPriceFilter } }
        };
        if (supportsSockets)
            exactFilters["equipment_filters"] = new { filters = new { rune_sockets = new { min = req.Sockets, max = req.Sockets } } };
        if (exactTypeFilters.Count > 0)
            exactFilters["type_filters"] = new { filters = exactTypeFilters };

        var emptyStats = new object[] { new { type = "and", filters = Array.Empty<object>() } };

        // Medium filters (type + unique name + rarity + ilvl + exact price)
        var mediumFilters = new Dictionary<string, object>
        {
            ["trade_filters"] = new { filters = new { price = exactPriceFilter } }
        };
        if (baseTypeFilters.Count > 0)
            mediumFilters["type_filters"] = new { filters = baseTypeFilters };

        // 0. When authenticated via the browser companion extension, include seller account for exact 1-listing verification
        if (_companion.IsAuthenticated && !string.IsNullOrWhiteSpace(req.Trader))
        {
            var traderInput = req.Trader.Trim();
            var authFilters = new Dictionary<string, object>(exactFilters)
            {
                ["trade_filters"] = new
                {
                    filters = new
                    {
                        account = new { input = traderInput },
                        price = exactPriceFilter
                    }
                }
            };
            payloads.Add((JsonSerializer.Serialize(new
            {
                query = new
                {
                    status = new { option = statusOpt },
                    name = uniqueName,
                    type = string.IsNullOrWhiteSpace(baseType) ? null : baseType,
                    stats = emptyStats,
                    filters = authFilters
                },
                sort = new { price = "asc" }
            }, IgnoreNullJsonOpts), true));

            var authMediumFilters = new Dictionary<string, object>(mediumFilters)
            {
                ["trade_filters"] = new
                {
                    filters = new
                    {
                        account = new { input = traderInput },
                        price = exactPriceFilter
                    }
                }
            };
            payloads.Add((JsonSerializer.Serialize(new
            {
                query = new
                {
                    status = new { option = statusOpt },
                    name = uniqueName,
                    type = string.IsNullOrWhiteSpace(baseType) ? null : baseType,
                    stats = emptyStats,
                    filters = authMediumFilters
                },
                sort = new { price = "asc" }
            }, IgnoreNullJsonOpts), true));
        }

        payloads.Add((JsonSerializer.Serialize(new
        {
            query = new
            {
                status = new { option = statusOpt },
                name = uniqueName,
                type = string.IsNullOrWhiteSpace(baseType) ? null : baseType,
                stats = emptyStats,
                filters = exactFilters
            },
            sort = new { price = "asc" }
        }, IgnoreNullJsonOpts), false));

        // 2. Medium fallback (type + unique name + rarity + ilvl + exact price)
        payloads.Add((JsonSerializer.Serialize(new
        {
            query = new
            {
                status = new { option = statusOpt },
                name = uniqueName,
                type = string.IsNullOrWhiteSpace(baseType) ? null : baseType,
                stats = emptyStats,
                filters = mediumFilters
            },
            sort = new { price = "asc" }
        }, IgnoreNullJsonOpts), false));

        // 3. Broad fallback (type + max price)
        payloads.Add((JsonSerializer.Serialize(new
        {
            query = new
            {
                status = new { option = statusOpt },
                type = string.IsNullOrWhiteSpace(baseType) ? null : baseType,
                stats = emptyStats,
                filters = new
                {
                    trade_filters = new { filters = new { price = fallbackPriceFilter } }
                }
            },
            sort = new { price = "asc" }
        }, IgnoreNullJsonOpts), false));

        var sellerDirectUrl = !string.IsNullOrWhiteSpace(req.Trader)
            ? BuildListingDirectUrlCore(req.League, req.Category, statusOpt, req.Rarity, req.ItemName, baseType, req.Ilvl, req.Quality, req.Sockets, req.Corrupted, req.Trader, req.ExactPrice, cur)
            : null;

        string? lastError = null;
        for (var i = 0; i < payloads.Count; i++)
        {
            var (payloadBody, hasAccount) = payloads[i];
            try
            {
                var respJson = await SendWithRateLimitAsync("search", HttpMethod.Post, searchUrl, payloadBody, ct);
                using var parsedDoc = JsonDocument.Parse(respJson);
                var doc = parsedDoc.RootElement;
                var qid = doc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                var total = doc.TryGetProperty("total", out var totEl) ? totEl.GetInt32() : 0;
                var found = false;
                var resultCount = 0;
                if (doc.TryGetProperty("result", out var resEl) && resEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in resEl.EnumerateArray())
                    {
                        resultCount++;
                        if (r.GetString() == req.ListingId) found = true;
                    }
                }
                var searchLink = !string.IsNullOrEmpty(qid)
                    ? $"https://www.pathofexile.com/trade2/search/poe2/{leagueEnc}/{qid}"
                    : null;
                var resolvedDirectUrl = (hasAccount && searchLink != null)
                    ? searchLink
                    : (sellerDirectUrl ?? searchLink);
                if (found)
                {
                    var resp = new VerifyListingResponse
                    {
                        ListingId = req.ListingId,
                        Status = "AVAILABLE",
                        TotalMatches = total,
                        ResultCount = resultCount,
                        DirectUrl = resolvedDirectUrl
                    };
                    _verifyCache[verifyCacheKey] = (DateTimeOffset.UtcNow.Add(VerifyCacheTtl), resp);
                    return resp;
                }
                if (total > resultCount && resultCount > 0 && resolvedDirectUrl != null)
                {
                    var resp = new VerifyListingResponse
                    {
                        ListingId = req.ListingId,
                        Status = "UNCONFIRMED",
                        TotalMatches = total,
                        ResultCount = resultCount,
                        DirectUrl = resolvedDirectUrl
                    };
                    _verifyCache[verifyCacheKey] = (DateTimeOffset.UtcNow.Add(VerifyCacheTtl), resp);
                    return resp;
                }
                var soldResp = new VerifyListingResponse
                {
                    ListingId = req.ListingId,
                    Status = "SOLD",
                    TotalMatches = total,
                    ResultCount = resultCount,
                    DirectUrl = null
                };
                _verifyCache[verifyCacheKey] = (DateTimeOffset.UtcNow.Add(VerifyCacheTtl), soldResp);
                return soldResp;
            }
            catch (Exception ex) when (ex.Message.Contains("HTTP 400") && i < payloads.Count - 1)
            {
                lastError = ex.Message;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
                break;
            }
        }

        return new VerifyListingResponse
        {
            ListingId = req.ListingId,
            Status = "ERROR",
            Error = lastError ?? "Falha ao verificar anúncio."
        };
    }

    public void ClearCache()
    {
        if (!Directory.Exists(_config.CacheDir)) return;
        foreach (var f in Directory.GetFiles(_config.CacheDir, "*.json"))
        {
            try { File.Delete(f); } catch { }
        }
    }

    public static string GetCategoryForTradeKey(string tradeKey)
    {
        if (tradeKey.Contains("Jewel", StringComparison.OrdinalIgnoreCase))
            return "jewel";
        if (tradeKey.StartsWith("Charm ", StringComparison.OrdinalIgnoreCase) || string.Equals(tradeKey, "Charm", StringComparison.OrdinalIgnoreCase))
            return "flask.charm";
        return tradeKey switch
        {
            "Weapon 1" => "weapon.bow",
            "Weapon 2" => "armour.quiver",
            "Helmet" => "armour.helmet",
            "Body Armour" => "armour.chest",
            "Gloves" => "armour.gloves",
            "Boots" => "armour.boots",
            "Amulet" => "accessory.amulet",
            "Ring" => "accessory.ring",
            "Belt" => "accessory.belt",
            "Flask 1" => "flask.life",
            "Flask 2" => "flask.mana",
            _ => "armour"
        };
    }

    public static List<CustomStatFilter> FilterCustomStatsForSlot(List<CustomStatFilter>? customStats, string slotName)
    {
        if (customStats == null || customStats.Count == 0) return [];
        var matched = new List<CustomStatFilter>();
        foreach (var s in customStats)
        {
            if (string.IsNullOrWhiteSpace(s.Id)) continue;
            var target = string.IsNullOrWhiteSpace(s.TargetSlot) ? "ALL" : s.TargetSlot.Trim();
            if (string.Equals(target, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(s);
                continue;
            }
            var parts = target.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var hit = parts.Any(p =>
                string.Equals(p, slotName, StringComparison.OrdinalIgnoreCase) ||
                ((slotName is "Weapon 1" or "Weapon 2" or "Weapon 1 Swap" or "Weapon 2 Swap") && string.Equals(p, "Weapons", StringComparison.OrdinalIgnoreCase)) ||
                ((slotName is "Ring 1" or "Ring 2" or "Ring 3") && string.Equals(p, "Ring", StringComparison.OrdinalIgnoreCase)) ||
                (slotName.Contains("Jewel", StringComparison.OrdinalIgnoreCase) && string.Equals(p, "Jewel", StringComparison.OrdinalIgnoreCase)) ||
                ((slotName is "Flask 1" or "Flask 2") && string.Equals(p, "Flask", StringComparison.OrdinalIgnoreCase)) ||
                (slotName.StartsWith("Charm ", StringComparison.OrdinalIgnoreCase) && string.Equals(p, "Charm", StringComparison.OrdinalIgnoreCase)));
            if (hit) matched.Add(s);
        }
        return matched;
    }

    public static string NormalizeDefenseFocus(string? focus)
    {
        var f = (focus ?? "").Trim().ToLowerInvariant();
        return f is "armour" or "evasion" or "es" or "ar_ev" or "ev_es" or "ar_es" ? f : "";
    }

    private static bool IsArmourDefenseCategory(string category) =>
        category is "armour.helmet" or "armour.chest" or "armour.gloves" or "armour.boots"
            or "armour.shield" or "armour.buckler" or "armour.targe" or "armour.towershield"
            or "armour.crestshield" or "armour.focus";

    private static bool IsMartialWeaponCategory(string category) =>
        category.StartsWith("weapon.", StringComparison.OrdinalIgnoreCase) &&
        category is not ("weapon.wand" or "weapon.staff" or "weapon.sceptre");

    private static List<(string Body, string FilterKey)> BuildQueries(string category, string archetype, int maxLevelReq, string priceCurrency, double maxPrice, string status, string defenseFocus, List<CustomStatFilter> customStats)
    {
        var cur = (priceCurrency ?? "").Trim();
        object priceFilter = string.IsNullOrEmpty(cur)
            ? new { max = maxPrice }
            : new { option = cur, max = maxPrice };

        var baseFilters = new
        {
            type_filters = new { filters = new { category = new { option = category } } },
            req_filters = new { filters = new { lvl = new { max = maxLevelReq } } },
            misc_filters = new { filters = new { identified = new { option = "true" } } },
            trade_filters = new { filters = new { price = priceFilter } }
        };

        var defKey = NormalizeDefenseFocus(defenseFocus);
        var useDefFocus = defKey != "" && IsArmourDefenseCategory(category);
        object? defBaseFilters = null;
        object? defSort = null;
        var focusIncludesEs = defKey is "es" or "ev_es" or "ar_es";
        if (useDefFocus)
        {
            var equipFilters = new Dictionary<string, object>();
            if (defKey is "armour" or "ar_ev" or "ar_es") equipFilters["ar"] = new { min = 1 };
            if (defKey is "evasion" or "ar_ev" or "ev_es") equipFilters["ev"] = new { min = 1 };
            if (defKey is "es" or "ev_es" or "ar_es") equipFilters["es"] = new { min = 1 };
            defBaseFilters = new
            {
                type_filters = new { filters = new { category = new { option = category } } },
                req_filters = new { filters = new { lvl = new { max = maxLevelReq } } },
                misc_filters = new { filters = new { identified = new { option = "true" } } },
                equipment_filters = new { filters = equipFilters },
                trade_filters = new { filters = new { price = priceFilter } }
            };
            defSort = defKey switch
            {
                "armour" => new { ar = "desc" },
                "evasion" or "ar_ev" => new { ev = "desc" },
                _ => new { es = "desc" }
            };
        }

        (string Body, string FilterKey) Wrap(object filters, object[]? stats, object sort) => (
            JsonSerializer.Serialize(new
            {
                query = new { status = new { option = status }, filters, stats },
                sort
            }, IgnoreNullJsonOpts),
            JsonSerializer.Serialize(new { status, filters, stats }, IgnoreNullJsonOpts)
        );

        var list = new List<(string Body, string FilterKey)>();
        var isMartial = IsMartialWeaponCategory(category);

        // User-specified mandatory characteristics take priority
        if (customStats.Count > 0)
        {
            var capped = customStats.Take(2).ToList();
            object BuildStatEntry(CustomStatFilter f)
            {
                var val = new Dictionary<string, double>();
                if (f.Min.HasValue) val["min"] = f.Min.Value;
                if (f.Max.HasValue) val["max"] = f.Max.Value;
                return val.Count > 0 ? new { id = f.Id, value = val } : new { id = f.Id };
            }

            var customFilters = capped.Select(BuildStatEntry).ToList();
            var primarySort = isMartial
                ? (object)new { dps = "desc" }
                : new Dictionary<string, string> { [$"stat.{capped[0].Id}"] = "desc" };

            if (useDefFocus && defBaseFilters != null && defSort != null)
            {
                if (capped.Count == 1)
                {
                    var withRes = new List<object>(customFilters)
                    {
                        new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 15 } }
                    };
                    list.Add(Wrap(defBaseFilters, [new { type = "and", filters = withRes }], primarySort));
                }
                list.Add(Wrap(defBaseFilters, [new { type = "and", filters = customFilters }], defSort));
                list.Add(Wrap(defBaseFilters, [new { type = "and", filters = customFilters }], new { price = "asc" }));
            }

            if (capped.Count == 1 && !category.StartsWith("weapon.", StringComparison.OrdinalIgnoreCase) && category != "armour.quiver")
            {
                var withRes = new List<object>(customFilters)
                {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 15 } }
                };
                list.Add(Wrap(baseFilters, [new { type = "and", filters = withRes }], primarySort));
            }

            list.Add(Wrap(baseFilters, [new { type = "and", filters = customFilters }], primarySort));
            list.Add(Wrap(baseFilters, [new { type = "and", filters = customFilters }], new { price = "asc" }));
            return list;
        }

        // Defense-focused armour/shield/focus searches
        if (useDefFocus && defBaseFilters != null && defSort != null)
        {
            if (category == "armour.boots")
            {
                list.Add(Wrap(defBaseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_increased_movement_speed", value = new { min = 15 } },
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], defSort));
                list.Add(Wrap(defBaseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], defSort));
                list.Add(Wrap(defBaseFilters, null, defSort));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                return list;
            }
            if (category == "armour.focus")
            {
                if (focusIncludesEs)
                {
                    list.Add(Wrap(defBaseFilters, [new { type = "and", filters = new object[] {
                        new { id = "explicit.stat_2974417149", value = new { min = 25 } },
                        new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                    }}], defSort));
                }
                list.Add(Wrap(defBaseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_2974417149", value = new { min = 20 } }
                }}], defSort));
                list.Add(Wrap(defBaseFilters, null, defSort));
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                return list;
            }
            if (focusIncludesEs)
            {
                list.Add(Wrap(defBaseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], defSort));
                list.Add(Wrap(defBaseFilters, null, defSort));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                return list;
            }
            list.Add(Wrap(defBaseFilters, [new { type = "and", filters = new object[] {
                new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } },
                new { id = "pseudo.pseudo_total_life", value = new { min = 30 } }
            }}], defSort));
            list.Add(Wrap(defBaseFilters, [new { type = "and", filters = new object[] {
                new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
            }}], defSort));
            list.Add(Wrap(defBaseFilters, null, defSort));
            list.Add(Wrap(baseFilters, null, new { price = "asc" }));
            return list;
        }

        // Category- and archetype-aware default searches (100% class-agnostic)
        if (isMartial)
        {
            list.Add(Wrap(baseFilters, null, new { dps = "desc" }));
            list.Add(Wrap(baseFilters, null, new { pdps = "desc" }));
            list.Add(Wrap(baseFilters, null, new { price = "asc" }));
            return list;
        }

        switch (category)
        {
            case "weapon.wand":
            case "weapon.staff":
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_2974417149", value = new { min = 30 } }, // Spell Damage
                    new { id = "explicit.stat_2891184298", value = new { min = 8 } }   // Cast Speed
                }}], new Dictionary<string, string> { ["stat.explicit.stat_2974417149"] = "desc" }));
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_2974417149", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.explicit.stat_2974417149"] = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;

            case "weapon.sceptre":
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_2162097452", value = new { min = 1 } }   // +Minion Skills
                }}], new Dictionary<string, string> { ["stat.explicit.stat_2162097452"] = "desc" }));
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_3981240776", value = new { min = 1 } }   // Spirit
                }}], new Dictionary<string, string> { ["stat.explicit.stat_3981240776"] = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;

            case "armour.quiver":
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_681332047", value = new { min = 7 } },  // Attack Speed
                    new { id = "explicit.stat_387439868", value = new { min = 15 } }  // Ele Dmg w/ Attacks
                }}], new Dictionary<string, string> { ["stat.explicit.stat_387439868"] = "desc" }));
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_681332047", value = new { min = 6 } }
                }}], new Dictionary<string, string> { ["stat.explicit.stat_681332047"] = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;

            case "armour.focus":
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_2974417149", value = new { min = 25 } }, // Spell Damage
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.explicit.stat_2974417149"] = "desc" }));
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "explicit.stat_2974417149", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.explicit.stat_2974417149"] = "desc" }));
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;

            case "armour.gloves":
                if (archetype == "attack")
                {
                    list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                        new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 25 } },
                        new { id = "explicit.stat_681332047", value = new { min = 6 } }
                    }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                }
                else
                {
                    list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                        new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 30 } },
                        new { id = "pseudo.pseudo_total_life", value = new { min = 35 } }
                    }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                }
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;

            case "armour.boots":
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_increased_movement_speed", value = new { min = 15 } },
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;

            case "jewel":
                list.Add(Wrap(baseFilters, null, new { price = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;

            case "flask.life":
            case "flask.mana":
            case "flask.charm":
                list.Add(Wrap(baseFilters, null, new { price = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;

            default:
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 30 } },
                    new { id = "pseudo.pseudo_total_life", value = new { min = 35 } }
                }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                list.Add(Wrap(baseFilters, [new { type = "and", filters = new object[] {
                    new { id = "pseudo.pseudo_total_elemental_resistance", value = new { min = 20 } }
                }}], new Dictionary<string, string> { ["stat.pseudo.pseudo_total_elemental_resistance"] = "desc" }));
                list.Add(Wrap(baseFilters, null, new { price = "asc" }));
                break;
        }

        return list;
    }

    public static string BuildDirectSearchUrl(string league, string queryJson)
    {
        var innerJson = queryJson;
        try
        {
            using var doc = JsonDocument.Parse(queryJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("query", out var innerEl) &&
                innerEl.ValueKind == JsonValueKind.Object)
            {
                innerJson = innerEl.GetRawText();
            }
        }
        catch { }

        var inputBytes = Encoding.UTF8.GetBytes(innerJson);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(inputBytes, 0, inputBytes.Length);
        }
        var b64Url = Convert.ToBase64String(ms.ToArray())
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
        return $"https://www.pathofexile.com/trade2/search/poe2/{Uri.EscapeDataString(league)}/{b64Url}";
    }

    public static string BuildListingDirectUrl(TradeCandidate c, string league, string category, string status)
    {
        var baseType = !string.IsNullOrWhiteSpace(c.BaseType) ? c.BaseType.Trim() : (c.TypeLine ?? "").Trim();
        return BuildListingDirectUrlCore(
            league,
            category,
            status,
            c.Rarity,
            c.Name,
            baseType,
            c.Ilvl,
            c.Quality,
            c.Sockets,
            c.Corrupted,
            c.Trader,
            c.PriceAmount,
            c.PriceCurrency);
    }

    private static string BuildListingDirectUrlCore(
        string league,
        string category,
        string status,
        string? rarity,
        string? itemName,
        string baseType,
        int ilvl,
        int quality,
        int sockets,
        bool corrupted,
        string? trader,
        double priceAmount,
        string? priceCurrency)
    {
        var cur = (priceCurrency ?? "").Trim();
        var statusOpt = string.IsNullOrWhiteSpace(status) ? "securable" : status;
        var rarityLower = (rarity ?? "").Trim().ToLowerInvariant();
        string? rarityFilter = rarityLower is "normal" or "magic" or "rare" or "unique" ? rarityLower : null;
        string? uniqueName = (rarityFilter == "unique" && !string.IsNullOrWhiteSpace(itemName) &&
                              !string.Equals(itemName.Trim(), baseType, StringComparison.OrdinalIgnoreCase))
            ? itemName.Trim()
            : null;

        var tradeFilters = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(trader))
            tradeFilters["account"] = new { input = trader.Trim() };
        if (priceAmount > 0)
        {
            tradeFilters["price"] = string.IsNullOrEmpty(cur)
                ? new { min = priceAmount, max = priceAmount }
                : new { option = cur, min = priceAmount, max = priceAmount };
        }

        var catLower = (category ?? "").Trim().ToLowerInvariant();
        var supportsQuality = quality > 0 || (!catLower.StartsWith("jewel") && catLower != "flask.charm");
        var supportsSockets = sockets > 0 || catLower.StartsWith("weapon.") || (catLower.StartsWith("armour.") && catLower != "armour.quiver");

        var typeFilters = new Dictionary<string, object>();
        if (rarityFilter != null) typeFilters["rarity"] = new { option = rarityFilter };
        if (ilvl > 0) typeFilters["ilvl"] = new { min = ilvl, max = ilvl };
        if (supportsQuality) typeFilters["quality"] = new { min = quality, max = quality };

        var miscFilters = new Dictionary<string, object>
        {
            ["corrupted"] = new { option = corrupted ? "true" : "false" }
        };

        var filters = new Dictionary<string, object>
        {
            ["misc_filters"] = new { filters = miscFilters }
        };
        if (tradeFilters.Count > 0)
            filters["trade_filters"] = new { filters = tradeFilters };
        if (supportsSockets)
            filters["equipment_filters"] = new { filters = new { rune_sockets = new { min = sockets, max = sockets } } };
        if (typeFilters.Count > 0)
            filters["type_filters"] = new { filters = typeFilters };

        var innerQueryJson = JsonSerializer.Serialize(new
        {
            status = new { option = statusOpt },
            name = uniqueName,
            type = string.IsNullOrWhiteSpace(baseType) ? null : baseType,
            stats = new object[] { new { type = "and", filters = Array.Empty<object>() } },
            filters
        }, IgnoreNullJsonOpts);

        return BuildDirectSearchUrl(league, innerQueryJson);
    }

    private async Task<string> SendWithRateLimitAsync(string bucket, HttpMethod method, string url, string? jsonBody, CancellationToken ct)
    {
        await _rateLimiter.WaitTurnAsync(bucket, ct);

        if (_companion.IsAuthenticated)
        {
            CompanionBridgeService.CompanionHttpResponse? cResp = null;
            try
            {
                cResp = await _companion.SendTradeRequestAsync(bucket, method, url, jsonBody, ct);
            }
            catch (InvalidOperationException)
            {
                // Companion disconnected mid-flight — fall back cleanly to direct HTTP below.
            }

            if (cResp != null)
            {
                _rateLimiter.UpdateFromHeaders(bucket, cResp.Headers, cResp.StatusCode);
                if (cResp.StatusCode is 401 or 403)
                {
                    _companion.MarkLoggedOut();
                }
                if (cResp.StatusCode >= 200 && cResp.StatusCode < 300)
                    return cResp.Body;
                throw new InvalidOperationException($"HTTP {cResp.StatusCode} em {bucket}: {cResp.Body}");
            }
        }

        using var req = new HttpRequestMessage(method, url);
        if (jsonBody != null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, ct);
        _rateLimiter.UpdateFromHeaders(bucket, resp.Headers, (int)resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} em {bucket}: {body}");
        return body;
    }

    private static string StripBrackets(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = BracketPipeRegex().Replace(s, "$2");
        return BracketSimpleRegex().Replace(t, "$1").Trim();
    }

    private static string GetModText(JsonElement modEl)
    {
        if (modEl.ValueKind == JsonValueKind.String)
            return StripBrackets(modEl.GetString());
        var prefix = new StringBuilder();
        if (modEl.TryGetProperty("flags", out var flags) && flags.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in flags.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.True)
                    prefix.Append('{').Append(p.Name).Append('}');
            }
        }
        var desc = modEl.TryGetProperty("description", out var d) ? d.GetString() : modEl.ToString();
        return prefix + StripBrackets(desc);
    }

    private static TradeCandidate? ConvertTradeEntry(JsonElement entry, string searchUrl)
    {
        if (!entry.TryGetProperty("item", out var item)) return null;
        var lines = new List<string>();
        var rarity = item.TryGetProperty("rarity", out var rEl) ? (rEl.GetString() ?? "RARE").ToUpperInvariant() : "RARE";
        var nameRaw = item.TryGetProperty("name", out var nEl) ? StripBrackets(nEl.GetString()) : "";
        var typeLine = item.TryGetProperty("typeLine", out var tEl) ? StripBrackets(tEl.GetString()) : "";
        var baseType = item.TryGetProperty("baseType", out var btEl) ? StripBrackets(btEl.GetString()) : "";
        if (string.IsNullOrEmpty(baseType)) baseType = typeLine;
        lines.Add($"Rarity: {rarity}");
        if (!string.IsNullOrEmpty(nameRaw)) lines.Add(nameRaw);
        lines.Add(typeLine);

        string? armour = null, evasion = null, es = null, spirit = null, charmSlots = null, quality = null;
        string? physDmg = null, eleDmg = null, chaosDmg = null, crit = null, aps = null;
        var extraProps = new List<string>();
        var eleDmgParts = new List<string>();
        int? lvlReq = null;

        if (item.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Array)
        {
            foreach (var prop in props.EnumerateArray())
            {
                var pName = prop.TryGetProperty("name", out var pn) ? StripBrackets(pn.GetString()) : "";
                if (!prop.TryGetProperty("values", out var vals) || vals.ValueKind != JsonValueKind.Array || vals.GetArrayLength() == 0)
                    continue;
                var first = vals[0][0].GetString();
                if (pName == "Armour") armour = first;
                else if (pName == "Evasion Rating") evasion = first;
                else if (pName == "Energy Shield") es = first;
                else if (pName == "Quality") quality = first is null ? null : new string(first.Where(char.IsDigit).ToArray());
                else if (pName == "Spirit") spirit = first;
                else if (pName == "Charm Slots") charmSlots = first;
                else if (pName == "Physical Damage") physDmg = first;
                else if (pName == "Elemental Damage")
                {
                    foreach (var v in vals.EnumerateArray())
                    {
                        var s = v[0].GetString();
                        if (!string.IsNullOrEmpty(s)) eleDmgParts.Add(s);
                    }
                }
                else if (pName is "Fire Damage" or "Cold Damage" or "Lightning Damage")
                {
                    if (!string.IsNullOrEmpty(first)) eleDmgParts.Add(first);
                }
                else if (pName == "Chaos Damage") chaosDmg = first;
                else if (pName == "Critical Hit Chance") crit = first;
                else if (pName == "Attacks per Second") aps = first;
                else if (pName.StartsWith("Recovers", StringComparison.OrdinalIgnoreCase)
                    || pName.StartsWith("Lasts", StringComparison.OrdinalIgnoreCase)
                    || pName.StartsWith("Consumes", StringComparison.OrdinalIgnoreCase)
                    || pName is "Life" or "Mana" or "Charges")
                {
                    if (!string.IsNullOrEmpty(first))
                        extraProps.Add($"{pName}: {first}");
                }
            }
        }
        if (eleDmgParts.Count > 0) eleDmg = string.Join(", ", eleDmgParts);

        if (charmSlots != null) lines.Add($"Charm Slots: {charmSlots}");
        if (spirit != null) lines.Add($"Spirit: {spirit}");
        if (armour != null) lines.Add($"Armour: {armour}");
        if (evasion != null) lines.Add($"Evasion: {evasion}");
        if (es != null) lines.Add($"Energy Shield: {es}");
        if (physDmg != null) lines.Add($"Physical Damage: {physDmg}");
        if (eleDmg != null) lines.Add($"Elemental Damage: {eleDmg}");
        if (chaosDmg != null) lines.Add($"Chaos Damage: {chaosDmg}");
        if (crit != null) lines.Add($"Critical Hit Chance: {crit}");
        if (aps != null) lines.Add($"Attacks per Second: {aps}");
        foreach (var ep in extraProps) lines.Add(ep);
        var ilvl = item.TryGetProperty("ilvl", out var ilEl) ? ilEl.GetInt32() : 0;
        if (ilvl > 0) lines.Add($"Item Level: {ilvl}");
        var qualityVal = int.TryParse(quality, out var qParsed) ? qParsed : 0;
        lines.Add($"Quality: {qualityVal}");
        var socketCount = 0;
        if (item.TryGetProperty("sockets", out var sEl) && sEl.ValueKind == JsonValueKind.Array && sEl.GetArrayLength() > 0)
        {
            socketCount = sEl.GetArrayLength();
            lines.Add($"Sockets: {string.Join(" ", Enumerable.Repeat("S", socketCount))}");
        }
        int? reqStr = null, reqDex = null, reqInt = null;
        if (item.TryGetProperty("requirements", out var reqs) && reqs.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in reqs.EnumerateArray())
            {
                var rn = r.TryGetProperty("name", out var rnp) ? StripBrackets(rnp.GetString()) : "";
                if (!r.TryGetProperty("values", out var rv) || rv.ValueKind != JsonValueKind.Array || rv.GetArrayLength() == 0)
                    continue;
                if (!int.TryParse(rv[0][0].GetString(), out var val) || val <= 0)
                    continue;
                if (string.Equals(rn, "Level", StringComparison.OrdinalIgnoreCase)) lvlReq = val;
                else if (rn.Equals("Str", StringComparison.OrdinalIgnoreCase) || rn.Equals("Strength", StringComparison.OrdinalIgnoreCase)) reqStr = val;
                else if (rn.Equals("Dex", StringComparison.OrdinalIgnoreCase) || rn.Equals("Dexterity", StringComparison.OrdinalIgnoreCase)) reqDex = val;
                else if (rn.Equals("Int", StringComparison.OrdinalIgnoreCase) || rn.Equals("Intelligence", StringComparison.OrdinalIgnoreCase)) reqInt = val;
            }
        }
        if (lvlReq.HasValue)
        {
            var reqParts = new List<string> { $"Level {lvlReq.Value}" };
            if (reqStr.HasValue) reqParts.Add($"{reqStr.Value} Str");
            if (reqDex.HasValue) reqParts.Add($"{reqDex.Value} Dex");
            if (reqInt.HasValue) reqParts.Add($"{reqInt.Value} Int");
            lines.Add($"Requires: {string.Join(", ", reqParts)}");
            lines.Add($"LevelReq: {lvlReq.Value}");
        }

        List<string> ReadMods(string propName)
        {
            var res = new List<string>();
            if (item.TryGetProperty(propName, out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var m in arr.EnumerateArray()) res.Add(GetModText(m));
            return res;
        }

        var enchantMods = ReadMods("enchantMods");
        var runeMods = ReadMods("runeMods");
        var implicitMods = ReadMods("implicitMods");
        var fracturedMods = ReadMods("fracturedMods");
        var explicitMods = ReadMods("explicitMods");
        var mutatedMods = ReadMods("mutatedMods");
        var desecratedMods = ReadMods("desecratedMods");
        var craftedMods = ReadMods("craftedMods");

        lines.Add($"Implicits: {enchantMods.Count + runeMods.Count + implicitMods.Count}");
        var summaryMods = new List<string>();
        foreach (var m in enchantMods) { lines.Add($"{{enchant}}{m}"); summaryMods.Add($"[E] {m}"); }
        foreach (var m in runeMods) { lines.Add($"{{enchant}}{{rune}}{m}"); summaryMods.Add($"[R] {m}"); }
        foreach (var m in implicitMods) { lines.Add(m); summaryMods.Add($"[I] {m}"); }
        foreach (var m in fracturedMods) { lines.Add($"{{fractured}}{m}"); summaryMods.Add(m); }
        foreach (var m in explicitMods) { lines.Add(m); summaryMods.Add(m); }
        foreach (var m in mutatedMods) { lines.Add(m); summaryMods.Add(m); }
        foreach (var m in desecratedMods) { lines.Add($"{{desecrated}}{m}"); summaryMods.Add(m); }
        foreach (var m in craftedMods) { lines.Add($"{{crafted}}{m}"); summaryMods.Add(m); }
        var corrupted = item.TryGetProperty("corrupted", out var corEl) && corEl.ValueKind == JsonValueKind.True;
        if (corrupted) lines.Add("Corrupted");

        double priceAmount = 0;
        var priceCurrency = "";
        long goldFee = 0;
        var trader = "";
        if (entry.TryGetProperty("listing", out var listing))
        {
            if (listing.TryGetProperty("price", out var p))
            {
                if (p.TryGetProperty("amount", out var a)) priceAmount = a.GetDouble();
                if (p.TryGetProperty("currency", out var cur)) priceCurrency = cur.GetString() ?? "";
            }
            if (listing.TryGetProperty("fee", out var feeEl) && feeEl.ValueKind == JsonValueKind.Number)
                goldFee = feeEl.GetInt64();
            if (listing.TryGetProperty("account", out var acc) && acc.TryGetProperty("name", out var an))
                trader = an.GetString() ?? "";
        }

        return new TradeCandidate
        {
            Id = entry.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "",
            Name = !string.IsNullOrEmpty(nameRaw) ? nameRaw : typeLine,
            TypeLine = typeLine,
            BaseType = baseType,
            Rarity = rarity,
            Ilvl = ilvl,
            Quality = qualityVal,
            LevelReq = lvlReq,
            PriceAmount = priceAmount,
            PriceCurrency = priceCurrency,
            PriceStr = priceAmount > 0 ? $"{priceAmount} {priceCurrency}" : "?",
            GoldFee = goldFee,
            Trader = trader,
            Corrupted = corrupted,
            Sockets = socketCount,
            PhysDmg = physDmg,
            EleDmg = eleDmg,
            ChaosDmg = chaosDmg,
            Aps = aps,
            Mods = summaryMods,
            ItemString = string.Join("\n", lines),
            SearchUrl = searchUrl
        };
    }

    private static string ComputeCacheKey(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
