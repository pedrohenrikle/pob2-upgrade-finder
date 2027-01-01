using System.Text.Json.Serialization;

namespace PoB2UpgradeFinder.Models;

public class AppConfig
{
    public string PoBInstallDir { get; set; } = "";
    public string PoBDocumentsDir { get; set; } = "";
    public int CacheMinutes { get; set; } = 20;
    public int Port { get; set; } = 5080;
    public bool OpenBrowser { get; set; } = true;
}

public class SkillGroupSummary
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public bool FromItem { get; set; }
    public bool IsFullDps { get; set; }
}

public class FullDpsSkillSummary
{
    public string Name { get; set; } = "";
    public double Dps { get; set; }
    public int Count { get; set; } = 1;
    public string SkillPart { get; set; } = "";
    public string Source { get; set; } = "";
}

public class BuildMetrics
{
    public double CombinedDPS { get; set; }
    public double TotalDPS { get; set; }
    public double AverageHit { get; set; }
    public double AverageDamage { get; set; }
    public double CritChance { get; set; }
    public double PreEffectiveCritChance { get; set; }
    public double CritMultiplier { get; set; }
    public double TotalDotDPS { get; set; }
    public double IgniteDPS { get; set; }
    public double BleedDPS { get; set; }
    public double PoisonDPS { get; set; }
    public double ImpaleDPS { get; set; }
    public double CullingDPS { get; set; }
    public double FullDPS { get; set; }
    public double FullDotDPS { get; set; }
    public double EffectiveDPS { get; set; }
    public double HitChance { get; set; }
    public double Speed { get; set; }
    public double TotalEHP { get; set; }
    public double Life { get; set; }
    public double EnergyShield { get; set; }
    public double Evasion { get; set; }
    public double Armour { get; set; }
    public double FireResist { get; set; }
    public double ColdResist { get; set; }
    public double LightningResist { get; set; }
    public double ChaosResist { get; set; }
    public double Str { get; set; }
    public double ReqStr { get; set; }
    public double Dex { get; set; }
    public double ReqDex { get; set; }
    public double Int { get; set; }
    public double ReqInt { get; set; }
    public double Spirit { get; set; }
}

public class CalcConfigSummary
{
    public int EnemyLevel { get; set; }
    public double EnemyFireResist { get; set; }
    public double EnemyColdResist { get; set; }
    public double EnemyLightningResist { get; set; }
    public double EnemyChaosResist { get; set; }
    public double EnemyEvasion { get; set; }
    public double EnemyArmour { get; set; }
    public string EnemyIsBoss { get; set; } = "None";
    public double ResistancePenalty { get; set; }
}

public class EquippedItemSummary
{
    public string Slot { get; set; } = "";
    public string Name { get; set; } = "";
    public string BaseName { get; set; } = "";
    public int ItemLevel { get; set; }
    public string ItemType { get; set; } = "";
    public string TradeCategory { get; set; } = "";
    public string CategoryLabel { get; set; } = "";
    public string SlotGroup { get; set; } = "gear";
    public int WeaponSet { get; set; }
    public bool IsEmpty { get; set; }
}

public class AttributeItemSource
{
    public string Slot { get; set; } = "";
    public string ItemName { get; set; } = "";
    public double Value { get; set; }
}

public class AttributeBreakdown
{
    public double Total { get; set; }
    public double Required { get; set; }
    public double BaseAndTree { get; set; }
    public double FromItems { get; set; }
    public List<AttributeItemSource> Items { get; set; } = [];
}

public class AttributesBreakdown
{
    public AttributeBreakdown Str { get; set; } = new();
    public AttributeBreakdown Dex { get; set; } = new();
    public AttributeBreakdown Int { get; set; } = new();
}

public class BuildSnapshot
{
    public string SourceType { get; set; } = "";
    public string SourceLabel { get; set; } = "";
    public string CharacterName { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string League { get; set; } = "Conquerors of Wraeclast";
    public int Level { get; set; }
    public int EnemyLevel { get; set; }
    public int AllocatedNodes { get; set; }
    public string Archetype { get; set; } = "attack";
    public string MainSkillName { get; set; } = "";
    public string SecondarySkillName { get; set; } = "";
    public bool UseFullDps { get; set; }
    public List<FullDpsSkillSummary> FullDpsSkills { get; set; } = [];
    public List<SkillGroupSummary> SkillGroups { get; set; } = [];
    public BuildMetrics Main { get; set; } = new();
    public BuildMetrics Secondary { get; set; } = new();
    public CalcConfigSummary CalcConfig { get; set; } = new();
    public AttributesBreakdown Attributes { get; set; } = new();
    public List<EquippedItemSummary> Gear { get; set; } = [];
}

public class TradeCandidate
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string TypeLine { get; set; } = "";
    public string BaseType { get; set; } = "";
    public string Rarity { get; set; } = "RARE";
    public int Ilvl { get; set; }
    public int Quality { get; set; }
    public int? LevelReq { get; set; }
    public double PriceAmount { get; set; }
    public string PriceCurrency { get; set; } = "exalted";
    public string PriceStr { get; set; } = "";
    public long GoldFee { get; set; }
    public string Trader { get; set; } = "";
    public bool Corrupted { get; set; }
    public int Sockets { get; set; }
    public string? PhysDmg { get; set; }
    public string? EleDmg { get; set; }
    public string? ChaosDmg { get; set; }
    public string? Aps { get; set; }
    public List<string> Mods { get; set; } = [];
    public string ItemString { get; set; } = "";
    public string SearchUrl { get; set; } = "";
    public string? DirectTradeUrl { get; set; }
}

public class MarketCurrencyOption
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string ShortLabel { get; set; } = "";
    public string? Image { get; set; }
    public bool IsRelative { get; set; }
    public double? RateInExalted { get; set; }
}

public class MarketCurrenciesResponse
{
    public string League { get; set; } = "";
    public bool RatesLive { get; set; }
    public List<MarketCurrencyOption> Currencies { get; set; } = [];
    public Dictionary<string, double> RatesInExalted { get; set; } = [];
}

public class EvaluatedCandidate : TradeCandidate
{
    public string Slot { get; set; } = "";
    public bool Usable { get; set; }
    public string? ReqIssue { get; set; }
    public double MainDps { get; set; }
    public double MainDpsPct { get; set; }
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
    public double NormalizedCost { get; set; }
    public double CraftCostEx { get; set; }
    public double CraftCostNormalized { get; set; }
    public double TotalCostNormalized { get; set; }
    public string? CraftedItemString { get; set; }
    public string? CraftSummary { get; set; }
    public List<CraftStep> CraftSteps { get; set; } = [];
    public bool CraftIsRng { get; set; }
    public double BaseMainDpsPct { get; set; }
    public double UtilityScore { get; set; }
    public string BudgetCurrencyLabel { get; set; } = "ex eq.";
    public double Score { get; set; }
    public string? AvailabilityStatus { get; set; }
    public string? DirectUrl { get; set; }
}

public class CraftOptions
{
    public bool Enabled { get; set; } = true;
    public bool AllowArtificer { get; set; } = true;
    public bool AllowRunes { get; set; } = true;
    public bool AllowSoulCores { get; set; } = true;
    public bool AllowQuality { get; set; } = true;
    public bool AllowVaalSocket { get; set; } = false;
}

public class AugmentMarketPrice
{
    public string Name { get; set; } = "";
    public double PriceEx { get; set; }
    public bool IsSoulCore { get; set; }
}

public class CraftingMarketResponse
{
    public string League { get; set; } = "";
    public bool Live { get; set; }
    public Dictionary<string, double> CurrencyPricesEx { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<AugmentMarketPrice> Augments { get; set; } = [];
}

public class CraftStep
{
    public string Item { get; set; } = "";
    public int Count { get; set; }
    public double UnitPriceEx { get; set; }
    public double TotalPriceEx { get; set; }
}

public class SlotEvaluationResult
{
    public string Slot { get; set; } = "";
    public string TradeKey { get; set; } = "";
    public string TradeCategory { get; set; } = "";
    public string CategoryLabel { get; set; } = "";
    public string TradeUrl { get; set; } = "";
    public int TotalListings { get; set; }
    public bool FromCache { get; set; }
    public List<EvaluatedCandidate> Items { get; set; } = [];
}

public class ComboResult
{
    public string Label { get; set; } = "";
    public double TotalCostNormalized { get; set; }
    public double CraftCostNormalized { get; set; }
    public long TotalGoldFee { get; set; }
    public string BudgetCurrencyId { get; set; } = "";
    public string BudgetCurrencyLabel { get; set; } = "ex eq.";
    public string CostBreakdown { get; set; } = "";
    public string CraftBreakdown { get; set; } = "";
    public bool HasRngCraft { get; set; }
    public bool Usable { get; set; }
    public List<EvaluatedCandidate> Selected { get; set; } = [];
    public BuildMetrics Main { get; set; } = new();
    public BuildMetrics Secondary { get; set; } = new();
    public double MainDpsPct { get; set; }
    public double SecDpsPct { get; set; }
    public double EhpPct { get; set; }
    public double LifeDiff { get; set; }
    public double LifePct { get; set; }
    public double FireResDiff { get; set; }
    public double ColdResDiff { get; set; }
    public double LightResDiff { get; set; }
}

public class MarketStatEntry
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string Type { get; set; } = "";
}

public class StatPresetOption
{
    public string Label { get; set; } = "";
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public double DefaultMin { get; set; } = 1;
    public string DefaultTarget { get; set; } = "ALL";
}

public class CustomStatFilter
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public double? Min { get; set; }
    public double? Max { get; set; }
    public string TargetSlot { get; set; } = "ALL"; // "ALL", single slot, or comma-separated slots
}

public class SearchAndEvaluateRequest
{
    public string League { get; set; } = "Conquerors of Wraeclast";
    public int MaxLevelReq { get; set; } = 33;
    public string PriceCurrency { get; set; } = "";
    public double MaxPricePerSlot { get; set; } = 2;
    public double TotalBudget { get; set; } = 7;
    public string Status { get; set; } = "securable";
    public string Preset { get; set; } = "balanced";
    public string DefenseFocus { get; set; } = "";
    public List<string> Slots { get; set; } = ["Weapon 1", "Weapon 2", "Weapon 1 Swap", "Weapon 2 Swap", "Helmet", "Body Armour", "Gloves", "Boots", "Amulet", "Ring 1", "Ring 2", "Belt"];
    public List<CustomStatFilter> CustomStats { get; set; } = [];
    public bool ForceRefresh { get; set; } = false;
    public bool OnlyCache { get; set; } = false;
    public bool AllowAttrRespec { get; set; } = false;
    public CraftOptions? Craft { get; set; }
}

public class SearchAndEvaluateResponse
{
    public BuildSnapshot? Build { get; set; }
    public string BudgetCurrencyId { get; set; } = "";
    public string BudgetCurrencyLabel { get; set; } = "ex eq.";
    public bool RatesLive { get; set; }
    public bool UsedCompanion { get; set; }
    public string DefenseFocus { get; set; } = "";
    public List<SlotEvaluationResult> Slots { get; set; } = [];
    public List<ComboResult> Combos { get; set; } = [];
    public DateTimeOffset EvaluatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<string> Warnings { get; set; } = [];
}

public class VerifyListingRequest
{
    public string League { get; set; } = "Conquerors of Wraeclast";
    public string ListingId { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string BaseType { get; set; } = "";
    public string TypeLine { get; set; } = "";
    public string Rarity { get; set; } = "";
    public int Ilvl { get; set; } = 0;
    public int Quality { get; set; } = 0;
    public int Sockets { get; set; } = 0;
    public bool Corrupted { get; set; } = false;
    public string Category { get; set; } = "";
    public string Trader { get; set; } = "";
    public string PriceCurrency { get; set; } = "";
    public double ExactPrice { get; set; } = 0;
    public double MaxPrice { get; set; } = 2;
    public string Status { get; set; } = "securable";
}

public class VerifyListingResponse
{
    public string ListingId { get; set; } = "";
    public string Status { get; set; } = "";
    public int TotalMatches { get; set; }
    public int ResultCount { get; set; }
    public string? DirectUrl { get; set; }
    public string? Error { get; set; }
}

public class CompanionStatus
{
    public bool Connected { get; set; }
    public bool LoggedIn { get; set; }
    public string Browser { get; set; } = "";
    public string Version { get; set; } = "";
    public int RequestsHandled { get; set; }
    public string ExtensionDir { get; set; } = "";
    public DateTimeOffset? ConnectedAt { get; set; }
}

public class RateLimitStatus
{
    public bool IsRateLimited { get; set; }
    public bool IsSoftLimited { get; set; }
    public int WaitSeconds { get; set; }
    public int SearchUsed5m { get; set; }
    public int SearchSafeCap5m { get; set; }
    public int SearchHardCap5m { get; set; }
    public string Summary { get; set; } = "Pronto";
}

public class UpdateCheckResponse
{
    public string CurrentVersion { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public bool UpdateAvailable { get; set; }
    public bool CanSelfUpdate { get; set; }
    public string Repo { get; set; } = "";
    public string ReleaseUrl { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public long AssetSize { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? Error { get; set; }
}
