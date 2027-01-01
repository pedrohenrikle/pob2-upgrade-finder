using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using PoB2UpgradeFinder.Models;
using PoB2UpgradeFinder.Services;

const string AppVersion = AppUpdateService.CurrentVersion;
var currentExePath = Environment.ProcessPath ?? "";
var baseDir = AppContext.BaseDirectory;
var webRoot = Directory.Exists(Path.Combine(baseDir, "wwwroot"))
    ? Path.Combine(baseDir, "wwwroot")
    : Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = baseDir,
    WebRootPath = webRoot
});
builder.Services.AddHttpClient("PoE", c =>
{
    c.Timeout = TimeSpan.FromSeconds(25);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("PoB2UpgradeFinder/1.0");
});
builder.Services.AddSingleton<AppConfigService>();
builder.Services.AddSingleton<TradeRateLimiter>();
builder.Services.AddSingleton<CompanionBridgeService>();
builder.Services.AddSingleton<MarketCurrencyService>();
builder.Services.AddSingleton<CraftingMarketService>();
builder.Services.AddSingleton<MarketStatsService>();
builder.Services.AddSingleton<AppUpdateService>();
builder.Services.AddSingleton<TradeApiService>();
builder.Services.AddSingleton<PoBHeadlessService>();

var app = builder.Build();
var cfgService = app.Services.GetRequiredService<AppConfigService>();
var port = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var envPort) && envPort > 0
    ? envPort
    : cfgService.Config.Port;
app.Urls.Clear();
app.Urls.Add($"http://127.0.0.1:{port}");

var fileProvider = new PhysicalFileProvider(webRoot);
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = fileProvider,
    OnPrepareResponse = ctx =>
    {
        var ct = ctx.Context.Response.ContentType;
        if (!string.IsNullOrEmpty(ct) &&
            (ct.StartsWith("text/html") || ct.StartsWith("text/css") || ct.Contains("javascript")) &&
            !ct.Contains("charset", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.ContentType = ct + "; charset=utf-8";
        }
        ctx.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        ctx.Context.Response.Headers.Pragma = "no-cache";
    }
});

var extensionDir = Directory.Exists(Path.Combine(baseDir, "extension"))
    ? Path.Combine(baseDir, "extension")
    : Path.Combine(Directory.GetCurrentDirectory(), "extension");

app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.Map("/ws/companion", async (HttpContext ctx, CompanionBridgeService companion) =>
{
    if (!CompanionBridgeService.IsAllowedHandshake(ctx.Request))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await companion.HandleConnectionAsync(ws, ctx.RequestAborted);
});

app.MapPost("/api/companion/open-folder", () =>
{
    if (!Directory.Exists(extensionDir))
        return Results.BadRequest(new { error = "Pasta da extensão não encontrada nesta instalação." });
    try
    {
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{extensionDir}\"") { UseShellExecute = true });
        return Results.Ok(new { ok = true, path = extensionDir });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapGet("/api/companion/pob2-companion-firefox.xpi", () =>
{
    var xpiPath = Path.Combine(extensionDir, "pob2-companion-firefox.xpi");
    if (!File.Exists(xpiPath))
        return Results.NotFound(new { error = "Arquivo .xpi assinado do Firefox não encontrado nesta instalação." });
    return Results.File(xpiPath, "application/x-xpinstall");
});

app.MapGet("/api/status", (AppConfigService cfg, PoBHeadlessService pob, TradeRateLimiter rl, CompanionBridgeService companion) =>
{
    var localBuilds = cfg.ListLocalBuilds();
    return Results.Ok(new
    {
        appVersion = AppVersion,
        exePath = currentExePath,
        pobInstallDir = cfg.Config.PoBInstallDir,
        pobDetected = !string.IsNullOrEmpty(cfg.Config.PoBInstallDir) && File.Exists(Path.Combine(cfg.Config.PoBInstallDir, "lua51.dll")),
        pobDocumentsDir = cfg.Config.PoBDocumentsDir,
        localBuilds = localBuilds.Select(p => new { path = p, name = Path.GetFileNameWithoutExtension(p), updated = File.GetLastWriteTimeUtc(p) }),
        rateLimit = rl.GetStatus(),
        companion = companion.GetStatus(extensionDir),
        currentBuild = pob.CurrentBuild,
        cacheMinutes = cfg.Config.CacheMinutes,
        port = cfg.Config.Port
    });
});

app.MapPost("/api/settings", (AppConfig updated, AppConfigService cfg) =>
{
    var cur = cfg.Config;
    if (!string.IsNullOrWhiteSpace(updated.PoBInstallDir)) cur.PoBInstallDir = updated.PoBInstallDir.Trim();
    if (!string.IsNullOrWhiteSpace(updated.PoBDocumentsDir)) cur.PoBDocumentsDir = updated.PoBDocumentsDir.Trim();
    if (updated.CacheMinutes > 0) cur.CacheMinutes = Math.Clamp(updated.CacheMinutes, 1, 240);
    cfg.SaveConfig(cur);
    return Results.Ok(new { ok = true, config = cur });
});

app.MapPost("/api/cache/clear", (TradeApiService trade) =>
{
    trade.ClearCache();
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/market/currencies", async (string? league, PoBHeadlessService pob, MarketCurrencyService currencies, CancellationToken ct) =>
{
    var lg = string.IsNullOrWhiteSpace(league) ? (pob.CurrentBuild?.League ?? "Conquerors of Wraeclast") : league.Trim();
    var res = await currencies.GetCurrenciesAsync(lg, ct);
    return Results.Ok(res);
});

app.MapGet("/api/market/crafting", async (string? league, PoBHeadlessService pob, CraftingMarketService craftingMarket, CancellationToken ct) =>
{
    var lg = string.IsNullOrWhiteSpace(league) ? (pob.CurrentBuild?.League ?? "Conquerors of Wraeclast") : league.Trim();
    var res = await craftingMarket.GetCraftingMarketAsync(lg, ct);
    return Results.Ok(res);
});

app.MapGet("/api/market/stats", async (string? q, MarketStatsService stats, CancellationToken ct) =>
{
    var res = await stats.SearchStatsAsync(q, ct);
    return Results.Ok(res);
});

app.MapGet("/api/market/stats/presets", (MarketStatsService stats) => Results.Ok(stats.GetPresets()));

app.MapGet("/api/update/check", async (bool? force, AppUpdateService updater, CancellationToken ct) =>
{
    var res = await updater.CheckForUpdateAsync(force == true, ct);
    return Results.Ok(res);
});

var opGate = new SemaphoreSlim(1, 1);

app.MapPost("/api/update/apply", async (AppUpdateService updater, CancellationToken ct) =>
{
    if (!await opGate.WaitAsync(0))
        return Results.Conflict(new { error = "Aguarde a operação atual terminar antes de atualizar." });
    try
    {
        var target = await updater.ApplyUpdateAsync(ct);
        return Results.Ok(new { ok = true, targetVersion = target, message = $"Atualizando para {target}..." });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        opGate.Release();
    }
});

app.MapPost("/api/build/load-local", async (BuildLoadRequest? req, AppConfigService cfg, PoBHeadlessService pob) =>
{
    if (!await opGate.WaitAsync(0))
        return Results.Conflict(new { error = "Aguarde a operação atual terminar antes de trocar a build." });
    try
    {
        var sourcePath = req?.SourcePath;
        var label = "";

        if (string.IsNullOrEmpty(sourcePath))
        {
            var firstXml = cfg.ListLocalBuilds().FirstOrDefault();
            if (firstXml == null)
                return Results.BadRequest(new { error = "Nenhuma build .xml encontrada na pasta de builds do PoB2. Salve sua build no PoB2 ou cole/envie um arquivo XML." });
            sourcePath = firstXml;
            label = Path.GetFileNameWithoutExtension(firstXml);
        }
        else
        {
            if (!File.Exists(sourcePath))
                return Results.BadRequest(new { error = "Arquivo de build não encontrado." });
            if (!sourcePath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Apenas arquivos de build .xml do PoB2 são suportados." });
            label = Path.GetFileNameWithoutExtension(sourcePath);
        }

        var snap = await pob.LoadBuildAsync(sourcePath, label, req?.MainSkillName, req?.SecondarySkillName, req?.EnemyLevel ?? 0, req?.League);
        return Results.Ok(snap);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        opGate.Release();
    }
});

app.MapPost("/api/build/recalc", async (RecalcBuildRequest req, PoBHeadlessService pob) =>
{
    if (!await opGate.WaitAsync(0))
        return Results.Conflict(new { error = "Aguarde a operação atual terminar antes de recalcular." });
    try
    {
        var snap = await pob.ReloadCurrentBuildAsync(req.MainSkillName, req.SecondarySkillName, req.EnemyLevel, req.League);
        return Results.Ok(snap);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        opGate.Release();
    }
});

app.MapPost("/api/build/load-xml", async (XmlBuildRequest req, AppConfigService cfg, PoBHeadlessService pob) =>
{
    if (!await opGate.WaitAsync(0))
        return Results.Conflict(new { error = "Aguarde a operação atual terminar antes de carregar o XML." });
    try
    {
        if (string.IsNullOrWhiteSpace(req.Xml))
            return Results.BadRequest(new { error = "XML vazio." });
        if (req.Xml.Length > 5_000_000)
            return Results.BadRequest(new { error = "XML excede o tamanho máximo permitido (5 MB)." });
        if (!req.Xml.Contains("<PathOfBuilding", StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = "Conteúdo inválido: não parece ser um XML exportado pelo Path of Building 2." });
        var tmpFile = Path.Combine(cfg.TempDir, $"uploaded_build_{Guid.NewGuid():N}.xml");
        await File.WriteAllTextAsync(tmpFile, req.Xml, new UTF8Encoding(false));

        // Keep newest 3 uploaded XMLs so the active build stays reloadable.
        try
        {
            var oldFiles = Directory.GetFiles(cfg.TempDir, "uploaded_build_*.xml")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Skip(3);
            foreach (var old in oldFiles)
            {
                try { File.Delete(old); } catch { }
            }
        }
        catch { }

        var snap = await pob.LoadBuildAsync(tmpFile, string.IsNullOrWhiteSpace(req.Label) ? "XML Colado" : req.Label, req.MainSkillName, req.SecondarySkillName, req.EnemyLevel, req.League);
        return Results.Ok(snap);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        opGate.Release();
    }
});

app.MapPost("/api/search-evaluate", async (
    SearchAndEvaluateRequest req,
    PoBHeadlessService pob,
    TradeApiService trade,
    CompanionBridgeService companion,
    MarketCurrencyService currencies,
    CraftingMarketService craftingMarket,
    CancellationToken ct) =>
{
    if (!await opGate.WaitAsync(0))
        return Results.Conflict(new { error = "Já existe uma busca em andamento. Aguarde concluir." });
    try
    {
        if (pob.CurrentBuild == null)
            return Results.BadRequest(new { error = "Carregue uma build antes de buscar no mercado." });
        if (req.Slots == null || req.Slots.Count == 0)
            return Results.BadRequest(new { error = "Selecione pelo menos um slot." });

        var league = string.IsNullOrWhiteSpace(req.League) ? pob.CurrentBuild.League : req.League;
        var maxLv = req.MaxLevelReq > 0 ? req.MaxLevelReq : pob.CurrentBuild.Level;
        var priceCurrency = (req.PriceCurrency ?? "").Trim();
        var defenseFocus = TradeApiService.NormalizeDefenseFocus(req.DefenseFocus);
        var budgetLabel = MarketCurrencyService.GetShortLabel(priceCurrency);
        var totalBudget = req.TotalBudget > 0 ? req.TotalBudget : 7;
        var maxPerSlot = req.MaxPricePerSlot > 0 ? req.MaxPricePerSlot : Math.Max(1, totalBudget);
        var warnings = new List<string>();

        var currencyData = await currencies.GetCurrenciesAsync(league, ct);
        var craftMarket = await craftingMarket.GetCraftingMarketAsync(league, ct);
        var rates = currencyData.RatesInExalted;
        var craftOpts = req.Craft ?? new CraftOptions();
        var maxSlotBudgetExRaw = MarketCurrencyService.ConvertAmount(maxPerSlot, priceCurrency, "exalted", rates);
        var maxSlotBudgetEx = maxSlotBudgetExRaw > 0 ? maxSlotBudgetExRaw : maxPerSlot;
        var archetype = pob.CurrentBuild.Archetype ?? "attack";
        var gearBySlot = pob.CurrentBuild.Gear.ToDictionary(g => g.Slot, g => g, StringComparer.OrdinalIgnoreCase);

        // Resolve each selected slot's real equipped trade category and deduplicate identical API searches
        var slotPlan = new List<(string Slot, string Category, string CategoryLabel, List<CustomStatFilter> Custom, string SearchKey)>();
        var uniqueSearches = new Dictionary<string, (string Category, string SlotKeyForCustom, List<CustomStatFilter> Custom)>();

        foreach (var slot in req.Slots)
        {
            gearBySlot.TryGetValue(slot, out var eq);
            var isWeaponSlot = slot is "Weapon 1" or "Weapon 2" or "Weapon 1 Swap" or "Weapon 2 Swap";
            if (isWeaponSlot && (eq == null || eq.IsEmpty || string.IsNullOrWhiteSpace(eq.TradeCategory)))
            {
                if (slot == "Weapon 2")
                    warnings.Add("Arma 2 está vazia (ex.: arma de 2 mãos) — slot ignorado.");
                else if (slot is "Weapon 1 Swap" or "Weapon 2 Swap")
                {
                    if (eq != null && !eq.IsEmpty)
                        warnings.Add($"{slot} sem categoria de Trade reconhecida — slot ignorado.");
                }
                else
                    warnings.Add($"{slot} está vazio ou sem categoria de Trade reconhecida — slot ignorado.");
                continue;
            }

            var category = (eq != null && !string.IsNullOrWhiteSpace(eq.TradeCategory))
                ? eq.TradeCategory
                : TradeApiService.GetCategoryForTradeKey(slot);
            var catLabel = eq?.CategoryLabel ?? "";

            var matchedCustom = TradeApiService.FilterCustomStatsForSlot(req.CustomStats, slot);
            if (matchedCustom.Count > 2)
                warnings.Add($"{slot}: limite de 2 características obrigatórias simultâneas — usando as 2 primeiras.");

            var customSig = string.Join(",", matchedCustom.Take(2).Select(c => $"{c.Id}:{c.Min}:{c.Max}"));
            var searchKey = $"{category}|{customSig}";

            slotPlan.Add((slot, category, catLabel, matchedCustom, searchKey));
            uniqueSearches.TryAdd(searchKey, (category, slot, matchedCustom));
        }

        var fetchedByKey = new Dictionary<string, TradeApiService.SlotQueryResult>();
        var hitRateLimit = false;
        foreach (var (searchKey, spec) in uniqueSearches)
        {
            if (hitRateLimit)
            {
                try
                {
                    var cachedRes = await trade.SearchSlotAsync(
                        spec.Category, spec.SlotKeyForCustom, archetype, league, maxLv,
                        priceCurrency, maxPerSlot, req.Status, defenseFocus, spec.Custom,
                        forceRefresh: false, onlyCache: true, ct, allowStaleCache: true);
                    if (cachedRes.Items.Count > 0)
                        fetchedByKey[searchKey] = cachedRes;
                }
                catch { }
                continue;
            }
            try
            {
                var res = await trade.SearchSlotAsync(
                    spec.Category, spec.SlotKeyForCustom, archetype, league, maxLv,
                    priceCurrency, maxPerSlot, req.Status, defenseFocus, spec.Custom,
                    req.ForceRefresh, req.OnlyCache, ct, allowStaleCache: req.OnlyCache);
                fetchedByKey[searchKey] = res;
            }
            catch (Exception ex)
            {
                warnings.Add($"Falha ao buscar {spec.Category}: {ex.Message}");
                if (ex.Message.Contains("cooldown", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("Proteção anti-ban", StringComparison.OrdinalIgnoreCase)
                    || ex.Message.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase))
                {
                    hitRateLimit = true;
                    try
                    {
                        var stale = await trade.SearchSlotAsync(
                            spec.Category, spec.SlotKeyForCustom, archetype, league, maxLv,
                            priceCurrency, maxPerSlot, req.Status, defenseFocus, spec.Custom,
                            forceRefresh: false, onlyCache: true, ct, allowStaleCache: true);
                        if (stale.Items.Count > 0)
                        {
                            fetchedByKey[searchKey] = stale;
                            warnings.Add($"Usando cache salvo para {spec.Category} e demais slots disponíveis.");
                        }
                    }
                    catch { }
                }
            }
        }

        var slotResults = new List<SlotEvaluationResult>();
        foreach (var item in slotPlan)
        {
            if (!fetchedByKey.TryGetValue(item.SearchKey, out var fetched) || fetched.Items.Count == 0)
                continue;

            var evaluated = await pob.EvaluateSlotAsync(
                item.Slot, item.CategoryLabel, fetched.Items,
                craftOpts, maxSlotBudgetEx, req.Preset, req.AllowAttrRespec, defenseFocus,
                craftMarket, rates);
            foreach (var e in evaluated)
            {
                e.NormalizedCost = MarketCurrencyService.ConvertAmount(e.PriceAmount, e.PriceCurrency, priceCurrency, rates);
                e.CraftCostNormalized = e.CraftCostEx > 0
                    ? Math.Max(0, MarketCurrencyService.ConvertAmount(e.CraftCostEx, "exalted", priceCurrency, rates))
                    : 0;
                e.TotalCostNormalized = Math.Max(0, e.NormalizedCost) + e.CraftCostNormalized;
                e.UtilityScore = BudgetOptimizer.ComputeUtilityScore(e, item.Slot);
                e.BudgetCurrencyLabel = budgetLabel;
                if (string.IsNullOrEmpty(e.DirectTradeUrl))
                    e.DirectTradeUrl = TradeApiService.BuildListingDirectUrl(e, league, item.Category, req.Status);
                e.Score = BudgetOptimizer.ScoreCandidate(e, item.Slot, req.Preset, item.CategoryLabel, req.AllowAttrRespec, defenseFocus);
            }

            evaluated = evaluated.OrderByDescending(e => e.Score).ToList();
            slotResults.Add(new SlotEvaluationResult
            {
                Slot = item.Slot,
                TradeKey = item.Category,
                TradeCategory = item.Category,
                CategoryLabel = item.CategoryLabel,
                TradeUrl = fetched.TradeUrl,
                TotalListings = fetched.Total,
                FromCache = fetched.FromCache,
                Items = evaluated
            });
        }

        var comboSpecs = BudgetOptimizer.BuildBudgetCombos(slotResults, totalBudget, req.Preset, req.AllowAttrRespec, defenseFocus);
        var combos = await pob.SimulateCombosAsync(comboSpecs);
        foreach (var combo in combos)
        {
            combo.TotalCostNormalized = combo.Selected.Sum(i => Math.Max(0, i.TotalCostNormalized > 0 ? i.TotalCostNormalized : i.NormalizedCost));
            combo.CraftCostNormalized = combo.Selected.Sum(i => Math.Max(0, i.CraftCostNormalized));
            combo.TotalGoldFee = combo.Selected.Sum(i => Math.Max(0, i.GoldFee));
            combo.BudgetCurrencyId = priceCurrency;
            combo.BudgetCurrencyLabel = budgetLabel;
            combo.CostBreakdown = BudgetOptimizer.FormatCostBreakdown(combo.Selected);
            combo.CraftBreakdown = BudgetOptimizer.FormatCraftBreakdown(combo.Selected);
            combo.HasRngCraft = combo.Selected.Any(i => i.CraftIsRng);
        }
        // Always show strictly compatible combos first unless user opted into attribute respec
        if (!req.AllowAttrRespec)
            combos = combos.OrderByDescending(c => c.Usable).ToList();

        return Results.Ok(new SearchAndEvaluateResponse
        {
            Build = pob.CurrentBuild,
            BudgetCurrencyId = priceCurrency,
            BudgetCurrencyLabel = budgetLabel,
            RatesLive = currencyData.RatesLive,
            UsedCompanion = companion.IsAuthenticated,
            DefenseFocus = defenseFocus,
            Slots = slotResults,
            Combos = combos,
            Warnings = warnings
        });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    finally
    {
        opGate.Release();
    }
});

app.MapPost("/api/trade/verify", async (VerifyListingRequest req, TradeApiService trade, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.League) || string.IsNullOrWhiteSpace(req.ListingId))
        return Results.BadRequest(new { error = "Liga e ID do anúncio são obrigatórios." });
    try
    {
        var res = await trade.VerifyListingAsync(req, ct);
        return Results.Ok(res);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

var localUrl = $"http://127.0.0.1:{port}";
var alreadyRunning = false;
try
{
    using var tcp = new TcpClient();
    using var cts = new CancellationTokenSource(250);
    await tcp.ConnectAsync("127.0.0.1", port, cts.Token);
    alreadyRunning = tcp.Connected;
}
catch { }

if (alreadyRunning)
{
    var sameInstance = false;
    try
    {
        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        var statusJson = await probe.GetStringAsync($"{localUrl}/api/status");
        using var doc = JsonDocument.Parse(statusJson);
        var root = doc.RootElement;
        var runningVer = root.TryGetProperty("appVersion", out var vEl) ? vEl.GetString() : null;
        var runningPath = root.TryGetProperty("exePath", out var pEl) ? pEl.GetString() : null;
        sameInstance = string.Equals(runningVer, AppVersion, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(runningPath)
            && string.Equals(runningPath, currentExePath, StringComparison.OrdinalIgnoreCase);
    }
    catch { }

    if (sameInstance)
    {
        Console.WriteLine($"PoB2 Upgrade Finder ({AppVersion}) já está rodando em {localUrl}");
        if (Environment.GetEnvironmentVariable("NO_BROWSER") != "1")
        {
            try { Process.Start(new ProcessStartInfo(localUrl) { UseShellExecute = true }); } catch { }
        }
        return;
    }

    var others = Process.GetProcessesByName("PoB2UpgradeFinder")
        .Where(p => p.Id != Environment.ProcessId)
        .ToList();
    foreach (var other in others)
    {
        try
        {
            Console.WriteLine($"Encerrando instância antiga (PID {other.Id}) para iniciar versão {AppVersion}...");
            other.Kill(entireProcessTree: true);
            other.WaitForExit(2000);
        }
        catch { }
        finally { other.Dispose(); }
    }

    if (others.Count > 0)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(1500);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var busy = false;
            try
            {
                using var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(150);
                await tcp.ConnectAsync("127.0.0.1", port, cts.Token);
                busy = tcp.Connected;
            }
            catch { }
            if (!busy) break;
            await Task.Delay(100);
        }
    }
}

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"PoB2 Upgrade Finder rodando em {localUrl}");
    if (cfgService.Config.OpenBrowser && Environment.GetEnvironmentVariable("NO_BROWSER") != "1")
    {
        try { Process.Start(new ProcessStartInfo(localUrl) { UseShellExecute = true }); } catch { }
    }
});

using var tray = new TrayIconHost();
if (Environment.GetEnvironmentVariable("NO_BROWSER") != "1")
{
    tray.Start(localUrl, cfgService.DataDir, app.Lifetime);
}

await app.RunAsync();

record BuildLoadRequest(string? SourcePath, string? MainSkillName, string? SecondarySkillName, int EnemyLevel, string? League);
record RecalcBuildRequest(string? MainSkillName, string? SecondarySkillName, int EnemyLevel, string? League);
record XmlBuildRequest(string Xml, string? Label, string? MainSkillName, string? SecondarySkillName, int EnemyLevel, string? League);
