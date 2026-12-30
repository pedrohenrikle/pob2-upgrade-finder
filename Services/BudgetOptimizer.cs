using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public static class BudgetOptimizer
{
    public static double ComputeUtilityScore(EvaluatedCandidate c, string slot)
    {
        var isFlask = slot is "Flask 1" or "Flask 2";
        var isCharm = slot.StartsWith("Charm ", StringComparison.OrdinalIgnoreCase);
        if (!isFlask && !isCharm) return 0;

        double score = Math.Min(c.Quality, 20) * 0.15;
        foreach (var mod in c.Mods)
        {
            var m = mod.ToLowerInvariant();
            if (m.Contains("instant recovery")) score += 6.0;
            else if (m.Contains("increased amount recovered") || m.Contains("more recovery")) score += 4.0;
            if (m.Contains("reduced charges used") || m.Contains("increased charges gained") || m.Contains("gains ") && m.Contains("charge")) score += 4.5;
            if (m.Contains("increased maximum charges")) score += 2.5;
            if (m.Contains("increased duration")) score += 3.0;
            if (m.Contains("immunity") || m.Contains("removes") || m.Contains("immune to")) score += 5.0;
            if (m.Contains("bleed") || m.Contains("freeze") || m.Contains("frozen") || m.Contains("stun") || m.Contains("ignite") || m.Contains("poison") || m.Contains("shock") || m.Contains("curse"))
                score += 2.0;
            if (m.Contains("increased rarity")) score += 3.5;
        }
        if (c.Rarity == "UNIQUE") score += 2.0;
        return Math.Round(score, 2);
    }

    public static double DefenseFocusBonus(EvaluatedCandidate c, string preset, string defenseFocus)
    {
        if (string.IsNullOrEmpty(defenseFocus)) return 0;
        static double Sig(double pctVal, double diffVal) =>
            Math.Abs(pctVal) > 1e-6 ? Math.Clamp(pctVal, -80, 120) : Math.Clamp(diffVal / 8.0, -40, 80);

        var w = preset == "tank" ? 0.85 : (preset == "dps" ? 0.20 : 0.55);
        return defenseFocus switch
        {
            "armour" => Sig(c.ArmourPct, c.ArmourDiff) * w,
            "evasion" => Sig(c.EvasionPct, c.EvasionDiff) * w,
            "es" => Sig(c.EsPct, c.EsDiff) * w,
            "ar_ev" => ((Sig(c.ArmourPct, c.ArmourDiff) + Sig(c.EvasionPct, c.EvasionDiff)) * 0.5) * w,
            "ev_es" => ((Sig(c.EvasionPct, c.EvasionDiff) + Sig(c.EsPct, c.EsDiff)) * 0.5) * w,
            "ar_es" => ((Sig(c.ArmourPct, c.ArmourDiff) + Sig(c.EsPct, c.EsDiff)) * 0.5) * w,
            _ => 0
        };
    }

    public static double ScoreCandidate(EvaluatedCandidate c, string slot, string preset, string categoryLabel = "", bool allowAttrRespec = false, string defenseFocus = "")
    {
        var (wDps, wSec, wEhp, wLife, wRes) = GetWeights(slot, preset, categoryLabel);
        if (defenseFocus == "es" && preset != "dps")
            wLife *= 0.35;

        var coreScore = c.MainDpsPct * wDps
            + c.SecDpsPct * wSec
            + c.EhpPct * wEhp
            + c.LifePct * wLife
            + c.TotalEleResDiff * wRes
            + DefenseFocusBonus(c, preset, defenseFocus)
            + c.UtilityScore;

        if (allowAttrRespec)
            return coreScore;

        var usabilityBonus = c.Usable ? 500 : 0;
        var attrAdjust = c.AttrDeficitDelta > 0
            ? -c.AttrDeficitDelta * 3.0
            : c.AttrDeficitDelta < 0
                ? (-c.AttrDeficitDelta) * (preset == "dps" ? 0.6 : 1.2)
                : 0;

        return usabilityBonus + coreScore + attrAdjust;
    }

    private static (double dps, double sec, double ehp, double life, double res) GetWeights(string slot, string preset, string categoryLabel)
    {
        if (preset == "dps") return (2.5, 1.5, 0.25, 0.15, 0.15);
        if (preset == "tank") return (0.4, 0.2, 1.8, 1.2, 0.8);
        if (preset == "resists") return (0.5, 0.2, 1.0, 0.6, 1.8);

        // Shield / Buckler are defensive offhands
        if (categoryLabel is "Shield" or "Buckler")
            return (0.4, 0.2, 1.3, 0.9, 1.0);

        // balanced
        if (slot is "Weapon 1" or "Weapon 2" or "Weapon 1 Swap" or "Weapon 2 Swap") return (1.6, 1.3, 0.25, 0.1, 0.15);
        if (slot is "Gloves" or "Amulet" or "Ring 1" or "Ring 2") return (1.2, 0.6, 0.9, 0.5, 0.65);
        return (0.5, 0.2, 1.2, 0.8, 0.9);
    }

    /// <summary>
    /// Selects top multi-slot combos within totalBudgetEx using beam search over per-slot candidates.
    /// Avoids duplicate item IDs across Ring 1 / Ring 2 and respects allowAttrRespec.
    /// </summary>
    public static List<(string Label, List<EvaluatedCandidate> Items)> BuildBudgetCombos(
        List<SlotEvaluationResult> slotResults,
        double totalBudgetEx,
        string primaryPreset,
        bool allowAttrRespec = false,
        string defenseFocus = "")
    {
        var combos = new List<(string, List<EvaluatedCandidate>)>();
        if (allowAttrRespec)
        {
            var mainCombo = Solve(slotResults, totalBudgetEx, primaryPreset, onlyUsable: false, allowAttrRespec: true, defenseFocus: defenseFocus);
            if (mainCombo.Count > 0)
                combos.Add(($"Melhor Combo ({PresetLabel(primaryPreset)})", mainCombo));

            if (primaryPreset != "dps")
            {
                var dpsCombo = Solve(slotResults, totalBudgetEx, "dps", onlyUsable: false, allowAttrRespec: true, defenseFocus: defenseFocus);
                if (dpsCombo.Count > 0 && !combos.Any(c => SameSet(c.Item2, dpsCombo)))
                    combos.Add(("Alternativa Dano Máximo", dpsCombo));
            }

            if (primaryPreset != "resists")
            {
                var resCombo = Solve(slotResults, totalBudgetEx, "resists", onlyUsable: false, allowAttrRespec: true, defenseFocus: defenseFocus);
                if (resCombo.Count > 0 && !combos.Any(c => SameSet(c.Item2, resCombo)))
                    combos.Add(("Alternativa Resistências / EHP", resCombo));
            }

            return combos;
        }

        var usableMain = Solve(slotResults, totalBudgetEx, primaryPreset, onlyUsable: true, allowAttrRespec: false, defenseFocus: defenseFocus);
        var freeMain = Solve(slotResults, totalBudgetEx, primaryPreset, onlyUsable: false, allowAttrRespec: false, defenseFocus: defenseFocus);

        if (usableMain.Count > 0)
            combos.Add(($"Melhor Combo ({PresetLabel(primaryPreset)})", usableMain));
        else if (freeMain.Count > 0)
            combos.Add(($"Melhor Combo ({PresetLabel(primaryPreset)})", freeMain));

        if (usableMain.Count > 0 && freeMain.Count > 0 && !SameSet(usableMain, freeMain) && freeMain.Any(i => !i.Usable))
            combos.Add(("Alternativa (checar atributos)", freeMain));

        if (primaryPreset != "dps")
        {
            var dpsCombo = Solve(slotResults, totalBudgetEx, "dps", onlyUsable: true, allowAttrRespec: false, defenseFocus: defenseFocus);
            if (dpsCombo.Count == 0) dpsCombo = Solve(slotResults, totalBudgetEx, "dps", onlyUsable: false, allowAttrRespec: false, defenseFocus: defenseFocus);
            if (dpsCombo.Count > 0 && !combos.Any(c => SameSet(c.Item2, dpsCombo)))
                combos.Add(("Alternativa Dano Máximo", dpsCombo));
        }

        if (primaryPreset != "resists")
        {
            var resCombo = Solve(slotResults, totalBudgetEx, "resists", onlyUsable: true, allowAttrRespec: false, defenseFocus: defenseFocus);
            if (resCombo.Count == 0) resCombo = Solve(slotResults, totalBudgetEx, "resists", onlyUsable: false, allowAttrRespec: false, defenseFocus: defenseFocus);
            if (resCombo.Count > 0 && !combos.Any(c => SameSet(c.Item2, resCombo)))
                combos.Add(("Alternativa Resistências / EHP", resCombo));
        }

        return combos;
    }

    private static List<EvaluatedCandidate> Solve(List<SlotEvaluationResult> slotResults, double budget, string preset, bool onlyUsable = false, bool allowAttrRespec = false, string defenseFocus = "")
    {
        // Keep a small beam of partial states: (spent, score, usedIds, picked)
        var beam = new List<(double Spent, double Score, HashSet<string> Used, List<EvaluatedCandidate> Picks)>
        {
            (0, 0, new HashSet<string>(), new List<EvaluatedCandidate>())
        };
        const int beamWidth = 50;

        foreach (var sr in slotResults)
        {
            double RawGain(EvaluatedCandidate i) =>
                ScoreCandidate(i, sr.Slot, preset, sr.CategoryLabel, allowAttrRespec, defenseFocus) - (!allowAttrRespec && i.Usable ? 500 : 0);

            double EffectiveCost(EvaluatedCandidate i) =>
                i.TotalCostNormalized > 0 ? i.TotalCostNormalized : i.NormalizedCost;

            var eligible = sr.Items
                .Where(i => EffectiveCost(i) > 0 && (allowAttrRespec || !onlyUsable || i.Usable) && RawGain(i) > 0.5)
                .ToList();

            if (eligible.Count == 0) continue;

            var byScore = eligible
                .OrderByDescending(i => RawGain(i) - (allowAttrRespec || i.Usable ? 0 : 15))
                .Take(3);

            var byValue = eligible
                .Where(i => allowAttrRespec || i.Usable)
                .OrderByDescending(i => RawGain(i) / Math.Max(0.25, EffectiveCost(i)))
                .Take(2);

            var options = byScore
                .Concat(byValue)
                .DistinctBy(i => i.Id)
                .Take(5)
                .ToList();

            if (options.Count == 0) continue;

            var next = new List<(double Spent, double Score, HashSet<string> Used, List<EvaluatedCandidate> Picks)>(beam);
            foreach (var state in beam)
            {
                foreach (var opt in options)
                {
                    var cost = EffectiveCost(opt);
                    if (cost <= 0) continue;
                    if (state.Spent + cost > budget + 0.001) continue;
                    if (state.Used.Contains(opt.Id)) continue;

                    var effScore = state.Score + RawGain(opt) - (allowAttrRespec || opt.Usable ? 0 : 15);

                    var used = new HashSet<string>(state.Used) { opt.Id };
                    var picks = new List<EvaluatedCandidate>(state.Picks) { opt };
                    next.Add((state.Spent + cost, effScore, used, picks));
                }
            }

            beam = next
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Spent)
                .Take(beamWidth)
                .ToList();
        }

        return beam.FirstOrDefault().Picks ?? [];
    }

    public static string FormatCostBreakdown(IEnumerable<EvaluatedCandidate> items)
    {
        var grouped = items
            .Where(i => i.PriceAmount > 0)
            .GroupBy(i => string.IsNullOrWhiteSpace(i.PriceCurrency) ? "exalted" : i.PriceCurrency, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(x => x.NormalizedCost))
            .Select(g =>
            {
                var sum = g.Sum(x => x.PriceAmount);
                var fmt = Math.Abs(sum - Math.Round(sum)) < 0.01 ? $"{Math.Round(sum):0}" : $"{sum:0.##}";
                return $"{fmt} {MarketCurrencyService.GetShortLabel(g.Key)}";
            })
            .ToList();
        return grouped.Count > 0 ? string.Join(" + ", grouped) : "0";
    }

    public static string FormatCraftBreakdown(IEnumerable<EvaluatedCandidate> items)
    {
        var grouped = items
            .SelectMany(i => i.CraftSteps ?? [])
            .Where(s => s.Count > 0 && !string.IsNullOrWhiteSpace(s.Item))
            .GroupBy(s => s.Item, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(x => x.TotalPriceEx))
            .Select(g => $"{g.Sum(x => x.Count)}x {g.Key}")
            .ToList();
        return string.Join(" + ", grouped);
    }

    private static bool SameSet(List<EvaluatedCandidate> a, List<EvaluatedCandidate> b)
    {
        if (a.Count != b.Count) return false;
        var sa = a.Select(x => $"{x.Slot}:{x.Id}").OrderBy(x => x);
        var sb = b.Select(x => $"{x.Slot}:{x.Id}").OrderBy(x => x);
        return sa.SequenceEqual(sb);
    }

    private static string PresetLabel(string p) => p switch
    {
        "dps" => "Dano",
        "tank" => "Sobrevivência",
        "resists" => "Resistências",
        _ => "Equilibrado"
    };
}
