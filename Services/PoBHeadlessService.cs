using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

/// <summary>
/// Hosts a persistent single-threaded LuaJIT state backed by the user's installed PoB2 lua51.dll.
/// Never modifies any file inside the PoB2 installation directory.
/// </summary>
public sealed class PoBHeadlessService : IDisposable
{
    private readonly AppConfigService _config;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _worker;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private IntPtr _L = IntPtr.Zero;
    private string? _initializedDir;
    private string? _loadedSourceKey;
    private string? _loadedSourcePath;
    private string? _loadedSourceLabel;
    public BuildSnapshot? CurrentBuild { get; private set; }
    public string? LastError { get; private set; }

    public PoBHeadlessService(AppConfigService config)
    {
        _config = config;
        _worker = new Thread(RunLoop) { IsBackground = true, Name = "PoB2-LuaJIT-Worker" };
        _worker.Start();
    }

    private void RunLoop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            work();
        }
        CloseLua();
    }

    private Task<T> RunOnLuaThread<T>(Func<T> fn)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { tcs.SetResult(fn()); }
            catch (Exception ex) { LastError = ex.Message; tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private void EnsureLuaInitialized()
    {
        var pobDir = _config.Config.PoBInstallDir;
        if (string.IsNullOrWhiteSpace(pobDir) || !File.Exists(Path.Combine(pobDir, "lua51.dll")))
            throw new InvalidOperationException("Instalação do Path of Building 2 não encontrada. Configure o caminho em Configurações.");

        if (_L != IntPtr.Zero && _initializedDir == pobDir)
            return;

        CloseLua();

        // Point OS DLL loader + cwd to PoB2 install dir so lua51.dll and sibling DLLs resolve cleanly
        NativeLua.SetDllDirectory(pobDir);
        Directory.SetCurrentDirectory(pobDir);

        var luaDir = Path.Combine(AppContext.BaseDirectory, "lua");
        if (!Directory.Exists(luaDir))
            luaDir = Path.Combine(Directory.GetCurrentDirectory(), "lua");

        var dllPath = Path.Combine(pobDir, "lua51.dll");
        NativeLua.LoadLibrary(dllPath);

        _L = NativeLua.luaL_newstate();
        if (_L == IntPtr.Zero) throw new InvalidOperationException("Falha ao iniciar lua51.dll.");
        NativeLua.luaL_openlibs(_L);

        var luaDirEsc = luaDir.Replace("\\", "/");
        ExecString($"APP_LUA_DIR = \"{luaDirEsc}\"");
        ExecFile(Path.Combine(luaDir, "pob_headless_init.lua"));
        ExecFile(Path.Combine(luaDir, "eval_engine.lua"));

        _initializedDir = pobDir;
        LastError = null;
    }

    private void ExecString(string code)
    {
        var rc = NativeLua.luaL_loadstring(_L, code);
        if (rc != 0) throw new InvalidOperationException($"Lua load error: {PopError()}");
        rc = NativeLua.lua_pcall(_L, 0, 0, 0);
        if (rc != 0) throw new InvalidOperationException($"Lua error: {PopError()}");
    }

    private void ExecFile(string filePath)
    {
        var rc = NativeLua.luaL_loadfile(_L, filePath);
        if (rc != 0) throw new InvalidOperationException($"Lua file load error ({filePath}): {PopError()}");
        rc = NativeLua.lua_pcall(_L, 0, 0, 0);
        if (rc != 0) throw new InvalidOperationException($"Lua runtime error ({filePath}): {PopError()}");
    }

    private void CallGlobal2(string fnName, string arg1, string arg2)
    {
        NativeLua.lua_getfield(_L, -10002 /* LUA_GLOBALSINDEX */, fnName);
        NativeLua.lua_pushstring(_L, arg1);
        NativeLua.lua_pushstring(_L, arg2);
        var rc = NativeLua.lua_pcall(_L, 2, 0, 0);
        if (rc != 0) throw new InvalidOperationException($"Lua {fnName} error: {PopError()}");
    }

    private string PopError()
    {
        var ptr = NativeLua.lua_tolstring(_L, -1, out var len);
        var msg = ptr == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringUTF8(ptr, (int)len) ?? "unknown error";
        NativeLua.lua_settop(_L, -2);
        return msg;
    }

    public Task<BuildSnapshot> LoadBuildAsync(string sourcePath, string sourceLabel, string? mainSkill = null, string? secSkill = null, int enemyLevel = 0, string? league = null)
        => RunOnLuaThread(() =>
        {
            // Recycle Lua state across builds so PoB2 never leaks items, skills, or passive nodes.
            var sourceKey = $"xml|{sourcePath}";
            if (_loadedSourceKey != null && _loadedSourceKey != sourceKey)
                CloseLua();

            EnsureLuaInitialized();
            var reqFile = Path.Combine(_config.TempDir, $"load_req_{Guid.NewGuid():N}.json");
            var outFile = Path.Combine(_config.TempDir, $"load_out_{Guid.NewGuid():N}.json");
            try
            {
                var req = new
                {
                    sourceType = "xml",
                    sourcePath,
                    sourceLabel,
                    mainSkillName = mainSkill ?? "",
                    secondarySkillName = secSkill ?? "",
                    enemyLevel,
                    league = league ?? ""
                };
                File.WriteAllText(reqFile, JsonSerializer.Serialize(req), new UTF8Encoding(false));
                CallGlobal2("APP_LoadBuild", reqFile, outFile);
                var snap = JsonSerializer.Deserialize<BuildSnapshot>(File.ReadAllText(outFile), JsonOpts)
                    ?? throw new InvalidOperationException("Falha ao ler snapshot da build.");
                CurrentBuild = snap;
                _loadedSourceKey = sourceKey;
                _loadedSourcePath = sourcePath;
                _loadedSourceLabel = sourceLabel;
                return snap;
            }
            finally
            {
                TryDelete(reqFile);
                TryDelete(outFile);
            }
        });

    public Task<BuildSnapshot> ReloadCurrentBuildAsync(string? mainSkill = null, string? secSkill = null, int enemyLevel = 0, string? league = null)
    {
        if (string.IsNullOrEmpty(_loadedSourcePath) || !File.Exists(_loadedSourcePath))
            throw new InvalidOperationException("Nenhuma build carregada para recalcular.");
        return LoadBuildAsync(_loadedSourcePath, _loadedSourceLabel ?? "", mainSkill, secSkill, enemyLevel, league);
    }

    public Task<List<EvaluatedCandidate>> EvaluateSlotAsync(
        string slotName,
        string categoryLabel,
        List<TradeCandidate> candidates,
        CraftOptions craft,
        double maxSlotBudgetEx,
        string preset,
        bool allowAttrRespec,
        string defenseFocus,
        CraftingMarketResponse craftingMarket,
        Dictionary<string, double> ratesInEx)
        => RunOnLuaThread(() =>
        {
            EnsureLuaInitialized();
            var reqFile = Path.Combine(_config.TempDir, $"eval_req_{Guid.NewGuid():N}.json");
            var outFile = Path.Combine(_config.TempDir, $"eval_out_{Guid.NewGuid():N}.json");
            try
            {
                var req = new
                {
                    slot = slotName,
                    categoryLabel,
                    candidates = candidates.Select(c =>
                    {
                        var priceEx = MarketCurrencyService.ConvertAmount(c.PriceAmount, c.PriceCurrency, "exalted", ratesInEx);
                        return new
                        {
                            id = c.Id,
                            itemString = c.ItemString,
                            sockets = c.Sockets,
                            priceEx = priceEx >= 0 ? priceEx : c.PriceAmount
                        };
                    }).ToList(),
                    crafting = new
                    {
                        enabled = craft.Enabled,
                        allowArtificer = craft.AllowArtificer,
                        allowRunes = craft.AllowRunes,
                        allowSoulCores = craft.AllowSoulCores,
                        allowQuality = craft.AllowQuality,
                        allowVaalSocket = craft.AllowVaalSocket,
                        maxSlotBudgetEx,
                        preset,
                        allowAttrRespec,
                        defenseFocus,
                        currencyPricesEx = craftingMarket.CurrencyPricesEx,
                        augments = craftingMarket.Augments.Select(a => new
                        {
                            name = a.Name,
                            priceEx = a.PriceEx,
                            isSoulCore = a.IsSoulCore
                        }).ToList()
                    }
                };
                File.WriteAllText(reqFile, JsonSerializer.Serialize(req), new UTF8Encoding(false));
                CallGlobal2("APP_EvaluateSlot", reqFile, outFile);
                var raw = JsonSerializer.Deserialize<List<EvalMetricDto>>(File.ReadAllText(outFile), JsonOpts) ?? [];
                var byId = candidates.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
                var merged = new List<EvaluatedCandidate>();
                foreach (var r in raw)
                {
                    if (!byId.TryGetValue(r.Id, out var c)) continue;
                    merged.Add(new EvaluatedCandidate
                    {
                        Id = c.Id, Name = c.Name, TypeLine = c.TypeLine, BaseType = c.BaseType, Rarity = c.Rarity,
                        Ilvl = c.Ilvl, Quality = c.Quality, LevelReq = c.LevelReq, PriceAmount = c.PriceAmount,
                        PriceCurrency = c.PriceCurrency, PriceStr = c.PriceStr, GoldFee = c.GoldFee, Trader = c.Trader,
                        Corrupted = c.Corrupted, Sockets = c.Sockets, PhysDmg = c.PhysDmg,
                        EleDmg = c.EleDmg, ChaosDmg = c.ChaosDmg, Aps = c.Aps, Mods = c.Mods,
                        ItemString = c.ItemString, SearchUrl = c.SearchUrl, DirectTradeUrl = c.DirectTradeUrl,
                        Slot = slotName, Usable = r.Usable, ReqIssue = r.ReqIssue,
                        MainDps = r.MainDps, MainDpsPct = r.MainDpsPct, BaseMainDpsPct = r.BaseMainDpsPct,
                        SecDps = r.SecDps, SecDpsPct = r.SecDpsPct,
                        HitDps = r.HitDps, DotDps = r.DotDps, AverageDamage = r.AverageDamage,
                        Speed = r.Speed, HitChance = r.HitChance, CritChance = r.CritChance, CritMultiplier = r.CritMultiplier,
                        Ehp = r.Ehp, EhpPct = r.EhpPct,
                        Life = r.Life, LifeDiff = r.LifeDiff, LifePct = r.LifePct,
                        Armour = r.Armour, ArmourDiff = r.ArmourDiff, ArmourPct = r.ArmourPct,
                        Evasion = r.Evasion, EvasionDiff = r.EvasionDiff, EvasionPct = r.EvasionPct,
                        EnergyShield = r.EnergyShield, EsDiff = r.EsDiff, EsPct = r.EsPct,
                        FireResDiff = r.FireResDiff, ColdResDiff = r.ColdResDiff,
                        LightResDiff = r.LightResDiff, TotalEleResDiff = r.TotalEleResDiff,
                        NewFireRes = r.NewFireRes, NewColdRes = r.NewColdRes, NewLightRes = r.NewLightRes,
                        StrDiff = r.StrDiff, DexDiff = r.DexDiff, IntDiff = r.IntDiff, AttrDeficitDelta = r.AttrDeficitDelta,
                        CraftedItemString = r.CraftedItemString,
                        CraftSummary = r.CraftSummary,
                        CraftSteps = r.CraftSteps ?? [],
                        CraftCostEx = r.CraftCostEx,
                        CraftIsRng = r.CraftIsRng
                    });
                }
                return merged;
            }
            finally
            {
                TryDelete(reqFile);
                TryDelete(outFile);
            }
        });

    public Task<List<ComboResult>> SimulateCombosAsync(List<(string Label, List<EvaluatedCandidate> Items)> combos)
        => RunOnLuaThread(() =>
        {
            EnsureLuaInitialized();
            if (combos.Count == 0) return [];
            var reqFile = Path.Combine(_config.TempDir, $"combo_req_{Guid.NewGuid():N}.json");
            var outFile = Path.Combine(_config.TempDir, $"combo_out_{Guid.NewGuid():N}.json");
            try
            {
                var req = new
                {
                    combos = combos.Select(c => new
                    {
                        label = c.Label,
                        items = c.Items.Select(i => new
                        {
                            slot = i.Slot,
                            itemString = !string.IsNullOrEmpty(i.CraftedItemString) ? i.CraftedItemString : i.ItemString,
                            priceAmount = i.PriceAmount
                        }).ToList()
                    }).ToList()
                };
                File.WriteAllText(reqFile, JsonSerializer.Serialize(req), new UTF8Encoding(false));
                CallGlobal2("APP_SimulateCombos", reqFile, outFile);
                var results = JsonSerializer.Deserialize<List<ComboResult>>(File.ReadAllText(outFile), JsonOpts) ?? [];
                for (var i = 0; i < Math.Min(results.Count, combos.Count); i++)
                    results[i].Selected = combos[i].Items;
                return results;
            }
            finally
            {
                TryDelete(reqFile);
                TryDelete(outFile);
            }
        });

    private void CloseLua()
    {
        if (_L != IntPtr.Zero)
        {
            try { NativeLua.lua_close(_L); } catch { }
            _L = IntPtr.Zero;
            _initializedDir = null;
            _loadedSourceKey = null;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _worker.Join(TimeSpan.FromSeconds(2));
        _queue.Dispose();
    }

    private class EvalMetricDto
    {
        public string Id { get; set; } = "";
        public bool Usable { get; set; }
        public string? ReqIssue { get; set; }
        public double MainDps { get; set; }
        public double MainDpsPct { get; set; }
        public double BaseMainDpsPct { get; set; }
        public double SecDps { get; set; }
        public double SecDpsPct { get; set; }
        public double HitDps { get; set; }
        public double DotDps { get; set; }
        public double AverageDamage { get; set; }
        public double Speed { get; set; }
        public double HitChance { get; set; }
        public double CritChance { get; set; }
        public double CritMultiplier { get; set; }
        public double Ehp { get; set; }
        public double EhpPct { get; set; }
        public double Life { get; set; }
        public double LifeDiff { get; set; }
        public double LifePct { get; set; }
        public double Armour { get; set; }
        public double ArmourDiff { get; set; }
        public double ArmourPct { get; set; }
        public double Evasion { get; set; }
        public double EvasionDiff { get; set; }
        public double EvasionPct { get; set; }
        public double EnergyShield { get; set; }
        public double EsDiff { get; set; }
        public double EsPct { get; set; }
        public double FireResDiff { get; set; }
        public double ColdResDiff { get; set; }
        public double LightResDiff { get; set; }
        public double TotalEleResDiff { get; set; }
        public double NewFireRes { get; set; }
        public double NewColdRes { get; set; }
        public double NewLightRes { get; set; }
        public double StrDiff { get; set; }
        public double DexDiff { get; set; }
        public double IntDiff { get; set; }
        public double AttrDeficitDelta { get; set; }
        public string? CraftedItemString { get; set; }
        public string? CraftSummary { get; set; }
        public List<CraftStep>? CraftSteps { get; set; }
        public double CraftCostEx { get; set; }
        public bool CraftIsRng { get; set; }
    }

    private static class NativeLua
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetDllDirectory(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr luaL_newstate();

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void luaL_openlibs(IntPtr L);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int luaL_loadfile(IntPtr L, string filename);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int luaL_loadstring(IntPtr L, string s);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int lua_pcall(IntPtr L, int nargs, int nresults, int errfunc);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern void lua_getfield(IntPtr L, int idx, string k);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern void lua_pushstring(IntPtr L, string s);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr lua_tolstring(IntPtr L, int index, out UIntPtr len);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void lua_settop(IntPtr L, int index);

        [DllImport("lua51.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void lua_close(IntPtr L);
    }
}
