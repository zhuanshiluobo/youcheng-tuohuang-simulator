using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Contracts;
using YC.Domain.Rules;
using YC.Domain.Scoring;
using YC.Domain.State;

namespace YC.AI.Valuation
{
    [Serializable]
    public sealed class ResourceUseOpportunity
    {
        public string OpportunityId = string.Empty;
        public string SourceId = string.Empty;
        public AssetDelta FixedCost = new AssetDelta();
        public int FlexibleTotalAmount;
        public List<AssetValueKind> FlexibleAllowedKinds = new List<AssetValueKind>();
        public int MaxUses = 1;
        public string RequiredMarkerKey = string.Empty;
        public int RequiredMarkerPerUse;
        public AssetDelta OutputDelta = new AssetDelta();
        public double ExtraNonResourceOutputValue;
        public bool IsCleanupOrQuick;
        public string WindowTag = string.Empty;
    }

    [Serializable]
    public sealed class OpportunityUsageChoice
    {
        public string OpportunityId = string.Empty;
        public int Uses;
        public AssetDelta TotalPaid = new AssetDelta();
        public double DirectOutputValue;
    }

    [Serializable]
    public sealed class ResourceConstraintSolveResult
    {
        public double BaselineResidualValue;
        public double TotalOptimalValue;
        public double OpportunityGain => TotalOptimalValue - BaselineResidualValue;
        public bool IsExact = true;
        public int ExploredStates;
        public List<OpportunityUsageChoice> ChosenUsages = new List<OpportunityUsageChoice>();
        public ResourceSet RemainingResources = new ResourceSet();
    }

    /// <summary>
    /// 通用资源与机会争用约束求解器：
    /// 统一处理固定费 + 合计费（如 1 碎 + 岩/铁合计 3）、一次性标记、次数上限与多出口互斥争用；
    /// 小集合做带记忆化精确搜索，超大集合回退有序有界搜索并标记近似。
    /// </summary>
    public static class ResourceConstraintSolver
    {
        private const int DefaultMaxExploredStates = 4096;

        public static ResourceConstraintSolveResult Solve(
            ResourceSet currentInventory,
            IReadOnlyList<ResourceUseOpportunity> opportunities,
            Func<ResourceSet, double> residualValueFn,
            double scoreUnitValue = 12.0,
            IReadOnlyDictionary<string, int> oneShotMarkerCounts = null,
            int maxStates = DefaultMaxExploredStates)
        {
            var startInv = CloneResources(currentInventory);
            double baseline = residualValueFn != null
                ? residualValueFn(startInv)
                : FinalScoringService.CalculateResourceScore(startInv) * scoreUnitValue;

            var result = new ResourceConstraintSolveResult
            {
                BaselineResidualValue = baseline,
                TotalOptimalValue = baseline,
                RemainingResources = CloneResources(startInv),
                IsExact = true
            };

            if (opportunities == null || opportunities.Count == 0)
                return result;

            var activeOpps = opportunities
                .Where(o => o != null && o.MaxUses > 0)
                .OrderBy(o => o.OpportunityId, StringComparer.Ordinal)
                .ToList();
            if (activeOpps.Count == 0)
                return result;

            var markerKeys = activeOpps
                .Where(o => !string.IsNullOrEmpty(o.RequiredMarkerKey) && o.RequiredMarkerPerUse > 0)
                .Select(o => o.RequiredMarkerKey)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            var markerArray = new int[markerKeys.Count];
            var markerIdxMap = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < markerKeys.Count; i++)
            {
                markerIdxMap[markerKeys[i]] = i;
                markerArray[i] = oneShotMarkerCounts != null && oneShotMarkerCounts.TryGetValue(markerKeys[i], out int cnt)
                    ? Math.Max(0, cnt)
                    : 0;
            }

            double bestTotal = baseline;
            var bestChoices = new List<OpportunityUsageChoice>();
            var bestRem = CloneResources(startInv);
            int explored = 0;
            bool truncated = false;
            var memo = new Dictionary<string, double>(StringComparer.Ordinal);

            double EvalResidual(int o, int s, int ir, int p, int g)
            {
                var r = new ResourceSet { Originium = o, OriginiumShard = s, Iron = ir, PureOriginium = p, GoldVoucher = g };
                return residualValueFn != null
                    ? residualValueFn(r)
                    : FinalScoringService.CalculateResourceScore(r) * scoreUnitValue;
            }

            void Search(
                int idx,
                int orig,
                int shard,
                int iron,
                int pure,
                int gold,
                int[] markers,
                double accOutputVal,
                List<OpportunityUsageChoice> currentChoices)
            {
                if (explored >= maxStates)
                {
                    truncated = true;
                    return;
                }
                explored++;

                if (idx >= activeOpps.Count)
                {
                    double total = accOutputVal + EvalResidual(orig, shard, iron, pure, gold);
                    if (total > bestTotal + 1e-9)
                    {
                        bestTotal = total;
                        bestChoices = currentChoices.Select(c => new OpportunityUsageChoice
                        {
                            OpportunityId = c.OpportunityId,
                            Uses = c.Uses,
                            TotalPaid = new AssetDelta
                            {
                                Originium = c.TotalPaid.Originium,
                                OriginiumShard = c.TotalPaid.OriginiumShard,
                                Iron = c.TotalPaid.Iron,
                                PureOriginium = c.TotalPaid.PureOriginium,
                                GoldVoucher = c.TotalPaid.GoldVoucher
                            },
                            DirectOutputValue = c.DirectOutputValue
                        }).ToList();
                        bestRem = new ResourceSet { Originium = orig, OriginiumShard = shard, Iron = iron, PureOriginium = pure, GoldVoucher = gold };
                    }
                    return;
                }

                string stateKey = BuildMemoKey(idx, orig, shard, iron, pure, gold, markers);
                if (memo.TryGetValue(stateKey, out double prevBestAcc) && accOutputVal <= prevBestAcc + 1e-9)
                {
                    return;
                }
                memo[stateKey] = accOutputVal;

                // 分支 0：不使用当前机会
                Search(idx + 1, orig, shard, iron, pure, gold, markers, accOutputVal, currentChoices);

                // 分支 1..MaxUses：枚举每次合法支付组合（包含固定费 + 合计费单色及所有混合组合）
                var opp = activeOpps[idx];
                int markerIdx = !string.IsNullOrEmpty(opp.RequiredMarkerKey) && opp.RequiredMarkerPerUse > 0
                    ? markerIdxMap[opp.RequiredMarkerKey]
                    : -1;

                int fixO = Math.Max(0, opp.FixedCost?.Originium ?? 0);
                int fixS = Math.Max(0, opp.FixedCost?.OriginiumShard ?? 0);
                int fixI = Math.Max(0, opp.FixedCost?.Iron ?? 0);
                int fixP = Math.Max(0, opp.FixedCost?.PureOriginium ?? 0);
                int fixG = Math.Max(0, opp.FixedCost?.GoldVoucher ?? 0);

                var singleUseFlexCombos = EnumerateFlexiblePaymentCombos(opp.FlexibleTotalAmount, opp.FlexibleAllowedKinds);
                double singleDirectVal = (opp.OutputDelta?.Score ?? 0) * scoreUnitValue + opp.ExtraNonResourceOutputValue;
                int outO = Math.Max(0, opp.OutputDelta?.Originium ?? 0);
                int outS = Math.Max(0, opp.OutputDelta?.OriginiumShard ?? 0);
                int outI = Math.Max(0, opp.OutputDelta?.Iron ?? 0);
                int outP = Math.Max(0, opp.OutputDelta?.PureOriginium ?? 0);
                int outG = Math.Max(0, opp.OutputDelta?.GoldVoucher ?? 0);

                // 递归展开 uses = 1..MaxUses（支持同一机会每次选择不同合计支付方案）
                void ExpandUses(
                    int usedCount,
                    int curO, int curS, int curI, int curP, int curG,
                    int paidO, int paidS, int paidI, int paidP, int paidG)
                {
                    if (usedCount >= opp.MaxUses || explored >= maxStates) return;
                    if (markerIdx >= 0 && markers[markerIdx] < opp.RequiredMarkerPerUse) return;
                    if (curO < fixO || curS < fixS || curI < fixI || curP < fixP || curG < fixG) return;

                    int remO = curO - fixO;
                    int remS = curS - fixS;
                    int remI = curI - fixI;
                    int remP = curP - fixP;
                    int remG = curG - fixG;

                    for (int c = 0; c < singleUseFlexCombos.Count; c++)
                    {
                        var flex = singleUseFlexCombos[c];
                        if (remO < flex.Originium || remS < flex.OriginiumShard || remI < flex.Iron ||
                            remP < flex.PureOriginium || remG < flex.GoldVoucher)
                        {
                            continue;
                        }

                        int nextO = remO - flex.Originium + outO;
                        int nextS = remS - flex.OriginiumShard + outS;
                        int nextI = remI - flex.Iron + outI;
                        int nextP = remP - flex.PureOriginium + outP;
                        int nextG = remG - flex.GoldVoucher + outG;

                        int totPaidO = paidO + fixO + flex.Originium;
                        int totPaidS = paidS + fixS + flex.OriginiumShard;
                        int totPaidI = paidI + fixI + flex.Iron;
                        int totPaidP = paidP + fixP + flex.PureOriginium;
                        int totPaidG = paidG + fixG + flex.GoldVoucher;

                        if (markerIdx >= 0) markers[markerIdx] -= opp.RequiredMarkerPerUse;
                        int nextUses = usedCount + 1;
                        var choice = new OpportunityUsageChoice
                        {
                            OpportunityId = opp.OpportunityId,
                            Uses = nextUses,
                            TotalPaid = new AssetDelta
                            {
                                Originium = totPaidO,
                                OriginiumShard = totPaidS,
                                Iron = totPaidI,
                                PureOriginium = totPaidP,
                                GoldVoucher = totPaidG
                            },
                            DirectOutputValue = nextUses * singleDirectVal
                        };
                        currentChoices.Add(choice);
                        Search(idx + 1, nextO, nextS, nextI, nextP, nextG, markers, accOutputVal + choice.DirectOutputValue, currentChoices);
                        currentChoices.RemoveAt(currentChoices.Count - 1);

                        if (nextUses < opp.MaxUses)
                        {
                            ExpandUses(nextUses, nextO, nextS, nextI, nextP, nextG, totPaidO, totPaidS, totPaidI, totPaidP, totPaidG);
                        }
                        if (markerIdx >= 0) markers[markerIdx] += opp.RequiredMarkerPerUse;
                    }
                }

                ExpandUses(0, orig, shard, iron, pure, gold, 0, 0, 0, 0, 0);
            }

            Search(0, startInv.Originium, startInv.OriginiumShard, startInv.Iron, startInv.PureOriginium, startInv.GoldVoucher,
                markerArray, 0.0, new List<OpportunityUsageChoice>());

            result.TotalOptimalValue = bestTotal;
            result.ChosenUsages = bestChoices;
            result.RemainingResources = bestRem;
            result.ExploredStates = explored;
            result.IsExact = !truncated;
            return result;
        }

        public static List<AssetDelta> EnumerateFlexiblePaymentCombos(int totalAmount, IReadOnlyList<AssetValueKind> allowedKinds)
        {
            var combos = new List<AssetDelta>();
            if (totalAmount <= 0 || allowedKinds == null || allowedKinds.Count == 0)
            {
                combos.Add(new AssetDelta());
                return combos;
            }

            var kinds = allowedKinds.Distinct().OrderBy(k => (int)k).ToList();
            var counts = new int[kinds.Count];

            void Dfs(int pos, int remaining)
            {
                if (pos == kinds.Count - 1)
                {
                    counts[pos] = remaining;
                    var delta = new AssetDelta();
                    for (int i = 0; i < kinds.Count; i++)
                    {
                        switch (kinds[i])
                        {
                            case AssetValueKind.Originium: delta.Originium = counts[i]; break;
                            case AssetValueKind.OriginiumShard: delta.OriginiumShard = counts[i]; break;
                            case AssetValueKind.Iron: delta.Iron = counts[i]; break;
                            case AssetValueKind.PureOriginium: delta.PureOriginium = counts[i]; break;
                            case AssetValueKind.GoldVoucher: delta.GoldVoucher = counts[i]; break;
                        }
                    }
                    combos.Add(delta);
                    return;
                }
                for (int take = remaining; take >= 0; take--)
                {
                    counts[pos] = take;
                    Dfs(pos + 1, remaining - take);
                }
            }

            Dfs(0, totalAmount);
            return combos;
        }

        private static string BuildMemoKey(int idx, int o, int s, int ir, int p, int g, int[] markers)
        {
            if (markers == null || markers.Length == 0)
                return $"{idx}|{o},{s},{ir},{p},{g}";
            return $"{idx}|{o},{s},{ir},{p},{g}|{string.Join(",", markers)}";
        }

        private static ResourceSet CloneResources(ResourceSet r) => new ResourceSet
        {
            Originium = Math.Max(0, r?.Originium ?? 0),
            OriginiumShard = Math.Max(0, r?.OriginiumShard ?? 0),
            Iron = Math.Max(0, r?.Iron ?? 0),
            PureOriginium = Math.Max(0, r?.PureOriginium ?? 0),
            GoldVoucher = Math.Max(0, r?.GoldVoucher ?? 0)
        };
    }
}
