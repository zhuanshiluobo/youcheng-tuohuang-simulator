using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Exploration;
using YC.Domain.Facilities;
using YC.Domain.Harvest;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;

namespace YC.AI.Valuation
{
    /// <summary>
    /// 纯只读结构化 EffectSpec 递归分析器：
    /// 直接解析编译后的 EffectSpec 树（Condition / Choice / AllocateEffects / Resource / Influence / Build / MoveCity / ItemTransfer 等），
    /// 彻底替代中文规则文本正则与散文字符串解析，对官方卡面与任意复杂嵌套 DIY 卡面一视同仁。
    /// </summary>
    public sealed class EffectSpecValuationAnalyzer
    {
        private const int MaxCacheEntries = 4096;
        private const int MaxRecursionDepth = 12;

        private static readonly ConcurrentDictionary<string, IMapQueryService> FallbackMapCache =
            new ConcurrentDictionary<string, IMapQueryService>(StringComparer.Ordinal);

        private readonly IMapQueryService defaultMapQuery;
        private readonly Dictionary<string, CandidateEffectSummary> cache =
            new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
        private readonly object cacheLock = new object();

        public EffectSpecValuationAnalyzer(IMapQueryService mapQuery = null)
        {
            defaultMapQuery = mapQuery;
        }

        private static readonly Dictionary<string, CandidateEffectSummary> BuiltinLuaBindings = BuildLuaBindingMap();

        private static Dictionary<string, CandidateEffectSummary> BuildLuaBindingMap()
        {
            var dict = new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
            foreach (var b in LuaCardValuationRegistry.BuildBuiltinBindings())
            {
                if (b != null && !string.IsNullOrEmpty(b.ContentId) && b.StaticSummary != null)
                {
                    dict[b.ContentId] = b.StaticSummary;
                }
            }
            return dict;
        }

        public static bool TryGetBuiltinLuaSummary(string contentId, out CandidateEffectSummary summary)
        {
            if (string.IsNullOrEmpty(contentId))
            {
                summary = null;
                return false;
            }
            return BuiltinLuaBindings.TryGetValue(contentId, out summary);
        }

        public CandidateEffectSummary AnalyzePreviewNode(
            ValuationPreviewNode previewNode,
            GameStateView view,
            int selfPlayerId,
            int round,
            ValueProfileService valueProfile,
            bool isCleanupContext = false,
            string cacheKey = "",
            string sourceCategory = "",
            string sourceDefinitionId = "",
            EffectRegistry effectRegistry = null,
            GameState previewState = null,
            bool ignoreCurrentAffordability = false,
            bool preserveDirectConditionNetValue = false,
            IMapQueryService mapQuery = null,
            double overflowActionValue = 10.0)
        {
            var vp = valueProfile ?? new ValueProfileService();
            int effRound = Math.Max(1, round);
            double effOverflow = overflowActionValue;
            var effMap = mapQuery ?? defaultMapQuery;
            string effCacheKey = string.IsNullOrEmpty(cacheKey)
                ? string.Empty
                : "vp|" + cacheKey + (ignoreCurrentAffordability ? "|ignAff" : "|liveAff") +
                  (preserveDirectConditionNetValue ? "|rawCond" : "|optCond") +
                  "|ov" + ((int)Math.Round(effOverflow * 10.0)).ToString(CultureInfo.InvariantCulture) +
                  (effMap?.Map != null && !string.IsNullOrEmpty(effMap.Map.MapId) ? "|" + effMap.Map.MapId : string.Empty);

            if (!string.IsNullOrEmpty(effCacheKey))
            {
                string fullKey = BuildFullCacheKey(view, selfPlayerId, effCacheKey);
                lock (cacheLock)
                {
                    if (cache.TryGetValue(fullKey, out var cached))
                        return CloneSummary(cached);
                }
            }

            var result = new CandidateEffectSummary
            {
                SourceCategory = sourceCategory ?? string.Empty,
                SourceDefinitionId = sourceDefinitionId ?? string.Empty,
                CoverageLevel = ValuationCoverageLevel.Full
            };

            if (previewNode == null)
            {
                result.CoverageLevel = ValuationCoverageLevel.Uncovered;
                return result;
            }

            var ctx = new AnalysisContext
            {
                View = view,
                SelfPlayerId = selfPlayerId,
                SelfPlayer = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == selfPlayerId),
                Round = effRound,
                ValueProfile = vp,
                IsCleanupContext = isCleanupContext,
                DefaultAsCost = false,
                EffectRegistry = effectRegistry,
                PreviewState = previewState,
                IgnoreCurrentAffordability = ignoreCurrentAffordability,
                PreserveDirectConditionNetValue = preserveDirectConditionNetValue,
                PendingCostDelta = new AssetDelta(),
                MapQuery = effMap,
                OverflowActionValue = effOverflow
            };
            var companyFacts = InspectCompanyInfluenceBoard(view, selfPlayerId, vp?.Profile?.FormulaTuning);
            ctx.CompanyFacts = companyFacts;
            ctx.VirtualSupplyRemaining = ignoreCurrentAffordability ? 20 : (ctx.SelfPlayer?.InfluenceSupply ?? 20);
            ctx.VirtualCompanySupplyRemaining = companyFacts.CompanySupplyRemaining;
            var piece = EvaluateValuationPreviewNode(previewNode, ctx, depth: 0, out bool q, out bool unc);
            MergeSummary(result, piece);
            result.CoverageLevel = !q && unc
                ? ValuationCoverageLevel.Uncovered
                : unc ? ValuationCoverageLevel.Partial : ValuationCoverageLevel.Full;

            if (!string.IsNullOrEmpty(effCacheKey))
            {
                string fullKey = BuildFullCacheKey(view, selfPlayerId, effCacheKey);
                lock (cacheLock)
                {
                    if (cache.Count >= MaxCacheEntries) cache.Clear();
                    cache[fullKey] = CloneSummary(result);
                }
            }

            return result;
        }

        public CandidateEffectSummary AnalyzeSpecs(
            IList<EffectSpec> specs,
            GameStateView view,
            int selfPlayerId,
            int round,
            ValueProfileService valueProfile,
            bool isCleanupContext = false,
            bool defaultAsCost = false,
            string cacheKey = "",
            string sourceCategory = "",
            string sourceDefinitionId = "",
            EffectRegistry effectRegistry = null,
            GameState previewState = null,
            bool ignoreCurrentAffordability = false,
            bool preserveDirectConditionNetValue = false,
            IMapQueryService mapQuery = null,
            double overflowActionValue = 10.0,
            bool outerConsumesMainAction = false,
            AssetDelta initialPendingCost = null,
            int extraOccupiedBoardSlots = 0,
            string excludeFacilityItemId = "",
            int switchDepartmentLevelOverride = -1,
            int departmentRecursionDepth = 0)
        {
            var vp = valueProfile ?? new ValueProfileService();
            int effRound = Math.Max(1, round);
            double effOverflow = overflowActionValue;
            var effMap = mapQuery ?? defaultMapQuery;
            string pendingKey = initialPendingCost == null || initialPendingCost.IsZero()
                ? string.Empty
                : $"|pc:{initialPendingCost.GoldVoucher},{initialPendingCost.Originium},{initialPendingCost.OriginiumShard},{initialPendingCost.Iron},{initialPendingCost.PureOriginium},{initialPendingCost.Score}";
            string extraSlotKey = extraOccupiedBoardSlots > 0
                ? $"|exSlot:{extraOccupiedBoardSlots}"
                : string.Empty;
            string exclFacKey = !string.IsNullOrEmpty(excludeFacilityItemId)
                ? $"|exFac:{excludeFacilityItemId}"
                : string.Empty;
            string swLvKey = switchDepartmentLevelOverride >= 0
                ? $"|swLv:{switchDepartmentLevelOverride}"
                : string.Empty;
            string dynKey = vp.DynamicPricing == null
                ? string.Empty
                : $"|dp:{(int)Math.Round(vp.DynamicPricing.RemoveOwnTriggerBonusPerUse * 10.0)}:{vp.DynamicPricing.RemainingMainActionsInRound}:{vp.DynamicPricing.GetCurve(AssetValueKind.Originium)?.CurrentInventory ?? 0},{vp.DynamicPricing.GetCurve(AssetValueKind.OriginiumShard)?.CurrentInventory ?? 0},{vp.DynamicPricing.GetCurve(AssetValueKind.Iron)?.CurrentInventory ?? 0},{vp.DynamicPricing.GetCurve(AssetValueKind.GoldVoucher)?.CurrentInventory ?? 0}";
            string effCacheKey = string.IsNullOrEmpty(cacheKey)
                ? string.Empty
                : cacheKey + (ignoreCurrentAffordability ? "|ignAff" : "|liveAff") +
                  (preserveDirectConditionNetValue ? "|rawCond" : "|optCond") +
                  (outerConsumesMainAction ? "|om" : "|fm") +
                  "|ov" + ((int)Math.Round(effOverflow * 10.0)).ToString(CultureInfo.InvariantCulture) +
                  (effMap?.Map != null && !string.IsNullOrEmpty(effMap.Map.MapId) ? "|" + effMap.Map.MapId : string.Empty) +
                  pendingKey + extraSlotKey + exclFacKey + swLvKey + dynKey;

            if (!string.IsNullOrEmpty(effCacheKey))
            {
                string fullKey = BuildFullCacheKey(view, selfPlayerId, effCacheKey);
                lock (cacheLock)
                {
                    if (cache.TryGetValue(fullKey, out var cached))
                    {
                        return CloneSummary(cached);
                    }
                }
            }

            var result = new CandidateEffectSummary
            {
                SourceCategory = sourceCategory ?? string.Empty,
                SourceDefinitionId = sourceDefinitionId ?? string.Empty,
                CoverageLevel = ValuationCoverageLevel.Full
            };

            if (specs == null || specs.Count == 0)
            {
                result.CoverageLevel = ValuationCoverageLevel.Uncovered;
                return result;
            }

            var ctx = new AnalysisContext
            {
                View = view,
                SelfPlayerId = selfPlayerId,
                SelfPlayer = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == selfPlayerId),
                Round = effRound,
                ValueProfile = vp,
                IsCleanupContext = isCleanupContext,
                DefaultAsCost = defaultAsCost,
                EffectRegistry = effectRegistry,
                PreviewState = previewState,
                IgnoreCurrentAffordability = ignoreCurrentAffordability,
                PreserveDirectConditionNetValue = preserveDirectConditionNetValue,
                PendingCostDelta = new AssetDelta(),
                MapQuery = effMap,
                OverflowActionValue = effOverflow,
                OuterConsumesMainAction = outerConsumesMainAction,
                ExtraOccupiedBoardSlots = Math.Max(0, extraOccupiedBoardSlots),
                ExcludeFacilityItemId = excludeFacilityItemId ?? string.Empty,
                SourceDefinitionId = sourceDefinitionId ?? string.Empty,
                SwitchDepartmentLevelOverride = switchDepartmentLevelOverride,
                DepartmentRecursionDepth = departmentRecursionDepth
            };
            if (initialPendingCost != null)
            {
                AddAssetDelta(ctx.PendingCostDelta, initialPendingCost);
            }
            var companyFacts = InspectCompanyInfluenceBoard(view, selfPlayerId, vp?.Profile?.FormulaTuning);
            ctx.CompanyFacts = companyFacts;
            ctx.VirtualSupplyRemaining = ignoreCurrentAffordability ? 20 : (ctx.SelfPlayer?.InfluenceSupply ?? 20);
            ctx.VirtualCompanySupplyRemaining = companyFacts.CompanySupplyRemaining;
            bool anyQuantified = false;
            bool anyUncovered = false;
            for (int i = 0; i < specs.Count; i++)
            {
                var spec = specs[i];
                if (spec == null) continue;
                var piece = EvaluateSingleSpec(spec, ctx, depth: 0, out bool pieceQuantified, out bool pieceUncovered);
                if (piece != null)
                {
                    MergeSummary(result, piece);
                }
                anyQuantified |= pieceQuantified;
                anyUncovered |= pieceUncovered;
            }

            // 同一次调用内「强定落点于己方已知单点 + 移动自己影响力」物理去重与滞留折损（如拓荒者据点：先脚下放 2 再移走 X 枚）
            int totalPinned = 0;
            foreach (int c in ctx.PinnedLocationPlacements.Values)
            {
                totalPinned += c;
            }
            if (totalPinned > 0)
            {
                int rescued = Math.Min(totalPinned, Math.Max(0, result.SelfDelta.MoveInfluenceCount));
                if (rescued > 0)
                {
                    result.SelfDelta.MoveInfluenceCount -= rescued;
                }
                int stranded = totalPinned - rescued;
                if (stranded > 0 && !ctx.IgnoreCurrentAffordability)
                {
                    double placeVal = Math.Max(0.0, ctx.ValueProfile.GetEffectValue("influence.place", ctx.Round));
                    double pinRatio = ctx.ValueProfile.Profile?.FormulaTuning?.PinnedPlacementStrandedRatio ?? 0.60;
                    result.MechanismScoreBonus -= stranded * (placeVal * pinRatio);
                    string cityLoc = ctx.SelfPlayer?.CityLocationId ?? string.Empty;
                    if (!string.IsNullOrEmpty(cityLoc) && ctx.PinnedLocationPlacements.ContainsKey(cityLoc))
                    {
                        var mqPin = ResolveMapQuery(ctx);
                        var cityDef = mqPin?.Map?.Locations?.FirstOrDefault(l => l != null && string.Equals(l.LocationId, cityLoc, StringComparison.Ordinal));
                        bool cityIsRed = cityDef != null && cityDef.IsRedZone;
                        int ownAtCity = view?.Map?.Influences?.Count(inf =>
                            inf != null && inf.PlayerId == selfPlayerId &&
                            string.Equals(inf.LocationId, cityLoc, StringComparison.Ordinal) &&
                            inf.OwnerSubject?.SubjectType != "company") ?? 0;
                        if (!cityIsRed || ownAtCity > 0)
                        {
                            result.MechanismScoreBonus -= stranded * 1.5;
                        }
                    }
                }
            }
            if (!ctx.IgnoreCurrentAffordability && result.SelfDelta.MoveInfluenceCount > 0 && view?.Map?.Influences != null)
            {
                int ownOnBoard = view.Map.Influences.Count(inf =>
                    inf != null && inf.PlayerId == selfPlayerId && inf.OwnerSubject?.SubjectType != "company");
                int maxMovable = ownOnBoard + Math.Max(0, totalPinned);
                if (result.SelfDelta.MoveInfluenceCount > maxMovable)
                {
                    result.SelfDelta.MoveInfluenceCount = maxMovable;
                }
            }

            if (!anyQuantified && anyUncovered)
            {
                result.CoverageLevel = ValuationCoverageLevel.Uncovered;
            }
            else if (anyUncovered)
            {
                result.CoverageLevel = ValuationCoverageLevel.Partial;
            }
            else
            {
                result.CoverageLevel = ValuationCoverageLevel.Full;
            }

            if (!string.IsNullOrEmpty(effCacheKey))
            {
                string fullKey = BuildFullCacheKey(view, selfPlayerId, effCacheKey);
                lock (cacheLock)
                {
                    if (cache.Count >= MaxCacheEntries)
                    {
                        cache.Clear();
                    }
                    cache[fullKey] = CloneSummary(result);
                }
            }

            return result;
        }

        public struct SummaryCoreValuation
        {
            public double BaseNetValue;
            public double ConversionDelta;
            public double ExtraBudgetValue;
            public double MechanismScoreBonus;
            public double OpponentImpactValue;
            public bool UsedEndgameRounding;
            public string ExtraBudgetSourceTag;

            public double TotalValue =>
                BaseNetValue + ConversionDelta + ExtraBudgetValue + MechanismScoreBonus + OpponentImpactValue;
        }

        public const double DefaultMarginalActionValue = 10.0;

        /// <summary>
        /// 统一补动单价解析：存在显式 OverflowAction 时严格尊重其值（含显式 0.0）；缺失战略上下文时统一回退 DefaultMarginalActionValue。
        /// </summary>
        public static double ResolveMarginalActionValue(StrategicContext strategicContext, ValueProfileService valueProfile)
        {
            if (strategicContext?.OverflowAction != null)
                return Math.Max(0.0, strategicContext.OverflowAction.MarginalActionValue);
            return DefaultMarginalActionValue;
        }

        /// <summary>
        /// 统一亏动单价解析：与补动同源，严格区分显式 0.0（LostActionValue >= 0）与未设置哨兵（&lt; 0），确保跨入口估值口径完全一致。
        /// </summary>
        public static double ResolveLostActionValue(StrategicContext strategicContext, ValueProfileService valueProfile)
        {
            var ftLost = valueProfile?.Profile?.FormulaTuning;
            double lostMult = Math.Max(0.85, Math.Min(1.50, ftLost?.LostActionValueMultiplier ?? 1.08));
            double lostCap = ftLost?.LostActionValueCap ?? 28.0;
            if (strategicContext?.OverflowAction != null)
            {
                if (strategicContext.OverflowAction.LostActionValue >= 0.0)
                    return strategicContext.OverflowAction.LostActionValue;
                if (strategicContext.OverflowAction.MarginalActionValue <= 0.0)
                    return 0.0;
                return Math.Min(lostCap, strategicContext.OverflowAction.MarginalActionValue * lostMult);
            }
            return Math.Min(lostCap, DefaultMarginalActionValue * lostMult);
        }

        public static SummaryCoreValuation EvaluateSummaryCore(
            CandidateEffectSummary summary,
            ValueProfileService valueProfile,
            GameStateView view,
            int selfPlayerId,
            int round,
            double overflowActionValue = 10.0,
            bool useEndgameRounding = true,
            bool useConversionCurve = true,
            List<string> opponentImpactTags = null,
            double lostActionValue = -1.0)
        {
            var result = new SummaryCoreValuation();
            if (summary == null || valueProfile == null) return result;

            // 若存在显式概率分支，先逐分支独立求非线性价值再按概率加权（例：已有5铁等概率+0/+2铁 -> 精确0.5分，而非先平均+1铁误报1分）
            if (summary.ProbabilisticBranches != null && summary.ProbabilisticBranches.Count > 0)
            {
                bool anyUnknownProb = false;
                double probSum = 0.0;
                for (int i = 0; i < summary.ProbabilisticBranches.Count; i++)
                {
                    var br = summary.ProbabilisticBranches[i];
                    if (br == null) continue;
                    if (br.IsUnknownProbability || br.Probability <= 0.0 || double.IsNaN(br.Probability) || double.IsInfinity(br.Probability))
                    {
                        anyUnknownProb = true;
                        continue;
                    }
                    probSum += br.Probability;
                }

                if (!anyUnknownProb && probSum > 1e-9)
                {
                    double wBase = 0.0, wConv = 0.0, wExtra = 0.0, wMech = 0.0, wOpp = 0.0;
                    for (int i = 0; i < summary.ProbabilisticBranches.Count; i++)
                    {
                        var br = summary.ProbabilisticBranches[i];
                        if (br?.Outcome == null || br.Probability <= 0.0) continue;
                        double p = br.Probability / probSum;
                        var brCore = EvaluateSummaryCore(
                            br.Outcome,
                            valueProfile,
                            view,
                            selfPlayerId,
                            round,
                            overflowActionValue,
                            useEndgameRounding,
                            useConversionCurve,
                            opponentImpactTags: null,
                            lostActionValue: lostActionValue);
                        wBase += p * brCore.BaseNetValue;
                        wConv += p * brCore.ConversionDelta;
                        wExtra += p * brCore.ExtraBudgetValue;
                        wMech += p * brCore.MechanismScoreBonus;
                        wOpp += p * brCore.OpponentImpactValue;
                    }
                    result.BaseNetValue = wBase;
                    result.ConversionDelta = wConv;
                    result.ExtraBudgetValue = wExtra;
                    result.MechanismScoreBonus = wMech + summary.MechanismScoreBonus;
                    result.OpponentImpactValue = wOpp;
                    return result;
                }
            }

            int r = Math.Max(1, round);
            var self = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == selfPlayerId);
            if (summary.SelfDelta != null && !summary.SelfDelta.IsZero())
            {
                var effectiveProfile = useConversionCurve
                    ? valueProfile
                    : new ValueProfileService(ValueProfileFactory.CreateFixedReferenceBaseline());
                var assetVal = effectiveProfile.EvaluateDelta(
                    summary.SelfDelta,
                    r,
                    summary.IsExchange,
                    includeActionBudget: summary.IncludesWholeActionBudget);
                result.BaseNetValue = assetVal.BaseNetValue;
                result.ConversionDelta = assetVal.ConversionDelta;
                if (summary.IncludesWholeActionBudget &&
                    summary.SelfDelta.BuildFacilityCount > 0 &&
                    (summary.ExtraActionCount > 0 || Math.Abs(summary.MechanismScoreBonus) > 1e-9 || summary.SelfDelta.Score != 0))
                {
                    // 具体 Effect.Build 已独立评估建房净收益与补动，避免伴随 IncludesWholeActionBudget 时再叠加抽象 facility.build 参考分
                    result.BaseNetValue -= summary.SelfDelta.BuildFacilityCount * effectiveProfile.GetEffectValue("facility.build", r);
                }

                // 资源直兑分数/至纯出口（官方与任意 DIY 转化卡统一适用）：
                // 逐回合转化价值严格交由 8 回合转化曲线 c[x, r] 与库存饱和表达；此处仅剔除“该出口自身”造成的自指地板价抬升，
                // 避免出口把原料边际价抬高后反过来否决执行转化自身（不覆盖 R1–R5 的常规回合曲线差异）。
                // 若终局清算窗口已由 TryEvaluateTerminalConstrainedDelta 联合约束求解器精确计价，禁止再叠加单资源退款防止重复补偿。
                if (useConversionCurve &&
                    effectiveProfile.DynamicPricing != null &&
                    !effectiveProfile.DynamicPricing.HasActiveCleanupConstraintOutlets &&
                    (summary.SelfDelta.Score > 0 || summary.SelfDelta.PureOriginium > 0) &&
                    summary.SelfDelta.BuildFacilityCount <= 0)
                {
                    string srcOutletId = summary.SourceDefinitionId ?? string.Empty;

                    void StripSelfOutletFloor(AssetValueKind kind, int deltaVal, bool excludeGenericGoldReserve)
                    {
                        if (deltaVal >= 0) return;
                        int paidQty = -deltaVal;
                        double actualCharged = Math.Abs(effectiveProfile.DynamicPricing.EvaluateResourceDelta(kind, -paidQty, effectiveProfile, r));
                        double nonSelfCost = Math.Abs(effectiveProfile.DynamicPricing.EvaluateResourceDeltaExcludingOutlet(
                            kind, -paidQty, effectiveProfile, r, srcOutletId, excludeGenericGoldFinisherReserve: excludeGenericGoldReserve));
                        double targetCost = nonSelfCost;
                        // 仅对 R6+ 大额金券终结技（如 >=20 金直兑多 VP）保留可训练封顶参数（仅封顶非路费势能部分，不削弱独立采集路费机会成本）
                        if (kind == AssetValueKind.GoldVoucher && paidQty >= 20 && r >= 6)
                        {
                            double baseGoldUnit = effectiveProfile.GetBaseUnitPrice(AssetValueKind.GoldVoucher);
                            double outletRatio = effectiveProfile.Profile?.FormulaTuning?.GoldToScoreOutletCostRatio ?? 0.62;
                            var gCurve = effectiveProfile.DynamicPricing.GetCurve(AssetValueKind.GoldVoucher);
                            double tollCostPart = 0.0;
                            if (gCurve != null && gCurve.HarvestTollPotential != null)
                            {
                                int curG = Math.Max(0, gCurve.CurrentInventory);
                                int afterG = Math.Max(0, curG - paidQty);
                                tollCostPart = Math.Max(0.0, gCurve.EvaluateHarvestTollPotentialAt(curG) - gCurve.EvaluateHarvestTollPotentialAt(afterG));
                            }
                            double nonTollCost = Math.Max(0.0, nonSelfCost - tollCostPart);
                            targetCost = Math.Min(nonTollCost, paidQty * baseGoldUnit * outletRatio) + tollCostPart;
                        }
                        if (actualCharged > targetCost)
                        {
                            result.ConversionDelta += (actualCharged - targetCost);
                        }
                    }

                    StripSelfOutletFloor(AssetValueKind.GoldVoucher, summary.SelfDelta.GoldVoucher, excludeGenericGoldReserve: true);
                    StripSelfOutletFloor(AssetValueKind.Originium, summary.SelfDelta.Originium, excludeGenericGoldReserve: false);
                    StripSelfOutletFloor(AssetValueKind.OriginiumShard, summary.SelfDelta.OriginiumShard, excludeGenericGoldReserve: false);
                    StripSelfOutletFloor(AssetValueKind.Iron, summary.SelfDelta.Iron, excludeGenericGoldReserve: false);
                }
            }

            // EvaluateDelta 默认不计行动预算；统一将效果内净补出（+）或净亏损（-）的动数按同一套边际行动价值模型估算。
            double effOverflow = Math.Max(0.0, overflowActionValue);
            var ftCore = valueProfile?.Profile?.FormulaTuning;
            double lostMult = Math.Max(0.85, Math.Min(1.50, ftCore?.LostActionValueMultiplier ?? 1.08));
            double lostCapCore = ftCore?.LostActionValueCap ?? 28.0;
            double effLost = lostActionValue >= 0.0 ? lostActionValue : Math.Min(lostCapCore, effOverflow * lostMult);
            double extraBudgetVal = 0.0;
            string extraTag = string.Empty;
            if (summary.SelfDelta != null)
            {
                if (!summary.IncludesWholeActionBudget)
                {
                    if (summary.ExtraActionCount > 0)
                    {
                        extraBudgetVal += summary.ExtraActionCount * effOverflow;
                        if (summary.SelfDelta.MainActionCount > summary.ExtraActionCount)
                            extraBudgetVal += (summary.SelfDelta.MainActionCount - summary.ExtraActionCount) * valueProfile.GetEffectValue("action.main", r);
                        extraTag = "extra_action:overflow_plan";
                    }
                    else if (summary.ExtraActionCount < 0)
                    {
                        extraBudgetVal += summary.ExtraActionCount * effLost;
                        if (summary.SelfDelta.MainActionCount > 0)
                            extraBudgetVal += summary.SelfDelta.MainActionCount * valueProfile.GetEffectValue("action.main", r);
                        extraTag = "lost_action:marginal_plan";
                    }
                    else
                    {
                        if (summary.SelfDelta.MainActionCount > 0)
                            extraBudgetVal += summary.SelfDelta.MainActionCount * valueProfile.GetEffectValue("action.main", r);
                        if (summary.SelfDelta.BuildFacilityCount > 0 && summary.SelfDelta.Score == 0 && !summary.ConsumesMainAction)
                            extraBudgetVal += summary.SelfDelta.BuildFacilityCount * effOverflow;
                    }
                }
                else
                {
                    if (summary.SelfDelta.MainActionCount > 1)
                    {
                        // 1 换 >=2 主行动（兼容手构造摘要）：第 1 动覆盖 action.main，多出部分按溢出动数折算差值
                        double mainRef = valueProfile.GetEffectValue("action.main", r);
                        extraBudgetVal += (summary.SelfDelta.MainActionCount - 1) * (effOverflow - mainRef);
                        extraTag = "extra_action:multi_main_overflow";
                    }
                    // 整行动预算复合摘要中若同时合并了正补动（ExtraActionCount > 0，如 1 换 2 动的第 2 动或附赠免动建房/移城/探索），绝不可被 IncludesWholeActionBudget 吞掉
                    if (summary.ExtraActionCount > 0)
                    {
                        extraBudgetVal += summary.ExtraActionCount * effOverflow;
                        extraTag = string.IsNullOrEmpty(extraTag) ? "extra_action:overflow_plan" : (extraTag + "+extra_action");
                    }
                    // 整行动预算复合摘要中若还合并了独立亏动（ExtraActionCount < 0），绝不可被 IncludesWholeActionBudget 吞掉
                    if (summary.ExtraActionCount < 0)
                    {
                        extraBudgetVal += summary.ExtraActionCount * effLost;
                        extraTag = string.IsNullOrEmpty(extraTag) ? "lost_action:marginal_plan" : (extraTag + "+lost_action");
                    }
                }
            }
            result.ExtraBudgetValue = extraBudgetVal;
            result.ExtraBudgetSourceTag = extraTag;
            result.MechanismScoreBonus = summary.MechanismScoreBonus;

            double oppHarmBonus = 0.0;
            if (summary.DirectPlayerImpacts != null && summary.DirectPlayerImpacts.Count > 0)
            {
                // 按席位合并同一分支内的净变化，再用目标席位公开事实独立定价，避免多人/多次影响重复计算或串用本席库存
                var mergedByTarget = new Dictionary<int, AssetDelta>();
                for (int i = 0; i < summary.DirectPlayerImpacts.Count; i++)
                {
                    var imp = summary.DirectPlayerImpacts[i];
                    if (imp == null || imp.TargetPlayerId <= 0 || imp.TargetPlayerId == selfPlayerId || imp.IsUnknownAmount || imp.TargetDelta == null)
                        continue;
                    if (!mergedByTarget.TryGetValue(imp.TargetPlayerId, out var acc))
                    {
                        acc = new AssetDelta();
                        mergedByTarget[imp.TargetPlayerId] = acc;
                    }
                    MergeAssetDeltaInPlace(acc, imp.TargetDelta);
                }

                foreach (var kv in mergedByTarget.OrderBy(x => x.Key))
                {
                    int targetPid = kv.Key;
                    var targetDelta = kv.Value;
                    if (targetDelta.IsZero()) continue;
                    var targetProfile = DynamicMarginalPricingService.ForTarget(valueProfile, view, targetPid);
                    double oppV = targetProfile.EvaluateDelta(targetDelta, r, isExchange: false).TotalValue;
                    if (oppV < -1e-9)
                    {
                        oppHarmBonus += (-oppV) * valueProfile.Profile.OpponentHarmWeight;
                        opponentImpactTags?.Add($"opponent_harm:p{targetPid}");
                    }
                    else if (oppV > 1e-9)
                    {
                        double oppBenRatio = ftCore?.OpponentBenefitPenaltyRatio ?? 0.60;
                        oppHarmBonus -= oppV * valueProfile.Profile.OpponentHarmWeight * oppBenRatio;
                        opponentImpactTags?.Add($"opponent_benefit_penalty:p{targetPid}");
                    }
                }
            }
            result.OpponentImpactValue = oppHarmBonus;
            return result;
        }

        private static void MergeAssetDeltaInPlace(AssetDelta target, AssetDelta add)
        {
            if (target == null || add == null) return;
            target.Originium += add.Originium;
            target.OriginiumShard += add.OriginiumShard;
            target.Iron += add.Iron;
            target.PureOriginium += add.PureOriginium;
            target.GoldVoucher += add.GoldVoucher;
            target.Score += add.Score;
            target.PlaceInfluenceCount += add.PlaceInfluenceCount;
            target.RemoveInfluenceCount += add.RemoveInfluenceCount;
            target.RemoveOwnInfluenceCount += add.RemoveOwnInfluenceCount;
            target.DelayedRemoveOwnInfluenceCount += add.DelayedRemoveOwnInfluenceCount;
            target.ReplaceInfluenceCount += add.ReplaceInfluenceCount;
            target.MoveInfluenceCount += add.MoveInfluenceCount;
            target.MainActionCount += add.MainActionCount;
            target.EnterpriseUpgradeCount += add.EnterpriseUpgradeCount;
            target.EnterpriseSpecialCount += add.EnterpriseSpecialCount;
            target.CoverCharacterCount += add.CoverCharacterCount;
            target.BuildFacilityCount += add.BuildFacilityCount;
        }

        public static double EvaluateSummaryNetValue(
            CandidateEffectSummary summary,
            ValueProfileService valueProfile,
            GameStateView view,
            int selfPlayerId,
            int round,
            double overflowActionValue = 10.0,
            double lostActionValue = -1.0)
        {
            return EvaluateSummaryCore(summary, valueProfile, view, selfPlayerId, round, overflowActionValue, lostActionValue: lostActionValue).TotalValue;
        }

        public static bool CanAffordDelta(ResourceSet resources, AssetDelta delta, int currentScore = int.MaxValue)
        {
            if (delta == null) return true;
            if (delta.Score < 0 && currentScore < -delta.Score) return false;
            if (resources == null)
            {
                return delta.GoldVoucher >= 0 && delta.Originium >= 0 && delta.OriginiumShard >= 0 &&
                       delta.Iron >= 0 && delta.PureOriginium >= 0 && delta.Score >= 0;
            }
            if (delta.GoldVoucher < 0 && resources.GoldVoucher < -delta.GoldVoucher) return false;
            if (delta.Originium < 0 && resources.Originium < -delta.Originium) return false;
            if (delta.OriginiumShard < 0 && resources.OriginiumShard < -delta.OriginiumShard) return false;
            if (delta.Iron < 0 && resources.Iron < -delta.Iron) return false;
            if (delta.PureOriginium < 0 && resources.PureOriginium < -delta.PureOriginium) return false;
            return true;
        }

        /// <summary>
        /// 按真实执行顺序递归计算单步规格序列中的最深前缀资金/分数峰值（覆盖嵌套 Condition 先付后返、顺序子效果等，避免顶层净额抵消漏判支付能力）。
        /// </summary>
        public AssetDelta ComputeRecursiveUpfrontCost(
            IList<EffectSpec> specs,
            GameStateView view,
            int playerId,
            int round,
            ValueProfileService vp,
            bool isCleanupContext,
            EffectRegistry effectRegistry,
            GameState previewState,
            double overflowActionValue)
        {
            var minPeak = new AssetDelta();
            if (specs == null || specs.Count == 0) return minPeak;
            var cursor = new AssetDelta();

            void RecordPeak(AssetDelta d)
            {
                if (d.Originium < minPeak.Originium) minPeak.Originium = d.Originium;
                if (d.OriginiumShard < minPeak.OriginiumShard) minPeak.OriginiumShard = d.OriginiumShard;
                if (d.Iron < minPeak.Iron) minPeak.Iron = d.Iron;
                if (d.PureOriginium < minPeak.PureOriginium) minPeak.PureOriginium = d.PureOriginium;
                if (d.GoldVoucher < minPeak.GoldVoucher) minPeak.GoldVoucher = d.GoldVoucher;
                if (d.Score < minPeak.Score) minPeak.Score = d.Score;
            }

            void Walk(IList<EffectSpec> list, int depth)
            {
                if (list == null || list.Count == 0 || depth > MaxRecursionDepth) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var sp = list[i];
                    if (sp == null) continue;
                    string tid = sp.EffectTypeId ?? string.Empty;
                    if (tid == EffectTypeIds.Condition && sp.NestedEffectGroups != null && sp.NestedEffectGroups.Count >= 2)
                    {
                        // 先完整走左侧支付再走右侧奖励，捕获“先付 5 金再返 5 金”的中间低谷
                        Walk(sp.NestedEffectGroups[0], depth + 1);
                        Walk(sp.NestedEffectGroups[1], depth + 1);
                        if (sp.Children != null && sp.Children.Count > 0)
                            Walk(sp.Children, depth + 1);
                        continue;
                    }
                    if ((tid == LuaDomainEffectTypeIds.Choice || tid == "effect.choice") &&
                        sp.NestedEffectGroups != null && sp.NestedEffectGroups.Count > 0)
                    {
                        // Choice 分支取整体分析后的单步结果，避免跨互斥分支叠加扣费
                        var choiceSum = AnalyzeSpecs(
                            new[] { sp }, view, playerId, round, vp,
                            isCleanupContext: isCleanupContext, defaultAsCost: false,
                            cacheKey: string.Empty, sourceCategory: "alloc.upfront", sourceDefinitionId: tid,
                            effectRegistry: effectRegistry, previewState: previewState,
                            ignoreCurrentAffordability: true, preserveDirectConditionNetValue: true,
                            overflowActionValue: overflowActionValue);
                        AddAssetDelta(cursor, choiceSum.SelfDelta);
                        RecordPeak(cursor);
                        continue;
                    }

                    bool hasNested = (sp.Children != null && sp.Children.Count > 0) ||
                                     (sp.NestedEffectGroups != null && sp.NestedEffectGroups.Count > 0);
                    if (!hasNested)
                    {
                        var leafSum = AnalyzeSpecs(
                            new[] { sp }, view, playerId, round, vp,
                            isCleanupContext: isCleanupContext, defaultAsCost: false,
                            cacheKey: string.Empty, sourceCategory: "alloc.upfront", sourceDefinitionId: tid,
                            effectRegistry: effectRegistry, previewState: previewState,
                            ignoreCurrentAffordability: true, preserveDirectConditionNetValue: true,
                            overflowActionValue: overflowActionValue);
                        AddAssetDelta(cursor, leafSum.SelfDelta);
                        RecordPeak(cursor);
                    }
                    else
                    {
                        if (sp.Children != null && sp.Children.Count > 0)
                            Walk(sp.Children, depth + 1);
                        if (sp.NestedEffectGroups != null)
                        {
                            for (int g = 0; g < sp.NestedEffectGroups.Count; g++)
                                Walk(sp.NestedEffectGroups[g], depth + 1);
                        }
                    }
                }
            }

            Walk(specs, 0);
            return minPeak;
        }

        /// <summary>
        /// 从活跃交互请求的 OwnerEffectId 溯源 EffectSpec 树（当 EffectRegistry 可用时），并结合 PromptParameters
        /// 结构化字段进行条件式 / 分配式 / 选择式的无正则估值。
        /// </summary>
        public bool TryAnalyzeOpenRequest(
            EffectRegistry registry,
            GameState previewState,
            GameStateView view,
            InteractionView request,
            int playerId,
            int round,
            ValueProfileService valueProfile,
            out CandidateEffectSummary summary)
        {
            summary = null;
            if (view == null || request == null) return false;

            // 0. 优先读取活跃运行时节点自身挂载的编译后 EffectSpec（无需重跑源脚本，直接涵盖条件式/分支/多段续接节点）
            if (registry != null && previewState != null && !string.IsNullOrEmpty(request.OwnerEffectId) &&
                registry.TryReadLiveNodeSpec(previewState, request.OwnerEffectId, out var liveSpec) &&
                liveSpec != null)
            {
                bool isCleanupNode = IsCleanupLiveSubtree(previewState, view, request.OwnerEffectId);
                if (liveSpec.EffectTypeId == EffectTypeIds.Condition &&
                    liveSpec.NestedEffectGroups != null &&
                    liveSpec.NestedEffectGroups.Count >= 2 &&
                    liveSpec.NestedEffectGroups[1].Count == 0 &&
                    string.IsNullOrEmpty(liveSpec.CompletionHandlerId) &&
                    TryResolveParentActionInvocation(previewState, request.OwnerEffectId, out var parentInv))
                {
                    var actBody = new List<EffectSpec>();
                    if (registry.TryPreviewAbilityActionSpecs(
                            previewState, parentInv.SourceRef, parentInv.ActionId, null, out _, out var bSpecs, out var aSpecs))
                    {
                        if (bSpecs != null && bSpecs.Count > 0) actBody.AddRange(bSpecs);
                        if (!parentInv.OmitEntryAfterEffects && aSpecs != null && aSpecs.Count > 0) actBody.AddRange(aSpecs);
                    }
                    if (actBody.Count > 0)
                    {
                        liveSpec.NestedEffectGroups[1].AddRange(actBody);
                        var entryGateSum = AnalyzeSpecs(
                            new[] { liveSpec },
                            view,
                            playerId,
                            round,
                            valueProfile,
                            isCleanupContext: isCleanupNode,
                            defaultAsCost: false,
                            cacheKey: string.Empty,
                            sourceCategory: request.Kind,
                            sourceDefinitionId: parentInv.ActionId ?? request.OwnerEffectId,
                            effectRegistry: registry,
                            previewState: previewState,
                            ignoreCurrentAffordability: false,
                            preserveDirectConditionNetValue: true);
                        if (entryGateSum != null && entryGateSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            summary = entryGateSum;
                            return true;
                        }
                    }

                    if ((registry.TryPreviewStructuredValuation(
                             previewState, playerId, parentInv.ActionId, out var actVp,
                             sourceItemId: parentInv.SourceRef?.ItemId ?? string.Empty,
                             activeFaceId: parentInv.SourceRef?.ActiveFaceId ?? string.Empty) ||
                         (!string.IsNullOrEmpty(parentInv.SourceRef?.AbilityId) &&
                          registry.TryPreviewStructuredValuation(
                              previewState, playerId, parentInv.SourceRef.AbilityId, out actVp,
                              sourceItemId: parentInv.SourceRef?.ItemId ?? string.Empty,
                              activeFaceId: parentInv.SourceRef?.ActiveFaceId ?? string.Empty))) &&
                        actVp != null)
                    {
                        var vpSum = AnalyzePreviewNode(
                            actVp,
                            view,
                            playerId,
                            round,
                            valueProfile,
                            isCleanupContext: isCleanupNode,
                            cacheKey: string.Empty,
                            sourceCategory: request.Kind,
                            sourceDefinitionId: parentInv.ActionId ?? request.OwnerEffectId,
                            effectRegistry: registry,
                            previewState: previewState,
                            ignoreCurrentAffordability: false,
                            preserveDirectConditionNetValue: true);
                        if (vpSum != null && vpSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            summary = vpSum;
                            return true;
                        }
                    }
                }

                var liveSum = AnalyzeSpecs(
                    new[] { liveSpec },
                    view,
                    playerId,
                    round,
                    valueProfile,
                    isCleanupContext: isCleanupNode,
                    defaultAsCost: false,
                    cacheKey: string.Empty,
                    sourceCategory: request.Kind,
                    sourceDefinitionId: request.OwnerEffectId,
                    effectRegistry: registry,
                    previewState: previewState,
                    ignoreCurrentAffordability: false,
                    preserveDirectConditionNetValue: liveSpec.EffectTypeId == EffectTypeIds.Condition);
                if (liveSum != null && liveSum.CoverageLevel == ValuationCoverageLevel.Full)
                {
                    summary = liveSum;
                    return true;
                }
                if (liveSum != null && liveSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                {
                    summary = liveSum;
                }
            }

            // 先尝试通过 EffectRegistry 溯源到所属能力/企业家/企业/设施/事件根节点预览 EffectSpec 树
            if (registry != null && previewState != null && !string.IsNullOrEmpty(request.OwnerEffectId))
            {
                if (TryResolveOwningSpecsFromView(registry, previewState, view, request.OwnerEffectId, playerId, out var specs, out bool isCleanup))
                {
                    var matchedSpec = LocateSubSpecForRequest(specs, request);
                    if (matchedSpec != null)
                    {
                        var single = new[] { matchedSpec };
                        var resolvedSum = AnalyzeSpecs(
                            single,
                            view,
                            playerId,
                            round,
                            valueProfile,
                            isCleanupContext: isCleanup,
                            defaultAsCost: false,
                            cacheKey: string.Empty,
                            sourceCategory: request.Kind,
                            sourceDefinitionId: request.OwnerEffectId,
                            effectRegistry: registry,
                            previewState: previewState,
                            ignoreCurrentAffordability: false,
                            preserveDirectConditionNetValue: matchedSpec.EffectTypeId == EffectTypeIds.Condition);
                        if (resolvedSum != null && resolvedSum.CoverageLevel == ValuationCoverageLevel.Full)
                        {
                            summary = resolvedSum;
                            return true;
                        }
                        if (summary == null && resolvedSum != null && resolvedSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            summary = resolvedSum;
                        }
                    }
                }
            }

            // 兜底：当企业/科室 arrival_reward 条件式脱离父升级节点直接以 core:condition.<abilityId> 提示时，按 abilityId 预览
            if (registry != null && previewState != null && !string.IsNullOrEmpty(request.PromptKey))
            {
                string promptAbilityId = request.PromptKey.StartsWith("core:condition.", StringComparison.Ordinal)
                    ? request.PromptKey.Substring("core:condition.".Length)
                    : string.Empty;
                if (!string.IsNullOrEmpty(promptAbilityId) &&
                    registry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, string.Empty, promptAbilityId, out var directEntSpecs) &&
                    directEntSpecs != null && directEntSpecs.Count > 0)
                {
                    var matchedSpec = LocateSubSpecForRequest(directEntSpecs, request) ?? directEntSpecs[0];
                    if (matchedSpec != null)
                    {
                        var entSum = AnalyzeSpecs(
                            new[] { matchedSpec },
                            view,
                            playerId,
                            round,
                            valueProfile,
                            isCleanupContext: false,
                            defaultAsCost: false,
                            cacheKey: string.Empty,
                            sourceCategory: request.Kind,
                            sourceDefinitionId: promptAbilityId,
                            effectRegistry: registry,
                            previewState: previewState,
                            ignoreCurrentAffordability: false,
                            preserveDirectConditionNetValue: matchedSpec.EffectTypeId == EffectTypeIds.Condition);
                        if (entSum != null && entSum.CoverageLevel == ValuationCoverageLevel.Full)
                        {
                            summary = entSum;
                            return true;
                        }
                        if (summary == null && entSum != null && entSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                        {
                            summary = entSum;
                        }
                    }
                }
            }

            return summary != null && summary.CoverageLevel != ValuationCoverageLevel.Uncovered;
        }

        /// <summary>
        /// 为开放的 <c>effect.effects.allocate</c> 请求解析每个分配行（optionId）对应的编译后 EffectSpec 列表。
        /// 优先读取实时节点自身编译后的分配项，若投影未携带 NestedEffects 则通过所属角色/能力/设施/事件根节点回溯预览。
        /// </summary>
        public bool TryResolveAllocationOptionSpecs(
            EffectRegistry registry,
            GameState previewState,
            GameStateView view,
            InteractionView request,
            int playerId,
            out Dictionary<string, List<EffectSpec>> optionSpecsById)
        {
            optionSpecsById = new Dictionary<string, List<EffectSpec>>(StringComparer.Ordinal);
            if (registry == null || previewState == null || view == null || request == null || string.IsNullOrEmpty(request.OwnerEffectId))
                return false;

            EffectSpec allocSpec = null;
            if (registry.TryReadLiveNodeSpec(previewState, request.OwnerEffectId, out var liveSpec) &&
                liveSpec != null &&
                liveSpec.EffectTypeId == AllocationEffects.TypeId &&
                liveSpec.AllocationOptions != null &&
                liveSpec.AllocationOptions.Count > 0 &&
                liveSpec.NestedEffectGroups != null &&
                liveSpec.NestedEffectGroups.Count > 0)
            {
                allocSpec = liveSpec;
            }
            else if (TryResolveOwningSpecsFromView(registry, previewState, view, request.OwnerEffectId, playerId, out var owningSpecs, out _))
            {
                var matched = LocateSubSpecForRequest(owningSpecs, request);
                if (matched != null &&
                    matched.EffectTypeId == AllocationEffects.TypeId &&
                    matched.AllocationOptions != null &&
                    matched.AllocationOptions.Count > 0 &&
                    matched.NestedEffectGroups != null &&
                    matched.NestedEffectGroups.Count > 0)
                {
                    allocSpec = matched;
                }
            }

            if (allocSpec == null ||
                allocSpec.AllocationOptions == null ||
                allocSpec.NestedEffectGroups == null ||
                allocSpec.AllocationOptions.Count != allocSpec.NestedEffectGroups.Count)
            {
                return false;
            }
            // 原子化校验：先写临时字典，严格校验无空分组、无重复 ID、且与 request.CandidateIds 集合完全一致，全部通过才提交结果
            var tempMap = new Dictionary<string, List<EffectSpec>>(StringComparer.Ordinal);
            for (int i = 0; i < allocSpec.AllocationOptions.Count; i++)
            {
                var opt = allocSpec.AllocationOptions[i];
                var grp = allocSpec.NestedEffectGroups[i];
                if (opt == null || string.IsNullOrEmpty(opt.Id) || grp == null || grp.Count == 0)
                    return false;
                if (tempMap.ContainsKey(opt.Id))
                    return false;
                tempMap[opt.Id] = grp;
            }
            if (request.CandidateIds != null && request.CandidateIds.Count > 0)
            {
                var reqIds = new HashSet<string>(
                    request.CandidateIds.Where(cid => !string.IsNullOrEmpty(cid)),
                    StringComparer.Ordinal);
                if (reqIds.Count != request.CandidateIds.Count || !reqIds.SetEquals(tempMap.Keys))
                    return false;
            }
            if (tempMap.Count == 0) return false;
            optionSpecsById = tempMap;
            return true;
        }

        public bool TryAnalyzeOpenChoiceBranch(
            EffectRegistry registry,
            GameState previewState,
            GameStateView view,
            InteractionView request,
            string candidateId,
            int playerId,
            int round,
            ValueProfileService valueProfile,
            out CandidateEffectSummary summary,
            double overflowActionValue = 10.0)
        {
            summary = null;
            if (registry == null || previewState == null || view == null || request == null ||
                string.IsNullOrEmpty(request.OwnerEffectId) || string.IsNullOrEmpty(candidateId))
                return false;

            if (!registry.TryReadLiveNodeSpec(previewState, request.OwnerEffectId, out var liveChoice) ||
                liveChoice == null ||
                liveChoice.EffectTypeId != LuaDomainEffectTypeIds.Choice ||
                liveChoice.NestedEffectGroups == null ||
                liveChoice.NestedEffectGroups.Count == 0)
                return false;

            int branchIdx = -1;
            var opts = GetProp(liveChoice.NormalizedArguments, "options");
            if (opts?.Kind == NormalizedValueKind.Array && opts.Items != null)
            {
                for (int i = 0; i < opts.Items.Count; i++)
                {
                    string optId = opts.Items[i]?.StringValue ?? opts.Items[i]?.ReferenceId ?? string.Empty;
                    if (string.Equals(optId, candidateId, StringComparison.Ordinal))
                    {
                        branchIdx = i;
                        break;
                    }
                }
            }
            if (branchIdx < 0 && request.CandidateIds != null)
            {
                branchIdx = request.CandidateIds.IndexOf(candidateId);
            }
            if (branchIdx < 0 || branchIdx >= liveChoice.NestedEffectGroups.Count)
                return false;

            var branchSpecs = liveChoice.NestedEffectGroups[branchIdx];
            if (branchSpecs == null) return false;

            bool isCleanup = IsCleanupLiveSubtree(previewState, view, request.OwnerEffectId);
            summary = AnalyzeSpecs(
                branchSpecs,
                view,
                playerId,
                round,
                valueProfile,
                isCleanupContext: isCleanup,
                defaultAsCost: false,
                cacheKey: string.Empty,
                sourceCategory: request.Kind,
                sourceDefinitionId: candidateId,
                effectRegistry: registry,
                previewState: previewState,
                ignoreCurrentAffordability: false,
                preserveDirectConditionNetValue: true,
                overflowActionValue: overflowActionValue);
            return summary != null && summary.CoverageLevel != ValuationCoverageLevel.Uncovered;
        }

        private static bool IsCleanupLiveSubtree(GameState state, GameStateView view, string effectId)
        {
            if (view?.Phase == GamePhase.Cleanup || state?.Phase == GamePhase.Cleanup)
                return true;
            if (state?.EffectRuntime?.EffectNodes == null || string.IsNullOrEmpty(effectId))
                return false;

            var visited = new HashSet<string>(StringComparer.Ordinal);
            string curId = effectId;
            for (int hop = 0; hop < 12 && !string.IsNullOrEmpty(curId) && visited.Add(curId); hop++)
            {
                var node = state.EffectRuntime.EffectNodes.FirstOrDefault(n =>
                    n != null && string.Equals(n.EffectId, curId, StringComparison.Ordinal));
                if (node == null) break;
                if (node.EffectTypeId == CharacterContentEffectExecutor.CleanupOfferTypeId ||
                    node.EffectTypeId == CleanupSourceInvocationExecutor.TypeId ||
                    node.EffectTypeId == CleanupObligation.InvokeType)
                    return true;
                curId = node.ParentEffectId;
            }
            return false;
        }

        private static bool TryResolveParentActionInvocation(
            GameState state,
            string effectId,
            out AbilityActionInvocation invocation)
        {
            invocation = null;
            if (state?.EffectRuntime?.EffectNodes == null ||
                state.EffectRuntime.AbilityActionInvocations == null ||
                string.IsNullOrEmpty(effectId))
                return false;

            var node = state.EffectRuntime.EffectNodes.FirstOrDefault(n =>
                n != null && string.Equals(n.EffectId, effectId, StringComparison.Ordinal));
            if (node == null || string.IsNullOrEmpty(node.ParentEffectId))
                return false;

            var parent = state.EffectRuntime.EffectNodes.FirstOrDefault(n =>
                n != null && string.Equals(n.EffectId, node.ParentEffectId, StringComparison.Ordinal));
            if (parent == null ||
                (parent.EffectTypeId != AbilityActionExecutor.TypeId &&
                 parent.EffectTypeId != AbilityActionExecutor.DirectTypeId))
                return false;

            invocation = state.EffectRuntime.AbilityActionInvocations.FirstOrDefault(inv =>
                inv != null && string.Equals(inv.OwnerEffectId, parent.EffectId, StringComparison.Ordinal) &&
                inv.SourceRef != null && !string.IsNullOrEmpty(inv.ActionId));
            return invocation != null;
        }

        private sealed class AnalysisContext
        {
            public GameStateView View;
            public PlayerStateView SelfPlayer;
            public int SelfPlayerId;
            public int Round;
            public ValueProfileService ValueProfile;
            public bool IsCleanupContext;
            public bool DefaultAsCost;
            public int VirtualSupplyRemaining;
            public int VirtualCompanySupplyRemaining;
            public CompanyInfluenceBoardFacts CompanyFacts;
            public EffectRegistry EffectRegistry;
            public GameState PreviewState;
            public bool IgnoreCurrentAffordability;
            public bool PreserveDirectConditionNetValue;
            public AssetDelta PendingCostDelta;
            public IMapQueryService MapQuery;
            public double OverflowActionValue = 10.0;
            public bool OuterConsumesMainAction;
            public int ConsumedOuterMainActionSlots;
            public int ExtraOccupiedBoardSlots;
            public string ExcludeFacilityItemId = string.Empty;
            public string SourceDefinitionId = string.Empty;
            public int SwitchDepartmentLevelOverride = -1;
            public int DepartmentRecursionDepth;
            public bool HasSupplyRefreshInContext;
            public int SeenUnboundCityMoveCount;
            public Dictionary<string, int> PinnedLocationPlacements = new Dictionary<string, int>(StringComparer.Ordinal);
            public HashSet<string> ActiveContinuationKeys = new HashSet<string>(StringComparer.Ordinal);
        }

        private static bool TryConsumeAsBonusAction(bool innerConsumeMain, AnalysisContext ctx)
        {
            if (innerConsumeMain) return false;
            if (ctx.OuterConsumesMainAction && ctx.ConsumedOuterMainActionSlots == 0)
            {
                // 外层特殊行动本身已经支付过 1 次主要行动额度，其体内第一条主行动属于 1 换 1 本体，不重复记作额外补动
                ctx.ConsumedOuterMainActionSlots = 1;
                return false;
            }
            return true;
        }

        private CandidateEffectSummary EvaluateSingleSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var s = new CandidateEffectSummary { CoverageLevel = ValuationCoverageLevel.Full };
            if (spec == null) return s;

            if (depth > MaxRecursionDepth)
            {
                hasUncovered = true;
                s.CoverageLevel = ValuationCoverageLevel.Partial;
                s.CoverageGaps.Add("recursion_depth_limit:" + spec.EffectTypeId);
                return s;
            }

            string typeId = spec.EffectTypeId ?? string.Empty;
            var args = spec.NormalizedArguments;
            bool hasContinuation = !string.IsNullOrEmpty(spec.CompletionHandlerId);
            bool continuationHandledByPreview = false;

            // 1. 条件式（effect.flow.condition）
            if (typeId == EffectTypeIds.Condition)
            {
                return EvaluateConditionSpec(spec, ctx, depth, out quantified, out hasUncovered);
            }

            // 2. 分支选择式（effect.flow.choice）— 串入同一 if/else-if 链避免落入兜底 else，同时流向 CompletionHandlerId 与 Children
            else if (typeId == LuaDomainEffectTypeIds.Choice)
            {
                s = EvaluateChoiceSpec(spec, ctx, depth, out quantified, out hasUncovered);
            }

            // 3. 有序次数分配（effect.flow.allocate_effects）
            else if (typeId == AllocationEffects.TypeId)
            {
                return EvaluateAllocationSpec(spec, ctx, depth, out quantified, out hasUncovered);
            }

            // 4. 收尾包装节点（effect.character.content.cleanup_offer）
            else if (typeId == CharacterContentEffectExecutor.CleanupOfferTypeId)
            {
                if (spec.NestedEffectGroups != null && spec.NestedEffectGroups.Count > 0)
                {
                    var prevCleanup = ctx.IsCleanupContext;
                    ctx.IsCleanupContext = true;
                    try
                    {
                        return EvaluateSpecList(spec.NestedEffectGroups[0], ctx, depth + 1, out quantified, out hasUncovered);
                    }
                    finally
                    {
                        ctx.IsCleanupContext = prevCleanup;
                    }
                }
                return s;
            }

            // 5. 资源获取 / 支付 / 对手资源 / 分数增减 / 资源兑换
            else if (typeId == ResourceEffectTypeIds.Gain)
            {
                int targetPid = ReadPlayerArg(args, "executingPlayer", ReadPlayerArg(args, "player", ctx.SelfPlayerId));
                int amount = ReadInt(args, "amount", 0);
                if (TryParseResourceType(ReadString(args, "resourceType"), out var rt) && amount != 0)
                {
                    int signed = ctx.DefaultAsCost ? -Math.Abs(amount) : amount;
                    if (targetPid == ctx.SelfPlayerId)
                    {
                        s.SelfDelta.AddResource(rt, signed);
                        quantified = true;
                    }
                    else if (targetPid > 0)
                    {
                        AddOpponentDelta(s, targetPid, d => d.AddResource(rt, signed));
                        quantified = true;
                    }
                }
            }
            else if (typeId == ResourceEffectTypeIds.GainOpponents)
            {
                int amount = ReadInt(args, "amount", 0);
                if (TryParseResourceType(ReadString(args, "resourceType"), out var rt) && amount != 0 && ctx.View?.Players != null)
                {
                    foreach (var pl in ctx.View.Players)
                    {
                        if (pl == null || pl.PlayerId == ctx.SelfPlayerId) continue;
                        AddOpponentDelta(s, pl.PlayerId, d => d.AddResource(rt, amount));
                    }
                    quantified = true;
                }
            }
            else if (typeId == ResourceEffectTypeIds.Pay)
            {
                s.IsExchange = true;
                var costNode = GetProp(args, "cost");
                if (costNode?.Kind == NormalizedValueKind.Object && costNode.Properties != null && costNode.Properties.Count > 0)
                {
                    foreach (var p in costNode.Properties)
                    {
                        if (TryParseResourceType(p.Name, out var rt) && p.Value?.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                        {
                            s.SelfDelta.AddResource(rt, -(int)p.Value.IntegerValue);
                            quantified = true;
                        }
                    }
                }
                if (ResourcePaymentDemandParser.IsTotal(args))
                {
                    int totalAmt = ReadInt(args, "amount", 0);
                    var allowed = GetProp(args, "allowedResourceTypes");
                    if (totalAmt > 0 && allowed?.Kind == NormalizedValueKind.Array && allowed.Items != null)
                    {
                        ApplyFlexibleBasicCost(s.SelfDelta, totalAmt, allowed.Items, ctx);
                        quantified = true;
                    }
                }
                else
                {
                    int amount = ReadInt(args, "amount", 0);
                    if (TryParseResourceType(ReadString(args, "resourceType"), out var rt) && amount > 0)
                    {
                        s.SelfDelta.AddResource(rt, -amount);
                        quantified = true;
                    }
                }
            }
            else if (typeId == ResourceEffectTypeIds.GainScore)
            {
                int targetPid = ReadPlayerArg(args, "executingPlayer", ReadPlayerArg(args, "player", ctx.SelfPlayerId));
                int amount = ReadInt(args, "amount", 0);
                int signed = ctx.DefaultAsCost ? -Math.Abs(amount) : amount;
                if (targetPid == ctx.SelfPlayerId)
                {
                    s.SelfDelta.Score += signed;
                    quantified = true;
                }
                else if (targetPid > 0)
                {
                    AddOpponentDelta(s, targetPid, d => d.Score += signed);
                    quantified = true;
                }
            }
            else if (typeId == LuaDomainEffectTypeIds.LoseScore)
            {
                int targetPid = ReadPlayerArg(args, "player", ReadPlayerArg(args, "targetPlayer", ctx.SelfPlayerId));
                int amount = Math.Abs(ReadInt(args, "amount", 0));
                if (targetPid == ctx.SelfPlayerId)
                {
                    s.SelfDelta.Score -= amount;
                    quantified = true;
                }
                else if (targetPid > 0)
                {
                    AddOpponentDelta(s, targetPid, d => d.Score -= amount);
                    quantified = true;
                }
            }
            else if (typeId == ResourceLossEffectExecutor.TypeId)
            {
                int targetPid = ReadPlayerArg(args, "targetPlayer", ctx.SelfPlayerId);
                int amount = Math.Abs(ReadInt(args, "amount", 0));
                if (TryParseResourceType(ReadString(args, "resourceType"), out var rt) && amount > 0)
                {
                    if (targetPid == ctx.SelfPlayerId)
                    {
                        s.SelfDelta.AddResource(rt, -amount);
                        quantified = true;
                    }
                    else if (targetPid > 0)
                    {
                        AddOpponentDelta(s, targetPid, d => d.AddResource(rt, -amount));
                        quantified = true;
                    }
                }
            }
            else if (typeId == ResourceExchangeFlow.TypeId)
            {
                s.IsExchange = true;
                if (TryParseResourceType(ReadString(args, "resourceType"), out var fromType) &&
                    TryParseResourceType(ReadString(args, "receiveResourceType"), out var toType))
                {
                    int rate = Math.Max(1, ReadInt(args, "rate", 1));
                    int stock = ctx.IgnoreCurrentAffordability ? 3 : (ctx.SelfPlayer?.Resources?.Get(fromType) ?? 1);
                    int estUnits = Math.Min(stock, 3);
                    if (estUnits > 0)
                    {
                        s.SelfDelta.AddResource(fromType, -estUnits);
                        s.SelfDelta.AddResource(toType, estUnits * rate);
                    }
                    else
                    {
                        s.SelfDelta.AddResource(fromType, -1);
                        s.SelfDelta.AddResource(toType, rate);
                    }
                    quantified = true;
                }
            }
            else if (typeId == LuaDomainEffectTypeIds.ResourceSell)
            {
                s.IsExchange = true;
                s.MechanismScoreBonus += EstimateBestResourceSaleGain(ctx);
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.ResourceDiscount)
            {
                int disc = Math.Max(1, ReadInt(args, "amount", 1));
                double discUnit = ctx.ValueProfile.Profile?.FormulaTuning?.ResourceDiscountUnitValue ?? 3.0;
                s.MechanismScoreBonus += disc * discUnit;
                quantified = true;
            }
            else if (typeId == ContentPrimitiveEffectExecutor.ChooseResources)
            {
                int amt = Math.Max(1, ReadInt(args, "amount", ReadInt(args, "count", 1)));
                var bestType = PickHighestValueAllowedResource(args, ctx);
                s.SelfDelta.AddResource(bestType, ctx.DefaultAsCost ? -amt : amt);
                quantified = true;
            }

            // 6. 影响力操作
            else if (typeId == InfluenceEffectTypeIds.PlaceInfluence)
            {
                int count = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                var ownerObj = GetProp(args, "ownerSubject");
                string subjType = ownerObj?.Kind == NormalizedValueKind.Object ? ReadString(ownerObj, "subjectType") : "player";
                if (string.IsNullOrEmpty(subjType) && ownerObj?.Kind == NormalizedValueKind.Object)
                    subjType = ReadString(ownerObj, "kind");
                if (string.IsNullOrEmpty(subjType) || string.Equals(subjType, "player", StringComparison.OrdinalIgnoreCase))
                {
                    if (ctx.DefaultAsCost)
                    {
                        s.SelfDelta.PlaceInfluenceCount -= count;
                    }
                    else
                    {
                        string targetLocId = ReadString(args, "targetLocationId");
                        if (string.IsNullOrEmpty(targetLocId)) targetLocId = ReadString(args, "locationId");
                        int capLimited = count;
                        if (!string.IsNullOrEmpty(targetLocId) && !ctx.IgnoreCurrentAffordability && ctx.View?.Map != null)
                        {
                            var mqLoc = ResolveMapQuery(ctx);
                            var locDef = mqLoc?.Map?.Locations?.FirstOrDefault(l => l != null && string.Equals(l.LocationId, targetLocId, StringComparison.Ordinal));
                            if (locDef != null)
                            {
                                int existing = ctx.View.Map.Influences?.Count(inf => inf != null && string.Equals(inf.LocationId, targetLocId, StringComparison.Ordinal)) ?? 0;
                                ctx.PinnedLocationPlacements.TryGetValue(targetLocId, out int alreadyPinned);
                                int freeSlots = Math.Max(0, locDef.InfluenceSlotCount - existing - alreadyPinned);
                                capLimited = Math.Min(count, freeSlots);
                            }
                        }

                        int usable = Math.Min(capLimited, Math.Max(0, ctx.VirtualSupplyRemaining));
                        ctx.VirtualSupplyRemaining = Math.Max(0, ctx.VirtualSupplyRemaining - usable);
                        s.SelfDelta.PlaceInfluenceCount += usable;
                        if (!string.IsNullOrEmpty(targetLocId) && usable > 0)
                        {
                            ctx.PinnedLocationPlacements.TryGetValue(targetLocId, out int curPin);
                            ctx.PinnedLocationPlacements[targetLocId] = curPin + usable;
                        }
                    }
                    quantified = true;
                }
                else
                {
                    // 非玩家共享/公司标记（如岩蹄安保影响力或 DIY 阵营标记）
                    string companyId = ReadString(ownerObj, "definitionId");
                    if (string.IsNullOrEmpty(companyId)) companyId = ReadString(ownerObj, "instanceId");
                    if (string.IsNullOrEmpty(companyId)) companyId = ReadString(ownerObj, "companyId");
                    var ftComp = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                    var facts = ctx.CompanyFacts ?? InspectCompanyInfluenceBoard(ctx.View, ctx.SelfPlayerId, ftComp);
                    int usable = Math.Min(count, Math.Max(0, ctx.VirtualCompanySupplyRemaining));
                    ctx.VirtualCompanySupplyRemaining = Math.Max(0, ctx.VirtualCompanySupplyRemaining - usable);
                    s.CompanyPlaceInfluenceCount += usable;
                    if (usable > 0)
                    {
                        double sharedVal = 0.0;
                        bool hasSharedMarkerVal = !string.IsNullOrEmpty(companyId) &&
                                                  ctx.ValueProfile.TryGetSpecialMarkerValue(companyId, ctx.Round, out sharedVal);
                        double sharedPlaceRatio = ftComp.SharedCompanyInfluencePlaceRatio;
                        double baseUnit = hasSharedMarkerVal
                            ? sharedVal
                            : ctx.ValueProfile.GetEffectValue("influence.place", ctx.Round) * sharedPlaceRatio;
                        double harmWeight = Math.Max(0.0, ctx.ValueProfile.Profile?.OpponentHarmWeight ?? ftComp.OpponentHarmWeight);
                        double unitFactor;
                        if (facts.SelfHasContract)
                        {
                            unitFactor = facts.OpponentContractHolders.Count > 0 ? ftComp.CompanyPlaceSharedContractMult : 1.00;
                        }
                        else if (facts.RemainingContractsInPool > 0)
                        {
                            double prospect = facts.SelfContractProspectWeight;
                            double oppLeak = facts.OpponentContractHolders.Count > 0 ? (ftComp.CompanyPlaceOppLeakScale * harmWeight) : 0.0;
                            unitFactor = (ftComp.CompanyPlaceProspectBase + ftComp.CompanyPlaceProspectSlope * prospect) - oppLeak;
                        }
                        else
                        {
                            // 终身安保合约已全被对手拿走，再往场上放岩蹄标记只帮对手加区控与采集
                            unitFactor = facts.OpponentContractHolders.Count > 0 ? (-ftComp.CompanyPlaceFeedOppPenalty * harmWeight) : 0.0;
                        }
                        s.MechanismScoreBonus += usable * baseUnit * unitFactor;
                    }
                    quantified = true;
                }
            }
            else if (typeId == InfluenceEffectTypeIds.RemoveInfluence)
            {
                int count = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                string filter = ReadString(args, "subjectFilter");
                bool isSelfTarget = string.Equals(filter, "self", StringComparison.OrdinalIgnoreCase);
                if (!isSelfTarget && string.Equals(filter, string.Empty, StringComparison.Ordinal))
                {
                    string targetInfId = ReadRefOrString(args, "targetInfluence");
                    if (!string.IsNullOrEmpty(targetInfId) && ctx.View?.Map?.Influences != null)
                    {
                        var inf = ctx.View.Map.Influences.FirstOrDefault(i => i != null && string.Equals(i.InfluenceId, targetInfId, StringComparison.Ordinal));
                        if (inf != null && inf.PlayerId == ctx.SelfPlayerId) isSelfTarget = true;
                    }
                }

                if (isSelfTarget)
                {
                    if (ctx.IsCleanupContext)
                        s.SelfDelta.DelayedRemoveOwnInfluenceCount += count;
                    else
                        s.SelfDelta.RemoveOwnInfluenceCount += count;
                    quantified = true;
                }
                else
                {
                    int oppCount = ctx.IgnoreCurrentAffordability
                        ? count
                        : (ctx.View?.Map?.Influences != null
                            ? ctx.View.Map.Influences.Count(i => i != null && i.PlayerId > 0 && i.PlayerId != ctx.SelfPlayerId)
                            : count);
                    int ownCount = ctx.IgnoreCurrentAffordability
                        ? count
                        : (ctx.View?.Map?.Influences != null
                            ? ctx.View.Map.Influences.Count(i => i != null && i.PlayerId == ctx.SelfPlayerId)
                            : 0);
                    int takeOpp = Math.Min(count, oppCount);
                    if (takeOpp > 0)
                    {
                        s.SelfDelta.RemoveInfluenceCount += takeOpp;
                    }
                    if (!spec.AllowDecline && count > takeOpp && ownCount > 0 &&
                        !string.Equals(filter, "opponent", StringComparison.OrdinalIgnoreCase))
                    {
                        int forcedOwn = Math.Min(count - takeOpp, ownCount);
                        if (ctx.IsCleanupContext)
                            s.SelfDelta.DelayedRemoveOwnInfluenceCount += forcedOwn;
                        else
                            s.SelfDelta.RemoveOwnInfluenceCount += forcedOwn;
                    }
                    quantified = true;
                }
            }
            else if (typeId == InfluenceEffectTypeIds.ReplaceInfluence)
            {
                int count = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                string filter = ReadString(args, "subjectFilter");
                if (string.Equals(filter, "self", StringComparison.OrdinalIgnoreCase))
                {
                    // 替换自己的影响力不等于替换对手；保底视为 0~微调（帮派循环由第三层叠加）
                    s.MechanismScoreBonus += 1.0 * count;
                }
                else
                {
                    int effectiveCount = count;
                    if (!ctx.IgnoreCurrentAffordability &&
                        string.Equals(filter, "opponent", StringComparison.OrdinalIgnoreCase) &&
                        ctx.View?.Map?.Influences != null)
                    {
                        int oppCount = ctx.View.Map.Influences.Count(i => i != null && i.PlayerId > 0 && i.PlayerId != ctx.SelfPlayerId);
                        effectiveCount = Math.Min(count, oppCount);
                    }
                    int usable = Math.Min(effectiveCount, Math.Max(0, ctx.VirtualSupplyRemaining));
                    ctx.VirtualSupplyRemaining = Math.Max(0, ctx.VirtualSupplyRemaining - usable);
                    s.SelfDelta.ReplaceInfluenceCount += usable;
                    if (effectiveCount > usable)
                    {
                        s.SelfDelta.RemoveInfluenceCount += (effectiveCount - usable);
                    }
                }
                quantified = true;
            }
            else if (typeId == InfluenceEffectTypeIds.MoveInfluence)
            {
                int count = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                if (IsCompanyOnlyMoveSpec(args, ctx.View))
                {
                    var ftMove = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                    var facts = ctx.CompanyFacts ?? InspectCompanyInfluenceBoard(ctx.View, ctx.SelfPlayerId, ftMove);
                    int onBoard = facts.OnBoardCompanyCount + Math.Max(0, s.CompanyPlaceInfluenceCount);
                    int usable = ctx.IgnoreCurrentAffordability ? count : Math.Min(count, onBoard);
                    if (usable > 0)
                    {
                        s.CompanyMoveInfluenceCount += usable;
                        double moveRef = ctx.ValueProfile.GetEffectValue("influence.move", ctx.Round);
                        double sharedRatio = ftMove.SharedCompanyInfluencePlaceRatio;
                        double moveScale = (facts.SelfHasContract || facts.OpponentContractHolders.Count > 0)
                            ? ftMove.CompanyMoveActiveScale
                            : (facts.RemainingContractsInPool > 0
                                ? (ftMove.CompanyMoveProspectBase + ftMove.CompanyMoveProspectSlope * facts.SelfContractProspectWeight)
                                : ftMove.CompanyMoveNoContractScale);
                        s.MechanismScoreBonus += usable * moveRef * sharedRatio * moveScale;
                    }
                }
                else
                {
                    s.SelfDelta.MoveInfluenceCount += count;
                }
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.PlaceRoad)
            {
                s.SelfDelta.PlaceInfluenceCount += 1;
                quantified = true;
            }
            else if (typeId == ContentPrimitiveEffectExecutor.ClearRouteRoad)
            {
                EvaluateClearRouteRoadSpec(args, ctx, s);
                quantified = true;
            }

            // 7. 设施、城市移动、探索、收集、主行动
            else if (typeId == FacilityEntryEffectTypeIds.Build)
            {
                string payMode = ReadString(args, "paymentMode", "auto");
                bool consumeMain = ReadBool(args, "consumeMainAction", false);
                if (string.Equals(payMode, "free", StringComparison.OrdinalIgnoreCase))
                {
                    if (HasFreeFacilityBuildSlot(ctx))
                    {
                        s.SelfDelta.BuildFacilityCount += 1;
                        double bestFreeGross = EvaluateBestFreeBuildGrossValue(ctx);
                        if (TryConsumeAsBonusAction(consumeMain, ctx))
                        {
                            s.ExtraActionCount += 1;
                            s.MechanismScoreBonus += Math.Max(0.0, bestFreeGross - ctx.OverflowActionValue);
                        }
                        else
                        {
                            s.MechanismScoreBonus += bestFreeGross;
                        }
                    }
                }
                else
                {
                    EvaluateUnfreeBuildSpec(args, payMode, consumeMain, ctx, s);
                }
                if (consumeMain) s.ConsumesMainAction = true;
                quantified = true;
            }
            else if (typeId == FacilityEntryEffectTypeIds.Activate ||
                     typeId == ContentPrimitiveEffectExecutor.ActivateFacilityEntry)
            {
                string targetInstId = ReadRefOrString(args, "instanceId");
                string targetDefId = ReadRefOrString(args, "facilityId");
                int? targetSlot = null;
                if (!string.IsNullOrEmpty(targetInstId))
                {
                    var builtView = ctx.View?.Map?.Facilities?.FirstOrDefault(f =>
                        f != null && string.Equals(f.ContentInstanceId, targetInstId, StringComparison.Ordinal));
                    if (builtView != null)
                    {
                        if (string.IsNullOrEmpty(targetDefId)) targetDefId = builtView.FacilityCardId;
                        if (builtView.CityBoardSlotIndex >= 0) targetSlot = builtView.CityBoardSlotIndex;
                    }
                    if (string.IsNullOrEmpty(targetDefId) && ctx.PreviewState != null)
                    {
                        var facDef = FacilityCardDatabase.Get(ctx.PreviewState, targetInstId);
                        if (facDef != null) targetDefId = facDef.FacilityId;
                    }
                    if (string.IsNullOrEmpty(targetDefId) && ctx.View?.ItemZones?.Items != null)
                    {
                        var itemView = ctx.View.ItemZones.Items.FirstOrDefault(it =>
                            it != null && string.Equals(it.ItemId, targetInstId, StringComparison.Ordinal));
                        if (itemView != null && !string.IsNullOrEmpty(itemView.DefinitionId))
                            targetDefId = itemView.DefinitionId;
                    }
                }

                string contKey = "fac_act:" + (string.IsNullOrEmpty(targetInstId) ? targetDefId : targetInstId);
                if (!string.IsNullOrEmpty(targetDefId) &&
                    ctx.EffectRegistry != null &&
                    ctx.PreviewState != null &&
                    ctx.ActiveContinuationKeys.Add(contKey))
                {
                    try
                    {
                        if (ctx.EffectRegistry.TryPreviewFacilityEntrySpecs(ctx.PreviewState, ctx.SelfPlayerId, targetDefId, out var actSpecs, targetSlot))
                        {
                            if (actSpecs != null && actSpecs.Count > 0)
                            {
                                var child = EvaluateSpecList(actSpecs, ctx, depth + 1, out bool cq, out bool cunc);
                                MergeSummary(s, child);
                                quantified = cq;
                                hasUncovered = cunc;
                            }
                            else
                            {
                                quantified = true;
                            }
                        }
                        else
                        {
                            hasUncovered = true;
                            s.CoverageGaps.Add("facility_activate_preview_failed:" + targetDefId);
                        }
                    }
                    finally
                    {
                        ctx.ActiveContinuationKeys.Remove(contKey);
                    }
                }
                else
                {
                    hasUncovered = true;
                    s.CoverageGaps.Add("facility_activate_unresolved:" + (string.IsNullOrEmpty(targetDefId) ? targetInstId : targetDefId));
                }
            }
            else if (typeId == CityMoveEffectTypeIds.Move)
            {
                string targetPolicy = ReadString(args, "targetPolicy", "standard");
                if (!ctx.IgnoreCurrentAffordability &&
                    (string.Equals(targetPolicy, "explored", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(targetPolicy, "explored_own_influence", StringComparison.OrdinalIgnoreCase)))
                {
                    var mqPolicy = ResolveMapQuery(ctx);
                    string selfCityId = ctx.SelfPlayer?.CityLocationId ?? string.Empty;
                    var otherCityIds = new HashSet<string>(StringComparer.Ordinal);
                    if (ctx.View?.Players != null)
                    {
                        foreach (var p in ctx.View.Players)
                        {
                            if (p != null && p.PlayerId != ctx.SelfPlayerId && !string.IsNullOrEmpty(p.CityLocationId))
                                otherCityIds.Add(p.CityLocationId);
                        }
                    }
                    bool requireOwnInf = string.Equals(targetPolicy, "explored_own_influence", StringComparison.OrdinalIgnoreCase);
                    var ownInfLocs = requireOwnInf
                        ? new HashSet<string>(
                            ctx.View?.Map?.Influences?
                                .Where(i => i != null && i.PlayerId == ctx.SelfPlayerId && !string.IsNullOrEmpty(i.LocationId))
                                .Select(i => i.LocationId) ?? Enumerable.Empty<string>(),
                            StringComparer.Ordinal)
                        : null;
                    bool hasLegalPolicyDest = false;
                    if (ctx.View?.Map?.ResourceTokens != null)
                    {
                        foreach (var tok in ctx.View.Map.ResourceTokens)
                        {
                            string locId = tok?.LocationId;
                            if (string.IsNullOrEmpty(locId) ||
                                string.Equals(locId, selfCityId, StringComparison.Ordinal) ||
                                otherCityIds.Contains(locId))
                            {
                                continue;
                            }
                            if (requireOwnInf && !ownInfLocs.Contains(locId))
                                continue;
                            if (mqPolicy?.Map?.Locations != null)
                            {
                                var locDef = mqPolicy.Map.Locations.FirstOrDefault(l =>
                                    l != null && string.Equals(l.LocationId, locId, StringComparison.Ordinal));
                                if (locDef == null || !locDef.CanDockCity)
                                    continue;
                                if (locDef.IsRedZone && ctx.Round < 4)
                                    continue;
                            }
                            hasLegalPolicyDest = true;
                            break;
                        }
                    }
                    if (!hasLegalPolicyDest)
                    {
                        // 地图上不存在满足 explored / explored_own_influence 策略的合法移城落点：分支不可执行
                        s.MechanismScoreBonus -= 15.0;
                        quantified = true;
                        return s;
                    }
                }

                bool waive = ReadBool(args, "waiveBaseCost", false) ||
                             string.Equals(ReadString(args, "costPolicy"), "waived", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(ReadString(args, "movementMode"), "free", StringComparison.OrdinalIgnoreCase);
                bool consumeMain = ReadBool(args, "consumeMainAction", false);
                int moveSeq = ++ctx.SeenUnboundCityMoveCount;
                s.UnboundCityMoveCount += 1;
                if (string.Equals(spec.CompletionHandlerId, "city-styles.composite.after_move", StringComparison.Ordinal))
                {
                    s.HasTraversedRoutePlacement = true;
                }

                double moveUtilityFactor = 1.0;
                if (!ctx.IgnoreCurrentAffordability && ctx.SelfPlayer != null && !string.IsNullOrEmpty(ctx.SelfPlayer.CityLocationId))
                {
                    var mqMove = ResolveMapQuery(ctx);
                    if (mqMove?.Map?.Locations != null)
                    {
                        var curCityDef = mqMove.Map.Locations.FirstOrDefault(l =>
                            l != null && string.Equals(l.LocationId, ctx.SelfPlayer.CityLocationId, StringComparison.Ordinal));
                        var revealedLocs = new HashSet<string>(
                            ctx.View?.Map?.ResourceTokens?.Where(t => t != null && !string.IsNullOrEmpty(t.LocationId)).Select(t => t.LocationId)
                            ?? Enumerable.Empty<string>(),
                            StringComparer.Ordinal);
                        int unrevAdj = 0;
                        bool anyAdjCloserToUnrevRed = false;
                        int totalUnrevOnMap = mqMove.Map.Locations.Count(l => l != null && l.CanDockCity && !revealedLocs.Contains(l.LocationId));
                        int totalUnrevRed = mqMove.Map.Locations.Count(l => l != null && l.IsRedZone && !revealedLocs.Contains(l.LocationId));
                        try
                        {
                            foreach (var adj in mqMove.GetAdjacentLocations(ctx.SelfPlayer.CityLocationId))
                            {
                                if (adj == null || !adj.CanDockCity) continue;
                                if (!revealedLocs.Contains(adj.LocationId))
                                    unrevAdj++;
                                if (adj.IsRedZone && (curCityDef == null || !curCityDef.IsRedZone))
                                    anyAdjCloserToUnrevRed = true;
                            }
                        }
                        catch { }

                        var ftMv = ctx.ValueProfile.Profile?.FormulaTuning;
                        double redExh = ftMv?.CityMoveRedExhaustedFactor ?? 0.20;
                        double noTgt = ftMv?.CityMoveNoTargetFactor ?? 0.25;
                        double allRev = ftMv?.CityMoveAllRevealedFactor ?? 0.35;
                        if (curCityDef != null && curCityDef.IsRedZone && unrevAdj == 0)
                        {
                            moveUtilityFactor = moveSeq == 1 ? redExh : redExh * 0.25;
                        }
                        else if (unrevAdj == 0 && !anyAdjCloserToUnrevRed && totalUnrevRed == 0)
                        {
                            moveUtilityFactor = moveSeq == 1 ? noTgt : noTgt * 0.32;
                        }
                        else if (totalUnrevOnMap == 0)
                        {
                            moveUtilityFactor = moveSeq == 1 ? allRev : allRev * (0.10 / 0.35);
                        }
                        else if (moveSeq >= 2 && (totalUnrevOnMap <= 1 || (unrevAdj <= 1 && totalUnrevRed == 0)))
                        {
                            moveUtilityFactor = redExh;
                        }
                    }
                }

                if (ctx.VirtualSupplyRemaining > 0 && moveUtilityFactor >= 0.25)
                {
                    ctx.VirtualSupplyRemaining--;
                    s.SelfDelta.PlaceInfluenceCount += 1;
                }
                if (!waive) s.SelfDelta.OriginiumShard -= 2;
                if (TryConsumeAsBonusAction(consumeMain, ctx) && moveUtilityFactor >= 0.5)
                {
                    // 全回合不占主行动（或同动第 2+ 跳）的有效移城统一进入动数引擎，仅额外计入免路费差值
                    s.ExtraActionCount += 1;
                    s.BonusCityMoveCount += 1;
                    if (waive) s.MechanismScoreBonus += (ctx.ValueProfile.Profile?.FormulaTuning?.CityMoveWaiveCostBonus ?? 3.0);
                }
                else
                {
                    double movePlaceholder = ctx.ValueProfile.GetEffectValue("city.move", ctx.Round) * moveUtilityFactor;
                    s.MechanismScoreBonus += movePlaceholder;
                    s.CityMovePlaceholderAdded += movePlaceholder;
                }
                quantified = true;
            }
            else if (typeId == ExplorationEffectTypeIds.Explore)
            {
                bool consumeMain = ReadBool(args, "consumeMainAction", false);
                if (!TryFindMinExploreGoldToll(ctx, out int minGoldToll))
                {
                    // 地图上无任何可达或可负担路费的合法未探索点：探索分支不可执行
                    s.MechanismScoreBonus -= 15.0;
                    quantified = true;
                }
                else
                {
                    if (minGoldToll > 0)
                    {
                        s.SelfDelta.GoldVoucher -= minGoldToll;
                    }
                    s.UnboundExploreCount += 1;
                    if (ctx.VirtualSupplyRemaining > 0)
                    {
                        ctx.VirtualSupplyRemaining--;
                        s.SelfDelta.PlaceInfluenceCount += 1;
                    }
                    if (TryConsumeAsBonusAction(consumeMain, ctx))
                    {
                        // 全回合不占主行动（或同动第 2+ 次）的合法探索统一进入动数引擎，由 ExtraActionCount 与空间增量联合估价，不重复叠加固定奖励
                        s.ExtraActionCount += 1;
                    }
                    else
                    {
                        double flatExplore = ctx.ValueProfile.Profile?.FormulaTuning?.ExploreFlatMechanismValue ?? 8.0;
                        s.MechanismScoreBonus += flatExplore;
                        s.ExplorePlaceholderAdded += flatExplore;
                    }
                    quantified = true;
                }
            }
            else if (typeId == ResourceCollectionEffectExecutor.TypeId)
            {
                if (ctx.IgnoreCurrentAffordability || ctx.View?.Map == null)
                {
                    s.MechanismScoreBonus += ctx.ValueProfile.GetEffectValue("location.harvest", ctx.Round);
                }
                else
                {
                    EvaluateImmediateBoardHarvest(ctx, s);
                }
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.ExecuteMainAction ||
                     typeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions ||
                     typeId == LuaDomainEffectTypeIds.MainActionBuild ||
                     typeId == LuaDomainEffectTypeIds.MainActionDeploy ||
                     typeId == LuaDomainEffectTypeIds.MainActionDispatch ||
                     typeId == LuaDomainEffectTypeIds.MainActionMoveCity ||
                     typeId == LuaDomainEffectTypeIds.MainActionSpecial)
            {
                int grantCount = Math.Max(1, ReadInt(args, "count", ReadInt(args, "amount", 1)));
                bool isDeployOnly = typeId == LuaDomainEffectTypeIds.MainActionDeploy;
                bool isDispatchOnly = typeId == LuaDomainEffectTypeIds.MainActionDispatch;
                for (int gi = 0; gi < grantCount; gi++)
                {
                    bool isBonus = TryConsumeAsBonusAction(false, ctx);
                    if (isDeployOnly)
                    {
                        if (ctx.VirtualSupplyRemaining > 0)
                        {
                            ctx.VirtualSupplyRemaining--;
                            s.SelfDelta.PlaceInfluenceCount += 1;
                        }
                    }
                    else if (isDispatchOnly)
                    {
                        s.SelfDelta.MoveInfluenceCount += 1;
                    }
                    else if (isBonus)
                    {
                        // 免外层主行动槽的额外主要行动（如角色牌赠动、1 换 2 动多出的第 2+ 动）统一走动数计算引擎
                        s.ExtraActionCount += 1;
                    }
                    else
                    {
                        // 1 换 1 包装外层主行动本体（决策现场由 7c 按最优允许主行动毛分双向精确替换）
                        s.SelfDelta.MainActionCount += 1;
                        s.IncludesWholeActionBudget = true;
                    }
                }
                var allowedProp = GetProp(args, "allowedActionTypes");
                if (allowedProp?.Kind == NormalizedValueKind.Array && allowedProp.Items != null)
                {
                    foreach (var item in allowedProp.Items)
                    {
                        string actType = item?.Kind == NormalizedValueKind.String ? item.StringValue : string.Empty;
                        if (!string.IsNullOrEmpty(actType) && !s.AllowedWrappedMainActions.Contains(actType))
                            s.AllowedWrappedMainActions.Add(actType);
                    }
                }
                quantified = true;
            }

            // 8. 企业与干员特派 / 奖励 / 角色生命周期 / 样式
            else if (typeId == LuaDomainEffectTypeIds.UpgradeEnterprise ||
                     typeId == EnterpriseEffectExecutor.ChangeLevelTypeId ||
                     typeId == EnterpriseDistinctUpgradeFlow.TypeId)
            {
                bool isDistinctFlow = typeId == EnterpriseDistinctUpgradeFlow.TypeId;
                int levels = isDistinctFlow
                    ? ReadInt(args, "levels", ReadInt(args, "levelDelta", 1))
                    : ReadInt(args, "levels", ReadInt(args, "levelDelta", ReadInt(args, "count", 1)));
                int distinctCount = isDistinctFlow ? ReadInt(args, "count", 1) : 1;
                int targetPid = ResolveTargetPlayerArg(args, ctx.SelfPlayerId);
                if (levels > 0 && distinctCount > 0 && targetPid == ctx.SelfPlayerId)
                {
                    string singleEnt = ReadRefOrString(args, "enterpriseId");
                    if (string.IsNullOrEmpty(singleEnt)) singleEnt = ReadRefOrString(args, "enterpriseItemId");
                    int effectiveUpgradable = distinctCount;
                    if (!ctx.IgnoreCurrentAffordability && ctx.View != null)
                    {
                        var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(ctx.View, targetPid);
                        if (entStates.Count > 0)
                        {
                            var candIdsProp = GetProp(args, "enterpriseItemIds");
                            if (candIdsProp?.Kind == NormalizedValueKind.Array && candIdsProp.Items != null && candIdsProp.Items.Count > 0)
                            {
                                var allowedIds = new HashSet<string>(
                                    candIdsProp.Items.Select(x => x?.Kind == NormalizedValueKind.StableReference ? x.ReferenceId : x?.StringValue).Where(x => !string.IsNullOrEmpty(x)),
                                    StringComparer.Ordinal);
                                int upgradableInPool = entStates.Count(st =>
                                    st.Level < 5 && (allowedIds.Contains(st.ItemId) || allowedIds.Contains(st.DefId)));
                                effectiveUpgradable = Math.Min(distinctCount, upgradableInPool);
                            }
                            else if (!string.IsNullOrEmpty(singleEnt))
                            {
                                int matchedNonMax = entStates.Count(st => st.Level < 5 && (st.ItemId == singleEnt || st.DefId == singleEnt));
                                if (entStates.Any(st => st.ItemId == singleEnt || st.DefId == singleEnt))
                                    effectiveUpgradable = Math.Min(distinctCount, matchedNonMax);
                            }
                            else
                            {
                                effectiveUpgradable = Math.Min(distinctCount, entStates.Count(st => st.Level < 5));
                            }
                        }
                    }

                    if (effectiveUpgradable <= 0 && !ctx.IgnoreCurrentAffordability)
                    {
                        s.MechanismScoreBonus -= 35.0;
                    }
                    else
                    {
                        int addedSteps = levels * Math.Max(1, effectiveUpgradable);
                        s.SelfDelta.EnterpriseUpgradeCount += addedSteps;
                        if (!string.IsNullOrEmpty(singleEnt))
                        {
                            if (string.IsNullOrEmpty(s.TargetEnterpriseUpgradeId))
                                s.TargetEnterpriseUpgradeId = singleEnt;
                            s.TargetedEnterpriseUpgradeSteps[singleEnt] =
                                (s.TargetedEnterpriseUpgradeSteps.TryGetValue(singleEnt, out int prevSteps) ? prevSteps : 0) + addedSteps;
                        }
                    }
                }
                else if (typeId == EnterpriseEffectExecutor.ChangeLevelTypeId &&
                         levels < 0 &&
                         targetPid == ctx.SelfPlayerId &&
                         ctx.DepartmentRecursionDepth < 2)
                {
                    // 例如结构科 5 级：当前企业从 5 级降至 4 级并立即结算当前科室的 4 级到达奖励（同时重新腾出 4->5 升级格）
                    bool resolveArrival = ReadBool(args, "resolveArrivalReward", false);
                    string entRef = ReadRefOrString(args, "enterpriseItemId");
                    if (string.IsNullOrEmpty(entRef)) entRef = ReadRefOrString(args, "enterpriseId");
                    int curLv = !string.IsNullOrEmpty(entRef) && ctx.View != null
                        ? EnterpriseAndFacilityValuationService.GetPlayerEnterpriseLevel(ctx.View, targetPid, entRef)
                        : -1;
                    int impliedFromLv = EnterpriseAndFacilityValuationService.ExtractEnterpriseSpecialLevel(ctx.SourceDefinitionId, string.Empty);
                    int fromLv = curLv > 0 ? curLv : (impliedFromLv >= 2 ? impliedFromLv : 5);
                    if (ctx.IgnoreCurrentAffordability && impliedFromLv > fromLv)
                        fromLv = impliedFromLv;
                    int toLv = Math.Max(0, fromLv + levels);

                    if (resolveArrival && toLv >= 1 && ctx.EffectRegistry?.EnterpriseDefinitions != null && ctx.PreviewState != null)
                    {
                        string arrivalAbilityId = ResolveArrivalAbilityForNegativeLevelChange(ctx, entRef, toLv);
                        if (!string.IsNullOrEmpty(arrivalAbilityId) &&
                            !string.Equals(arrivalAbilityId, ctx.SourceDefinitionId, StringComparison.Ordinal) &&
                            TryPreviewCachedDepartmentOrSwitchSpecs(ctx.EffectRegistry, ctx.PreviewState, targetPid, entRef ?? string.Empty, arrivalAbilityId, out var arrSpecs) &&
                            arrSpecs != null && arrSpecs.Count > 0)
                        {
                            var arrSum = AnalyzeSpecs(
                                arrSpecs,
                                ctx.View,
                                targetPid,
                                ctx.Round,
                                ctx.ValueProfile,
                                isCleanupContext: ctx.IsCleanupContext,
                                defaultAsCost: false,
                                cacheKey: $"chg_lv_arr:{entRef}:{arrivalAbilityId}:r{ctx.Round}",
                                sourceCategory: "enterprise.arrival_reward",
                                sourceDefinitionId: arrivalAbilityId,
                                effectRegistry: ctx.EffectRegistry,
                                previewState: ctx.PreviewState,
                                ignoreCurrentAffordability: ctx.IgnoreCurrentAffordability,
                                preserveDirectConditionNetValue: ctx.PreserveDirectConditionNetValue,
                                mapQuery: ctx.MapQuery,
                                overflowActionValue: ctx.OverflowActionValue,
                                departmentRecursionDepth: ctx.DepartmentRecursionDepth + 1);
                            if (arrSum != null && arrSum.CoverageLevel != ValuationCoverageLevel.Uncovered)
                            {
                                MergeSummary(s, arrSum);
                            }
                        }
                        if (fromLv >= 5 && toLv == 4 && ctx.Round <= 7)
                        {
                            // 从满级 5 降回 4 不损失任何终局直分，且为剩余回合重新腾出再次冲 5 领高阶奖励的轨道容量
                            s.MechanismScoreBonus += 1.5 * Math.Max(0.25, (8.0 - ctx.Round) / 4.0);
                        }
                    }
                    else if (!resolveArrival && fromLv > toLv)
                    {
                        s.MechanismScoreBonus -= 2.5 * (fromLv - toLv);
                    }
                }
                quantified = true;
            }
            else if (typeId == EnterpriseEffectExecutor.UpgradeAllPlayersTypeId)
            {
                // 对称全员升级不按 3 名对手全额叠加扣分（避免把共享/对称推进压成严重负分），仅对领先威胁对手做温和折算
                s.SelfDelta.EnterpriseUpgradeCount += 1;
                s.MechanismScoreBonus -= (ctx.ValueProfile.Profile?.FormulaTuning?.EnterpriseUpgradeAllPlayersPenalty ?? 1.50);
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial)
            {
                s.SelfDelta.EnterpriseSpecialCount += 1;
                quantified = true;
            }
            else if (typeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId)
            {
                int levels = Math.Max(1, ReadInt(args, "levels", 1));
                s.SelfDelta.EnterpriseUpgradeCount += levels;
                s.SelfDelta.EnterpriseSpecialCount += 1;
                quantified = true;
            }
            else if (typeId == EnterpriseSpecialSelectionExecutor.ActivateAllTypeId)
            {
                s.SelfDelta.EnterpriseSpecialCount += 2;
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.SwitchDepartment)
            {
                EvaluateSwitchDepartmentSpec(args, ctx, s);
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.DispatchOperator || typeId == OperatorDispatchFlow.ReplaceTypeId)
            {
                double dispRef = ctx.ValueProfile.GetEffectValue("operator.dispatch", ctx.Round);
                var phase = ctx.View?.Phase ?? GamePhase.ActionRound1;
                double timeFactor = YC.AI.Strategic.StrategicContextService.GetOperatorDispatchTimeFactor(ctx.Round, phase, ctx.ValueProfile.Profile?.FormulaTuning);
                s.MechanismScoreBonus += dispRef * timeFactor;
                quantified = true;
            }
            else if (typeId == RewardAcquisitionFlow.TypeId || typeId == RewardGrantEffectExecutor.TypeId)
            {
                string role = ReadString(args, "poolRole");
                if (role == "contracts")
                {
                    var ftCt = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
                    var facts = ctx.CompanyFacts ?? InspectCompanyInfluenceBoard(ctx.View, ctx.SelfPlayerId, ftCt);
                    if (!facts.SelfHasContract && facts.RemainingContractsInPool > 0)
                    {
                        double baseContractVal = ctx.ValueProfile.TryGetSpecialMarkerValue(CompanyInfluenceRules.ContractDefinitionId, ctx.Round, out double contractVal)
                            ? contractVal
                            : ctx.ValueProfile.GetEffectValue("reward.contract", ctx.Round);
                        double remainRoundFrac = Math.Max(0.0, Math.Min(1.0, (8.0 - ctx.Round) / 7.0));
                        int stepsToL5 = facts.SelfStonehooveLevel >= 0 ? Math.Max(0, 5 - facts.SelfStonehooveLevel) : 5;
                        double expectedExtraSelf = (stepsToL5 > 0 ? 1.0 : 0.0) +
                            (facts.SelfStonehooveLevel <= 2 ? ftCt.CompanyContractExpectedSelfLowLvAdd : ftCt.CompanyContractExpectedSelfHighLvAdd) * remainRoundFrac;
                        double expectedExtraOpps = facts.CoPlayingOpponentCount * ftCt.CompanyContractExpectedOppCoPlayAdd * remainRoundFrac;
                        double expectedMarkers = Math.Min(8.0, facts.OnBoardCompanyCount + Math.Min(facts.CompanySupplyRemaining, expectedExtraSelf + expectedExtraOpps));
                        double mkBase = Math.Max(0.0, ftCt.CompanyContractMarkerScaleBase);
                        double mkCap = Math.Max(mkBase, ftCt.CompanyContractMarkerScaleCap);
                        double markerScale = Math.Max(mkBase, Math.Min(mkCap, mkBase + ftCt.CompanyContractMarkerScaleSlope * expectedMarkers));
                        double raceFactor = 1.0;
                        if (facts.RemainingContractsInPool == 1 && facts.SelfStonehooveLevel >= 0)
                        {
                            int maxNonHolderOppLv = facts.MaxNonHolderOpponentStonehooveLevel;
                            if (maxNonHolderOppLv >= facts.SelfStonehooveLevel + 2)
                                raceFactor = ftCt.CompanyContractRaceBehind2Factor;
                            else if (maxNonHolderOppLv >= facts.SelfStonehooveLevel + 1)
                                raceFactor = ftCt.CompanyContractRaceBehind1Factor;
                        }
                        s.MechanismScoreBonus += baseContractVal * markerScale * raceFactor;
                    }
                }
                else
                {
                    s.MechanismScoreBonus += ctx.ValueProfile.GetEffectValue("reward.honor", ctx.Round);
                }
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.SetCharacterDoubleUseRule)
            {
                int targetPid = ReadPlayerArg(args, "player", ctx.SelfPlayerId);
                bool grantEffective = true;
                if (!ctx.IgnoreCurrentAffordability && ctx.View != null)
                {
                    bool isStartPlayer = ctx.View.StartPlayerId == targetPid;
                    var targetPlayer = ctx.View.Players?.FirstOrDefault(p => p != null && p.PlayerId == targetPid);
                    bool noUsableCard = targetPlayer != null &&
                                        (targetPlayer.UsedCharacterThisRound ||
                                         !targetPlayer.HasCoveredCharacterCard ||
                                         targetPlayer.CharacterCardLockedThisTurn);
                    int curSeq = ctx.View.Round >= 1 && (ctx.View.Phase == GamePhase.ActionRound1 || ctx.View.Phase == GamePhase.ActionRound2)
                        ? (ctx.View.Round - 1) * 2 + (ctx.View.Phase == GamePhase.ActionRound2 ? 2 : 1)
                        : -1;
                    bool alreadyGranted = (curSeq > 0 && ctx.View.Effects != null && ctx.View.Effects.Any(e =>
                                               e != null &&
                                               e.PlayerId == targetPid &&
                                               e.EffectTypeId == LuaDomainEffectTypeIds.SetCharacterDoubleUseRule &&
                                               e.Status == EffectNodeStatus.Completed &&
                                               ReadInt(e.NormalizedArguments, "expiresActionRoundSequence", -1) == curSeq)) ||
                                          (ctx.View.CharacterUses != null && ctx.View.CharacterUses.Any(u =>
                                               u != null && u.ExecutingPlayerId == targetPid && u.DoubleUseGranted && !u.Finished));
                    if (isStartPlayer || noUsableCard || alreadyGranted)
                    {
                        grantEffective = false;
                    }
                }
                if (grantEffective)
                {
                    s.GrantsActionRoundCharacterDoubleUse = true;
                    s.ActionRoundDoubleUseFallbackAdded = true;
                    s.MechanismScoreBonus += (ctx.ValueProfile.Profile?.FormulaTuning?.CharacterDoubleUseGrantValue ?? 10.0);
                }
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.OpenPlayerTaskGroup)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
            }
            else if (typeId == LuaDomainEffectTypeIds.DeclareCityStyle || typeId == ContentLifecycleEffectExecutor.ReturnMarkerTypeId)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
            }
            else if (typeId == CityStyleMarkerReturnChoice.TypeId)
            {
                int targetPid = ReadPlayerArg(args, "player", ctx.SelfPlayerId);
                double lostChgPen = ctx.ValueProfile.Profile?.FormulaTuning?.CityStyleLostChargePenalty ?? 6.0;
                if (ctx.IgnoreCurrentAffordability)
                {
                    s.MechanismScoreBonus += ctx.DefaultAsCost ? -lostChgPen : lostChgPen;
                }
                else
                {
                    var targetPl = ctx.View?.Players?.FirstOrDefault(p => p != null && p.PlayerId == targetPid) ?? ctx.SelfPlayer;
                    var lv2WithMarkerUses = new List<int>();
                    if (targetPl?.DeclaredCityStyles != null)
                    {
                        foreach (var decl in targetPl.DeclaredCityStyles)
                        {
                            if (decl == null || string.IsNullOrEmpty(decl.MarkerArea) || string.IsNullOrEmpty(decl.CityStyleId))
                                continue;
                            int styleLv = ctx.PreviewState?.ContentDefinitions?.CityStyles?
                                .FirstOrDefault(cs => cs != null && string.Equals(cs.CityStyleId, decl.CityStyleId, StringComparison.Ordinal))?.Level ?? 0;
                            if (styleLv == 0 && YC.Domain.CityStyles.CityStyleDatabase.IsInitialized &&
                                YC.Domain.CityStyles.CityStyleDatabase.TryGet(decl.CityStyleId, out var csDef) && csDef != null)
                            {
                                styleLv = csDef.Level;
                            }
                            if (styleLv == 2)
                            {
                                lv2WithMarkerUses.Add(Math.Max(0, decl.RemainingSpecialActionUses));
                            }
                        }
                    }

                    bool hasAnyReturnable = lv2WithMarkerUses.Count > 0 ||
                                            (ctx.PreviewState != null && CityStyleMarkerReturn.Candidates(ctx.PreviewState, targetPid).Count > 0);
                    if (!hasAnyReturnable)
                    {
                        s.MechanismScoreBonus -= 35.0;
                    }
                    else
                    {
                        int minRemUses = lv2WithMarkerUses.Count > 0 ? lv2WithMarkerUses.Min() : 1;
                        if (minRemUses > 0)
                        {
                            s.MechanismScoreBonus -= minRemUses * lostChgPen;
                        }
                    }
                }
                quantified = true;
            }
            else if (typeId == ContentLifecycleEffectExecutor.RetireFacilityTypeId)
            {
                s.MechanismScoreBonus += ctx.ValueProfile.Profile?.StrategicTuning?.WildcardRetireSlotBonus ?? 4.0;
                quantified = true;
            }

            // 9. 物品 / 卡标 / 燃料方块转移、延迟收尾义务、数量选择转移、子动作调用与快速角色行动
            else if (typeId == CleanupObligation.ScheduleType)
            {
                string handlerRef = ReadString(args, "handlerRef");
                var contextArg = GetProp(args, "context");
                if (depth < MaxRecursionDepth &&
                    ctx.EffectRegistry != null &&
                    ctx.PreviewState != null &&
                    !string.IsNullOrEmpty(handlerRef) &&
                    ctx.EffectRegistry.TryPreviewAbilityBodyByHandlerRef(ctx.PreviewState, handlerRef, ctx.SelfPlayerId, spec.SourceId ?? string.Empty, contextArg, out var obSpecs) &&
                    obSpecs != null && obSpecs.Count > 0)
                {
                    bool prevCleanup = ctx.IsCleanupContext;
                    ctx.IsCleanupContext = true;
                    try
                    {
                        var obSum = EvaluateSpecList(obSpecs, ctx, depth + 1, out bool obQ, out bool obUnc);
                        if (obSum.SelfDelta.RemoveOwnInfluenceCount > 0)
                        {
                            obSum.SelfDelta.DelayedRemoveOwnInfluenceCount += obSum.SelfDelta.RemoveOwnInfluenceCount;
                            obSum.SelfDelta.RemoveOwnInfluenceCount = 0;
                        }
                        MergeSummary(s, obSum);
                        quantified |= obQ;
                        hasUncovered |= obUnc;
                    }
                    finally
                    {
                        ctx.IsCleanupContext = prevCleanup;
                    }
                }
                else
                {
                    s.SelfDelta.DelayedRemoveOwnInfluenceCount += 1;
                    quantified = true;
                }
            }
            else if (typeId == TransferCountChoiceFlow.TypeId || typeId == TransferCountChoiceFlow.SequenceTypeId)
            {
                EvaluateTransferCountSpec(spec, ctx, s, ref quantified, ref hasUncovered);
            }
            else if (typeId == AbilityActionExecutor.DirectTypeId || typeId == AbilityActionExecutor.TypeId)
            {
                EvaluateSubActionInvokeSpec(spec, ctx, depth, s, ref quantified, ref hasUncovered);
            }
            else if (typeId == ContentPrimitiveEffectExecutor.StoreRemoved)
            {
                string cardInstId = ReadString(args, "cardInstanceId");
                string cardDefId = string.Empty;
                int storedCount = 0;
                if (!string.IsNullOrEmpty(cardInstId) && ctx.View?.ItemZones?.Items != null)
                {
                    var cardItem = ctx.View.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ItemId, cardInstId, StringComparison.Ordinal));
                    if (cardItem != null) cardDefId = cardItem.DefinitionId ?? string.Empty;
                    string localZone = ReadString(args, "localZoneId");
                    var cardZone = ctx.View.ItemZones.Zones?.FirstOrDefault(z => z?.Zone != null &&
                        z.Zone.ParentKind == ZoneParentKind.Item &&
                        string.Equals(z.Zone.ParentId, cardInstId, StringComparison.Ordinal) &&
                        (string.IsNullOrEmpty(localZone) || string.Equals(z.Zone.LocalZoneId, localZone, StringComparison.Ordinal)))?.Zone;
                    if (cardZone != null)
                        storedCount = ctx.View.ItemZones.Items.Count(i => i != null && string.Equals(i.ZoneId, cardZone.ZoneId, StringComparison.Ordinal));
                }
                double markerVal = 0.0;
                bool hasCardMarker = !string.IsNullOrEmpty(cardDefId) &&
                                     ctx.ValueProfile.TryGetSpecialMarkerValue(cardDefId, ctx.Round, out markerVal);
                double placeRef = ctx.ValueProfile.GetEffectValue("influence.place", ctx.Round);
                double dynamicStoreVal = storedCount % 2 == 1
                    ? Math.Max(6.5, placeRef * 0.65)
                    : (storedCount >= 6 ? Math.Max(4.2, placeRef * 0.42) : Math.Max(5.5, placeRef * 0.55));
                double storeBonus = hasCardMarker ? markerVal : dynamicStoreVal;
                s.MechanismScoreBonus += storeBonus;
                quantified = true;
            }
            else if (typeId == CharacterLifecycleService.QuickActionTypeId)
            {
                string abilityId = ReadString(args, "abilityId");
                string cardId = ReadRefOrString(args, "cardInstanceId");
                if (string.IsNullOrEmpty(abilityId)) abilityId = spec.SourceId ?? string.Empty;
                if (depth < MaxRecursionDepth &&
                    ctx.EffectRegistry != null &&
                    ctx.PreviewState != null &&
                    !string.IsNullOrEmpty(abilityId) &&
                    ctx.EffectRegistry.TryPreviewCharacterModeSpecs(ctx.PreviewState, ctx.SelfPlayerId, cardId, abilityId, out _, out var qImm, out _))
                {
                    if (qImm != null && qImm.Count > 0)
                    {
                        var qSum = EvaluateSpecList(qImm, ctx, depth + 1, out bool qQ, out bool qUnc);
                        MergeSummary(s, qSum);
                        quantified |= qQ;
                        hasUncovered |= qUnc;
                    }
                    else
                    {
                        s.MechanismScoreBonus += 4.0;
                        quantified = true;
                    }
                }
                else
                {
                    s.MechanismScoreBonus += 5.0;
                    quantified = true;
                }
            }
            else if (typeId == ItemTransferEffectExecutor.TypeId ||
                     typeId == LuaDomainEffectTypeIds.MoveCharacterCard ||
                     typeId == LuaDomainEffectTypeIds.MoveFacilityCard ||
                     typeId == LuaDomainEffectTypeIds.OperateToken)
            {
                EvaluateItemTransferSpec(spec, ctx, s, ref quantified, ref hasUncovered);
            }

            // 10. 骰子、纯选单壳与动态完成回调（优先消费 Lua/配置侧结构化估值预览协议）
            else if (typeId == LuaDomainEffectTypeIds.RollDice)
            {
                if (depth < MaxRecursionDepth && TryResolveStructuredPreviewForSpec(spec, ctx, out var dicePreview))
                {
                    var prevDefaultCost = ctx.DefaultAsCost;
                    ctx.DefaultAsCost = false;
                    try
                    {
                        var diceSum = EvaluateValuationPreviewNode(dicePreview, ctx, depth + 1, out bool dq, out bool dunc);
                        MergeSummary(s, diceSum);
                        quantified |= dq;
                        hasUncovered |= dunc;
                    }
                    finally
                    {
                        ctx.DefaultAsCost = prevDefaultCost;
                    }
                    continuationHandledByPreview = true;
                }
                else
                {
                    s.MechanismScoreBonus += 5.0;
                    quantified = true;
                    hasUncovered = true;
                    s.CoverageGaps.Add("dice_roll");
                }
            }
            else if (typeId == ItemTransferEffectExecutor.RefreshTypeId)
            {
                ctx.HasSupplyRefreshInContext = true;
                s.MechanismScoreBonus += 2.5;
                quantified = true;
            }
            else if (typeId == ItemTransferEffectExecutor.RefillTypeId ||
                     typeId == LuaDomainEffectTypeIds.ShuffleFacilityDeck ||
                     typeId == LuaDomainEffectTypeIds.RotateFacilityCard)
            {
                quantified = true;
            }
            else if (hasContinuation &&
                     (typeId == FacilitySelectionEffectExecutor.PanelTypeId ||
                      typeId == CarrierTokenPairReturnChoice.TypeId ||
                      typeId == CarrierTokenPairReturnChoice.SecondTypeId))
            {
                // 纯目标/载体面板选择壳：真实收益与代价由其 WithContext 续体或结构化预览展开
            }
            else
            {
                hasUncovered = true;
                s.CoverageGaps.Add("effect_spec:" + typeId);
            }

            // 若 Spec 挂有动态 CompletionHandlerId（说明后续收益要在运行后二次展开），优先消费结构化预览协议，其次实时预览续接效果
            if (hasContinuation && !continuationHandledByPreview)
            {
                EvaluateSpecContinuation(spec, ctx, depth, s, ref quantified, ref hasUncovered);
            }

            // 递归合并 Children（若存在静态子规格）
            if (spec.Children != null && spec.Children.Count > 0)
            {
                var childSum = EvaluateSpecList(spec.Children, ctx, depth + 1, out bool childQ, out bool childUnc);
                MergeSummary(s, childSum);
                quantified |= childQ;
                hasUncovered |= childUnc;
            }

            return s;
        }

        private CandidateEffectSummary EvaluateConditionSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var s = new CandidateEffectSummary { IsExchange = true };

            var groups = spec.NestedEffectGroups;
            if (groups == null || groups.Count < 2)
            {
                hasUncovered = true;
                s.CoverageGaps.Add("condition_missing_groups");
                return s;
            }

            bool isOptional = spec.AllowDecline || ReadBool(spec.NormalizedArguments, "optional", true);

            int savedSupply = ctx.VirtualSupplyRemaining;
            int savedCompSupply = ctx.VirtualCompanySupplyRemaining;
            int savedOuterSlots = ctx.ConsumedOuterMainActionSlots;

            // 左式（成本）
            bool prevCost = ctx.DefaultAsCost;
            ctx.DefaultAsCost = true;
            CandidateEffectSummary leftSum;
            bool leftQ;
            bool leftUnc;
            try
            {
                leftSum = EvaluateSpecList(groups[0], ctx, depth + 1, out leftQ, out leftUnc);
            }
            finally
            {
                ctx.DefaultAsCost = prevCost;
            }

            bool leftPayable = ctx.IgnoreCurrentAffordability ||
                               (CanAffordDeltaWithPending(ctx.SelfPlayer?.Resources, leftSum.SelfDelta, ctx.PendingCostDelta) &&
                                (leftSum.SelfDelta.Score >= 0 || (ctx.SelfPlayer?.Score ?? 0) + Math.Min(0, ctx.PendingCostDelta?.Score ?? 0) >= -leftSum.SelfDelta.Score));
            if (leftPayable && leftSum.MechanismScoreBonus <= -30.0)
            {
                leftPayable = false;
            }
            if (leftPayable && !ctx.IgnoreCurrentAffordability && leftSum.SelfDelta.RemoveOwnInfluenceCount > 0)
            {
                int ownOnBoard = ctx.View?.Map?.Influences?.Count(i => i != null && i.PlayerId == ctx.SelfPlayerId) ?? 0;
                if (ownOnBoard < leftSum.SelfDelta.RemoveOwnInfluenceCount) leftPayable = false;
            }

            // 右式（收益）：暂存左式承诺开销进 PendingCostDelta，避免右式 Build(auto)/Collect 对已花费资源产生虚幻支付能力
            var prevPending = ctx.PendingCostDelta;
            var nextPending = new AssetDelta();
            AddAssetDelta(nextPending, prevPending);
            AddAssetDelta(nextPending, leftSum.SelfDelta);
            ctx.PendingCostDelta = nextPending;
            CandidateEffectSummary rightSum;
            bool rightQ;
            bool rightUnc;
            try
            {
                rightSum = EvaluateSpecList(groups[1], ctx, depth + 1, out rightQ, out rightUnc);
                if (!string.IsNullOrEmpty(spec.CompletionHandlerId))
                {
                    EvaluateSpecContinuation(spec, ctx, depth, rightSum, ref rightQ, ref rightUnc);
                }
            }
            finally
            {
                ctx.PendingCostDelta = prevPending;
            }

            bool keepDirectOutcome = ctx.PreserveDirectConditionNetValue && depth == 0;

            if (!leftPayable)
            {
                ctx.VirtualSupplyRemaining = savedSupply;
                ctx.VirtualCompanySupplyRemaining = savedCompSupply;
                ctx.ConsumedOuterMainActionSlots = savedOuterSlots;
                if (isOptional && !keepDirectOutcome)
                {
                    // 可选条件无法支付：放弃代价为 0，净收益 0
                    quantified = leftQ || rightQ;
                    return new CandidateEffectSummary
                    {
                        IsOptional = true,
                        IsExchange = true,
                        CoverageLevel = ValuationCoverageLevel.Full
                    };
                }
                // 强制条件或直面交互确认且不可支付：给出明确负惩罚避免误选或误点 continue
                quantified = true;
                s.MechanismScoreBonus = -35.0;
                return s;
            }

            // 合并左式 + 右式并检查可选条件式的正期望过滤
            var combined = new CandidateEffectSummary { IsExchange = true, IsOptional = isOptional };
            MergeSummary(combined, leftSum);
            MergeSummary(combined, rightSum);

            double netVal = EvaluateSummaryNetValue(combined, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue);
            if (isOptional && netVal < 0.0 && !rightUnc)
            {
                if (!keepDirectOutcome)
                {
                    // 整卡/前瞻模式下可选且净负期望：理性对局可跳过不亏
                    ctx.VirtualSupplyRemaining = savedSupply;
                    ctx.VirtualCompanySupplyRemaining = savedCompSupply;
                    ctx.ConsumedOuterMainActionSlots = savedOuterSlots;
                    quantified = true;
                    return new CandidateEffectSummary
                    {
                        IsOptional = true,
                        IsExchange = true,
                        CoverageLevel = ValuationCoverageLevel.Full
                    };
                }
                // 直面交互/选特效时，完整保留真实负净值以触发 decline 或降级选，严禁抹平为 0 回退盲估封顶
                if (combined.SelfDelta.IsZero() && Math.Abs(combined.MechanismScoreBonus) < 1e-6)
                {
                    combined.MechanismScoreBonus = -2.0;
                }
            }

            quantified = leftQ || rightQ;
            hasUncovered = leftUnc || rightUnc;
            return combined;
        }

        private CandidateEffectSummary EvaluateChoiceSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var s = new CandidateEffectSummary();

            var args = spec.NormalizedArguments;
            bool hasCont = !string.IsNullOrEmpty(spec.CompletionHandlerId);
            var rangeVal = GetProp(args, "amountRange");
            if (rangeVal?.Kind == NormalizedValueKind.Object)
            {
                if (!hasCont)
                {
                    s.MechanismScoreBonus += 6.0;
                    quantified = true;
                }
                return s;
            }

            var groups = spec.NestedEffectGroups;
            if (groups == null || groups.Count == 0)
            {
                var options = GetProp(args, "options");
                if (hasCont)
                {
                    // 选项本身只做点选（如选目标玩家/地图槽位），真实收益全在结构化预览协议或 CompletionHandlerId 续接脚本中展开
                    return s;
                }
                if (options?.Kind == NormalizedValueKind.Array && options.Items != null &&
                    options.Items.Any(it => it?.Kind == NormalizedValueKind.String && TryParseResourceType(it.StringValue, out _)))
                {
                    // 若确为纯资源多选 1 选项，按最佳可选资源计价
                    s.SelfDelta.AddResource(PickHighestValueAllowedResource(args, ctx), 1);
                    quantified = true;
                    return s;
                }
                hasUncovered = true;
                s.CoverageGaps.Add("choice_empty_branches");
                return s;
            }

            int minSel = ReadInt(args, "minSelections", 1);
            int maxSel = Math.Max(minSel, ReadInt(args, "maxSelections", minSel));
            int savedSupply = ctx.VirtualSupplyRemaining;
            int savedCompSupply = ctx.VirtualCompanySupplyRemaining;
            int savedOuterSlots = ctx.ConsumedOuterMainActionSlots;
            var evaluatedBranches = new List<(CandidateEffectSummary Summary, double NetValue, bool Affordable, bool Q, bool Unc, int ConsumedSupply, int ConsumedCompSupply, int OuterAfter)>();
            for (int i = 0; i < groups.Count; i++)
            {
                ctx.VirtualSupplyRemaining = savedSupply;
                ctx.VirtualCompanySupplyRemaining = savedCompSupply;
                ctx.ConsumedOuterMainActionSlots = savedOuterSlots;
                var br = EvaluateSpecList(groups[i], ctx, depth + 1, out bool bq, out bool bunc);
                int consumed = Math.Max(0, savedSupply - ctx.VirtualSupplyRemaining);
                int consumedComp = Math.Max(0, savedCompSupply - ctx.VirtualCompanySupplyRemaining);
                bool afford = ctx.IgnoreCurrentAffordability || CanAffordDelta(ctx.SelfPlayer?.Resources, br.SelfDelta);
                double val = EvaluateSummaryNetValue(br, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue);
                evaluatedBranches.Add((br, val, afford, bq, bunc, consumed, consumedComp, ctx.ConsumedOuterMainActionSlots));
            }

            var ranked = evaluatedBranches
                .OrderByDescending(b => b.Affordable ? 1 : 0)
                .ThenByDescending(b => b.NetValue)
                .ToList();

            int takeCount = Math.Min(ranked.Count, Math.Max(1, maxSel));
            int totalConsumed = 0;
            int totalCompConsumed = 0;
            int maxOuterAfter = savedOuterSlots;
            for (int i = 0; i < takeCount; i++)
            {
                var br = ranked[i];
                if (i >= minSel && br.NetValue <= 0.0) break;
                MergeSummary(s, br.Summary);
                quantified |= br.Q;
                hasUncovered |= br.Unc;
                totalConsumed += br.ConsumedSupply;
                totalCompConsumed += br.ConsumedCompSupply;
                if (br.OuterAfter > maxOuterAfter) maxOuterAfter = br.OuterAfter;
            }
            ctx.VirtualSupplyRemaining = Math.Max(0, savedSupply - totalConsumed);
            ctx.VirtualCompanySupplyRemaining = Math.Max(0, savedCompSupply - totalCompConsumed);
            ctx.ConsumedOuterMainActionSlots = maxOuterAfter;

            return s;
        }

        private CandidateEffectSummary EvaluateAllocationSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var s = new CandidateEffectSummary();

            var groups = spec.NestedEffectGroups;
            if (groups == null || groups.Count == 0)
            {
                hasUncovered = true;
                s.CoverageGaps.Add("allocation_missing_groups");
                return s;
            }

            int total = Math.Max(1, ReadInt(spec.NormalizedArguments, "totalExecutions", 1));
            bool allowEnd = ReadBool(spec.NormalizedArguments, "allowEndAction", false);

            int savedSupply = ctx.VirtualSupplyRemaining;
            int savedCompSupply = ctx.VirtualCompanySupplyRemaining;
            int savedOuterSlots = ctx.ConsumedOuterMainActionSlots;
            var rows = new List<(int Index, int MaxExec, CandidateEffectSummary Sum, double StepVal, bool Q, bool Unc, int StepConsumedSupply, int StepConsumedCompSupply, int OuterAfter)>();
            for (int i = 0; i < groups.Count; i++)
            {
                int rowMax = spec.AllocationOptions != null && i < spec.AllocationOptions.Count && spec.AllocationOptions[i] != null
                    ? Math.Max(0, spec.AllocationOptions[i].MaxExecutions)
                    : total;
                if (rowMax <= 0) continue;

                ctx.VirtualSupplyRemaining = savedSupply;
                ctx.VirtualCompanySupplyRemaining = savedCompSupply;
                ctx.ConsumedOuterMainActionSlots = savedOuterSlots;
                var stepSum = EvaluateSpecList(groups[i], ctx, depth + 1, out bool rq, out bool runc);
                int stepConsumed = Math.Max(0, savedSupply - ctx.VirtualSupplyRemaining);
                int stepCompConsumed = Math.Max(0, savedCompSupply - ctx.VirtualCompanySupplyRemaining);
                double stepVal = EvaluateSummaryNetValue(stepSum, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue);
                rows.Add((i, rowMax, stepSum, stepVal, rq, runc, stepConsumed, stepCompConsumed, ctx.ConsumedOuterMainActionSlots));
            }

            var ordered = rows.OrderByDescending(r => r.StepVal).ToList();
            int remaining = total;
            int remSupply = savedSupply;
            int remCompSupply = savedCompSupply;
            int finalOuterSlots = savedOuterSlots;
            var runningDelta = new AssetDelta();

            foreach (var row in ordered)
            {
                if (remaining <= 0) break;
                if (allowEnd && row.StepVal <= 0.0 && !row.Unc) break;

                int execCount = Math.Min(remaining, row.MaxExec);
                int executed = 0;
                for (int k = 0; k < execCount; k++)
                {
                    var trial = new AssetDelta();
                    AddAssetDelta(trial, runningDelta);
                    AddAssetDelta(trial, row.Sum.SelfDelta);
                    if (!ctx.IgnoreCurrentAffordability && !CanAffordDelta(ctx.SelfPlayer?.Resources, trial))
                    {
                        if (allowEnd) break;
                        if (executed > 0) break;
                    }
                    int beforePlace = s.SelfDelta.PlaceInfluenceCount;
                    runningDelta = trial;
                    MergeSummary(s, row.Sum);
                    if (row.OuterAfter > finalOuterSlots) finalOuterSlots = row.OuterAfter;
                    if (row.Sum.SelfDelta.PlaceInfluenceCount > 0)
                    {
                        int allowedPlace = Math.Min(row.Sum.SelfDelta.PlaceInfluenceCount, Math.Max(0, remSupply));
                        s.SelfDelta.PlaceInfluenceCount = beforePlace + allowedPlace;
                    }
                    remSupply = Math.Max(0, remSupply - row.StepConsumedSupply);
                    remCompSupply = Math.Max(0, remCompSupply - row.StepConsumedCompSupply);
                    quantified |= row.Q;
                    hasUncovered |= row.Unc;
                    executed++;
                    remaining--;
                }
            }
            ctx.VirtualSupplyRemaining = remSupply;
            ctx.VirtualCompanySupplyRemaining = remCompSupply;
            ctx.ConsumedOuterMainActionSlots = finalOuterSlots;

            return s;
        }

        private bool TryResolveStructuredPreviewForSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            out ValuationPreviewNode preview)
        {
            preview = null;
            if (spec == null || ctx?.EffectRegistry == null || ctx.PreviewState == null)
                return false;

            string[] keys =
            {
                spec.CompletionHandlerId,
                spec.ContinuationAbilityId,
                spec.SourceId
            };
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                if (string.IsNullOrEmpty(key)) continue;
                if (ctx.EffectRegistry.TryPreviewStructuredValuation(
                    ctx.PreviewState,
                    ctx.SelfPlayerId,
                    key,
                    out preview,
                    sourceItemId: spec.ContinuationContentInstanceId ?? string.Empty,
                    activeFaceId: string.Empty,
                    triggerSpec: spec) &&
                    preview != null)
                {
                    return true;
                }
            }
            return false;
        }

        private void EvaluateSpecContinuation(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            CandidateEffectSummary target,
            ref bool quantified,
            ref bool hasUncovered)
        {
            if (spec == null || string.IsNullOrEmpty(spec.CompletionHandlerId)) return;

            string cycleKey = (spec.CompletionHandlerId ?? string.Empty) + "|" +
                              (spec.EffectTypeId ?? string.Empty) + "|" +
                              (spec.ContinuationContext != null ? spec.ContinuationContext.ToDeterministicString() : string.Empty);
            if (!ctx.ActiveContinuationKeys.Add(cycleKey))
            {
                // 同阶段续体自循环：终止展开，不重复叠加，也不误标缺口
                return;
            }

            bool prevDefaultCost = ctx.DefaultAsCost;
            ctx.DefaultAsCost = false;
            try
            {
                bool contResolved = false;
                if (depth < MaxRecursionDepth && TryResolveStructuredPreviewForSpec(spec, ctx, out var previewNode))
                {
                    var previewSum = EvaluateValuationPreviewNode(previewNode, ctx, depth + 1, out bool pq, out bool punc);
                    MergeSummary(target, previewSum);
                    quantified |= pq;
                    hasUncovered |= punc;
                    contResolved = true;
                }
                else if (depth < MaxRecursionDepth &&
                         ctx.EffectRegistry != null &&
                         ctx.PreviewState != null &&
                         ctx.EffectRegistry.TryPreviewContinuationSpecs(ctx.PreviewState, ctx.SelfPlayerId, spec, out var contSpecs))
                {
                    if (contSpecs != null && contSpecs.Count > 0)
                    {
                        var contSum = EvaluateSpecList(contSpecs, ctx, depth + 1, out bool contQ, out bool contUnc);
                        MergeSummary(target, contSum);
                        quantified |= contQ;
                        hasUncovered |= contUnc;
                    }
                    contResolved = true;
                }

                if (!contResolved)
                {
                    hasUncovered = true;
                    target.CoverageGaps.Add("completion_handler:" + spec.CompletionHandlerId);
                }
            }
            finally
            {
                ctx.DefaultAsCost = prevDefaultCost;
                ctx.ActiveContinuationKeys.Remove(cycleKey);
            }
        }

        private CandidateEffectSummary EvaluateValuationPreviewNode(
            ValuationPreviewNode node,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var result = new CandidateEffectSummary { CoverageLevel = ValuationCoverageLevel.Full };
            if (node == null) return result;

            if (depth > MaxRecursionDepth)
            {
                hasUncovered = true;
                result.CoverageLevel = ValuationCoverageLevel.Partial;
                result.CoverageGaps.Add("valuation_preview_depth_limit");
                return result;
            }

            int savedSupply = ctx.VirtualSupplyRemaining;

            // 1. 节点自身附带的声明式纯查询摘要
            if (node.Summary != null)
            {
                MergePreviewSummaryInto(result, node.Summary, ctx);
                quantified = true;
            }

            // 2. 节点自身附带的真实 EffectSpec 列表
            if (node.Effects != null && node.Effects.Count > 0)
            {
                var effSum = EvaluateSpecList(node.Effects, ctx, depth + 1, out bool eq, out bool eunc);
                MergeSummary(result, effSum);
                quantified |= eq;
                hasUncovered |= eunc;
            }

            // 3. 子分支按协议模式合并（sequence / best_of / weighted_average / best_of_rolls）
            if (node.Branches != null && node.Branches.Count > 0)
            {
                string mode = ValuationPreviewModes.Normalize(node.Mode);
                if (mode == ValuationPreviewModes.Sequence)
                {
                    for (int i = 0; i < node.Branches.Count; i++)
                    {
                        var br = EvaluateValuationPreviewNode(node.Branches[i], ctx, depth + 1, out bool bq, out bool bunc);
                        MergeSummary(result, br);
                        quantified |= bq;
                        hasUncovered |= bunc;
                    }
                }
                else if (mode == ValuationPreviewModes.BestOf)
                {
                    int preBranchSupply = ctx.VirtualSupplyRemaining;
                    int preBranchCompSupply = ctx.VirtualCompanySupplyRemaining;
                    CandidateEffectSummary bestSum = null;
                    double bestVal = double.NegativeInfinity;
                    bool bestAfford = false;
                    bool bestQ = false;
                    bool bestUnc = false;
                    int bestRemSupply = preBranchSupply;
                    int bestRemCompSupply = preBranchCompSupply;

                    for (int i = 0; i < node.Branches.Count; i++)
                    {
                        ctx.VirtualSupplyRemaining = preBranchSupply;
                        ctx.VirtualCompanySupplyRemaining = preBranchCompSupply;
                        var br = EvaluateValuationPreviewNode(node.Branches[i], ctx, depth + 1, out bool bq, out bool bunc);
                        bool afford = CanAffordPreviewSummary(ctx, br);
                        double val = EvaluateSummaryNetValue(br, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue);
                        if (bestSum == null ||
                            (afford && !bestAfford) ||
                            (afford == bestAfford && val > bestVal))
                        {
                            bestSum = br;
                            bestVal = val;
                            bestAfford = afford;
                            bestQ = bq;
                            bestUnc = bunc;
                            bestRemSupply = ctx.VirtualSupplyRemaining;
                            bestRemCompSupply = ctx.VirtualCompanySupplyRemaining;
                        }
                    }

                    bool keepDirect = ctx.PreserveDirectConditionNetValue && depth == 0;
                    if (bestSum != null && !bestAfford && !ctx.IgnoreCurrentAffordability)
                    {
                        ctx.VirtualSupplyRemaining = preBranchSupply;
                        ctx.VirtualCompanySupplyRemaining = preBranchCompSupply;
                        quantified = true;
                        if (!node.Optional || keepDirect)
                        {
                            result.MechanismScoreBonus -= 35.0;
                        }
                    }
                    else if (bestSum != null && (!node.Optional || bestVal > 0.0 || bestUnc || keepDirect))
                    {
                        MergeSummary(result, bestSum);
                        quantified |= bestQ;
                        hasUncovered |= bestUnc;
                        ctx.VirtualSupplyRemaining = bestRemSupply;
                        ctx.VirtualCompanySupplyRemaining = bestRemCompSupply;
                    }
                    else
                    {
                        ctx.VirtualSupplyRemaining = preBranchSupply;
                        ctx.VirtualCompanySupplyRemaining = preBranchCompSupply;
                        quantified = true;
                    }
                }
                else if (mode == ValuationPreviewModes.WeightedAverage || mode == ValuationPreviewModes.BestOfRolls)
                {
                    int preBranchSupply = ctx.VirtualSupplyRemaining;
                    int preBranchCompSupply = ctx.VirtualCompanySupplyRemaining;
                    int rolls = mode == ValuationPreviewModes.BestOfRolls ? Math.Max(1, Math.Min(ValuationPreviewNode.MaxRolls, node.Rolls)) : 1;
                    var evaluated = new List<(CandidateEffectSummary Sum, double NetVal, double Weight, int ConsumedSupply, bool Q, bool Unc)>(node.Branches.Count);
                    var compConsumedList = new List<int>(node.Branches.Count);
                    double totalWeight = 0.0;
                    bool anyExplicitWeight = node.Branches.Any(b => b != null && b.Weight > 0.0 && !double.IsNaN(b.Weight) && !double.IsInfinity(b.Weight));

                    for (int i = 0; i < node.Branches.Count; i++)
                    {
                        var branchNode = node.Branches[i];
                        double w = branchNode != null && branchNode.Weight > 0.0 && !double.IsNaN(branchNode.Weight) && !double.IsInfinity(branchNode.Weight)
                            ? branchNode.Weight
                            : 1.0;
                        ctx.VirtualSupplyRemaining = preBranchSupply;
                        ctx.VirtualCompanySupplyRemaining = preBranchCompSupply;
                        var br = EvaluateValuationPreviewNode(branchNode, ctx, depth + 1, out bool bq, out bool bunc);
                        int consumed = Math.Max(0, preBranchSupply - ctx.VirtualSupplyRemaining);
                        int compConsumed = Math.Max(0, preBranchCompSupply - ctx.VirtualCompanySupplyRemaining);
                        double val = EvaluateSummaryNetValue(br, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue);
                        evaluated.Add((br, val, w, consumed, bq, bunc));
                        compConsumedList.Add(compConsumed);
                        totalWeight += w;
                    }

                    if (evaluated.Count > 0 && totalWeight > 0.0)
                    {
                        var probs = new double[evaluated.Count];
                        if (rolls <= 1)
                        {
                            for (int i = 0; i < evaluated.Count; i++)
                                probs[i] = evaluated[i].Weight / totalWeight;
                        }
                        else
                        {
                            // k 次独立抽样取最优：按估值升序分组，同估值分支按权重对称分摊 F_high^k - F_low^k（精确封闭解）
                            var order = Enumerable.Range(0, evaluated.Count)
                                .OrderBy(idx => evaluated[idx].NetVal)
                                .ToList();
                            double cdfPrev = 0.0;
                            double powPrev = 0.0;
                            int rank = 0;
                            while (rank < order.Count)
                            {
                                double baseVal = evaluated[order[rank]].NetVal;
                                int end = rank + 1;
                                double tieWeight = evaluated[order[rank]].Weight;
                                while (end < order.Count && Math.Abs(evaluated[order[end]].NetVal - baseVal) <= 1e-9)
                                {
                                    tieWeight += evaluated[order[end]].Weight;
                                    end++;
                                }
                                double cdfCur = end == order.Count ? 1.0 : Math.Min(1.0, cdfPrev + tieWeight / totalWeight);
                                double powCur = Math.Pow(cdfCur, rolls);
                                double groupProb = Math.Max(0.0, powCur - powPrev);
                                for (int t = rank; t < end; t++)
                                {
                                    int idx = order[t];
                                    probs[idx] = tieWeight > 0.0 ? groupProb * (evaluated[idx].Weight / tieWeight) : 0.0;
                                }
                                cdfPrev = cdfCur;
                                powPrev = powCur;
                                rank = end;
                            }
                        }

                        var weightedSummary = BuildExactWeightedExpectedSummary(evaluated, probs, ctx, out double avgConsumed, out bool wq, out bool wunc);
                        double avgCompConsumed = 0.0;
                        for (int i = 0; i < probs.Length; i++) avgCompConsumed += probs[i] * compConsumedList[i];
                        if (!anyExplicitWeight && mode == ValuationPreviewModes.WeightedAverage && node.Branches.Count > 1)
                        {
                            weightedSummary.CoverageGaps.Add("implicit_uniform_branch_weights");
                        }
                        MergeSummary(result, weightedSummary);
                        quantified |= wq;
                        hasUncovered |= wunc;
                        ctx.VirtualSupplyRemaining = Math.Max(0, preBranchSupply - (int)Math.Round(avgConsumed));
                        ctx.VirtualCompanySupplyRemaining = Math.Max(0, preBranchCompSupply - (int)Math.Round(avgCompConsumed));
                    }
                    else
                    {
                        ctx.VirtualSupplyRemaining = preBranchSupply;
                        ctx.VirtualCompanySupplyRemaining = preBranchCompSupply;
                    }
                }
            }

            if (node.Optional)
            {
                result.IsOptional = true;
                bool keepDirectOutcome = ctx.PreserveDirectConditionNetValue && depth == 0;
                bool affordable = CanAffordPreviewSummary(ctx, result);
                if (!affordable && !ctx.IgnoreCurrentAffordability)
                {
                    ctx.VirtualSupplyRemaining = savedSupply;
                    quantified = true;
                    if (!keepDirectOutcome)
                    {
                        return new CandidateEffectSummary
                        {
                            IsOptional = true,
                            IsExchange = result.IsExchange,
                            CoverageLevel = ValuationCoverageLevel.Full
                        };
                    }
                    return new CandidateEffectSummary
                    {
                        IsOptional = true,
                        IsExchange = result.IsExchange,
                        MechanismScoreBonus = -35.0,
                        CoverageLevel = ValuationCoverageLevel.Full
                    };
                }

                double net = EvaluateSummaryNetValue(result, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue);
                if (net < 0.0 && !hasUncovered && !keepDirectOutcome)
                {
                    ctx.VirtualSupplyRemaining = savedSupply;
                    quantified = true;
                    return new CandidateEffectSummary
                    {
                        IsOptional = true,
                        IsExchange = result.IsExchange,
                        CoverageLevel = ValuationCoverageLevel.Full
                    };
                }
            }

            return result;
        }

        private static bool CanAffordPreviewSummary(AnalysisContext ctx, CandidateEffectSummary summary)
        {
            if (ctx == null || ctx.IgnoreCurrentAffordability || summary?.SelfDelta == null)
                return true;
            var d = summary.SelfDelta;
            if (!CanAffordDeltaWithPending(ctx.SelfPlayer?.Resources, d, ctx.PendingCostDelta))
                return false;
            if (d.Score < 0 && (ctx.SelfPlayer?.Score ?? 0) + Math.Min(0, ctx.PendingCostDelta?.Score ?? 0) < -d.Score)
                return false;
            if (d.RemoveOwnInfluenceCount > 0 && ctx.View?.Map?.Influences != null)
            {
                int ownOnBoard = ctx.View.Map.Influences.Count(i => i != null && i.PlayerId == ctx.SelfPlayerId);
                if (ownOnBoard < d.RemoveOwnInfluenceCount)
                    return false;
            }
            return true;
        }

        private static CandidateEffectSummary BuildExactWeightedExpectedSummary(
            List<(CandidateEffectSummary Sum, double NetVal, double Weight, int ConsumedSupply, bool Q, bool Unc)> evaluated,
            double[] probs,
            AnalysisContext ctx,
            out double avgConsumedSupply,
            out bool quantified,
            out bool hasUncovered)
        {
            avgConsumedSupply = 0.0;
            quantified = false;
            hasUncovered = false;

            double expectedNetValue = 0.0;
            double dOri = 0, dSh = 0, dIr = 0, dPure = 0, dGold = 0, dScore = 0;
            double dPlace = 0, dRem = 0, dRemOwn = 0, dDelRemOwn = 0, dRep = 0, dMove = 0;
            double dMain = 0, dEntUp = 0, dEntSpec = 0, dCov = 0, dBuild = 0, dExtra = 0;
            bool anyExchange = false;

            var collectedGaps = new List<string>();
            for (int i = 0; i < evaluated.Count; i++)
            {
                double p = probs[i];
                if (p <= 0.0) continue;
                var e = evaluated[i];
                var d = e.Sum.SelfDelta;
                expectedNetValue += p * e.NetVal;
                avgConsumedSupply += p * e.ConsumedSupply;
                quantified |= e.Q;
                hasUncovered |= e.Unc;
                if (e.Sum.IsExchange) anyExchange = true;
                if (e.Sum.CoverageGaps != null && e.Sum.CoverageGaps.Count > 0)
                {
                    for (int g = 0; g < e.Sum.CoverageGaps.Count; g++)
                    {
                        string gap = e.Sum.CoverageGaps[g];
                        if (!string.IsNullOrEmpty(gap) && !collectedGaps.Contains(gap))
                            collectedGaps.Add(gap);
                    }
                }

                if (d != null)
                {
                    dOri += p * d.Originium;
                    dSh += p * d.OriginiumShard;
                    dIr += p * d.Iron;
                    dPure += p * d.PureOriginium;
                    dGold += p * d.GoldVoucher;
                    dScore += p * d.Score;
                    dPlace += p * d.PlaceInfluenceCount;
                    dRem += p * d.RemoveInfluenceCount;
                    dRemOwn += p * d.RemoveOwnInfluenceCount;
                    dDelRemOwn += p * d.DelayedRemoveOwnInfluenceCount;
                    dRep += p * d.ReplaceInfluenceCount;
                    dMove += p * d.MoveInfluenceCount;
                    dMain += p * d.MainActionCount;
                    dEntUp += p * d.EnterpriseUpgradeCount;
                    dEntSpec += p * d.EnterpriseSpecialCount;
                    dCov += p * d.CoverCharacterCount;
                    dBuild += p * d.BuildFacilityCount;
                }
                dExtra += p * e.Sum.ExtraActionCount;
            }

            var outSum = new CandidateEffectSummary
            {
                IsExchange = anyExchange,
                ExtraActionCount = (int)Math.Round(dExtra),
                CoverageLevel = hasUncovered ? ValuationCoverageLevel.Partial : ValuationCoverageLevel.Full,
                CoverageGaps = collectedGaps,
                SelfDelta = new AssetDelta
                {
                    Originium = (int)Math.Round(dOri),
                    OriginiumShard = (int)Math.Round(dSh),
                    Iron = (int)Math.Round(dIr),
                    PureOriginium = (int)Math.Round(dPure),
                    GoldVoucher = (int)Math.Round(dGold),
                    Score = (int)Math.Round(dScore),
                    PlaceInfluenceCount = (int)Math.Round(dPlace),
                    RemoveInfluenceCount = (int)Math.Round(dRem),
                    RemoveOwnInfluenceCount = (int)Math.Round(dRemOwn),
                    DelayedRemoveOwnInfluenceCount = (int)Math.Round(dDelRemOwn),
                    ReplaceInfluenceCount = (int)Math.Round(dRep),
                    MoveInfluenceCount = (int)Math.Round(dMove),
                    MainActionCount = (int)Math.Round(dMain),
                    EnterpriseUpgradeCount = (int)Math.Round(dEntUp),
                    EnterpriseSpecialCount = (int)Math.Round(dEntSpec),
                    CoverCharacterCount = (int)Math.Round(dCov),
                    BuildFacilityCount = (int)Math.Round(dBuild)
                }
            };

            // 整数取整残差精确吸收到 MechanismScoreBonus，保证 EvaluateSummaryNetValue 严格等于精确期望 E[V]
            double roundedVal = EvaluateSummaryNetValue(outSum, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue);
            outSum.MechanismScoreBonus += (expectedNetValue - roundedVal);
            return outSum;
        }

        private static void MergePreviewSummaryInto(CandidateEffectSummary target, ValuationPreviewSummary src, AnalysisContext ctx)
        {
            if (target == null || src == null) return;
            if (src.Delta != null)
            {
                target.SelfDelta.Originium += src.Delta.Originium;
                target.SelfDelta.OriginiumShard += src.Delta.OriginiumShard;
                target.SelfDelta.Iron += src.Delta.Iron;
                target.SelfDelta.PureOriginium += src.Delta.PureOriginium;
                target.SelfDelta.GoldVoucher += src.Delta.GoldVoucher;
                target.SelfDelta.Score += src.Delta.Score;
                target.SelfDelta.PlaceInfluenceCount += src.Delta.PlaceInfluence;
                target.SelfDelta.RemoveInfluenceCount += src.Delta.RemoveInfluence;
                target.SelfDelta.RemoveOwnInfluenceCount += src.Delta.RemoveOwnInfluence;
                target.SelfDelta.DelayedRemoveOwnInfluenceCount += src.Delta.DelayedRemoveOwnInfluence;
                target.SelfDelta.ReplaceInfluenceCount += src.Delta.ReplaceInfluence;
                target.SelfDelta.MoveInfluenceCount += src.Delta.MoveInfluence;
                target.SelfDelta.MainActionCount += src.Delta.MainAction;
                target.SelfDelta.EnterpriseUpgradeCount += src.Delta.EnterpriseUpgrade;
                target.SelfDelta.EnterpriseSpecialCount += src.Delta.EnterpriseSpecial;
                target.SelfDelta.CoverCharacterCount += src.Delta.CoverCharacter;
                target.SelfDelta.BuildFacilityCount += src.Delta.BuildFacility;
            }
            target.MechanismScoreBonus += src.MechanismBonus;
            if (src.IsExchange) target.IsExchange = true;
            if (src.IsOptional) target.IsOptional = true;
            if (src.IncludesWholeActionBudget) target.IncludesWholeActionBudget = true;
            if (src.ConsumesMainAction) target.ConsumesMainAction = true;
            target.ExtraActionCount += src.ExtraActionCount;

            if (src.OpponentImpacts != null && src.OpponentImpacts.Count > 0)
            {
                int fallbackOppId = ctx?.View?.Players?.FirstOrDefault(p => p != null && p.PlayerId > 0 && p.PlayerId != ctx.SelfPlayerId)?.PlayerId ?? -1;
                for (int i = 0; i < src.OpponentImpacts.Count; i++)
                {
                    var imp = src.OpponentImpacts[i];
                    if (imp == null) continue;
                    int pid = imp.PlayerId > 0 ? imp.PlayerId : fallbackOppId;
                    if (pid <= 0 || pid == ctx.SelfPlayerId) continue;
                    AddOpponentDelta(target, pid, d =>
                    {
                        if (imp.Delta == null) return;
                        d.Originium += imp.Delta.Originium;
                        d.OriginiumShard += imp.Delta.OriginiumShard;
                        d.Iron += imp.Delta.Iron;
                        d.PureOriginium += imp.Delta.PureOriginium;
                        d.GoldVoucher += imp.Delta.GoldVoucher;
                        d.Score += imp.Delta.Score;
                        d.PlaceInfluenceCount += imp.Delta.PlaceInfluence;
                        d.RemoveInfluenceCount += imp.Delta.RemoveInfluence;
                        d.RemoveOwnInfluenceCount += imp.Delta.RemoveOwnInfluence;
                        d.DelayedRemoveOwnInfluenceCount += imp.Delta.DelayedRemoveOwnInfluence;
                        d.ReplaceInfluenceCount += imp.Delta.ReplaceInfluence;
                        d.MoveInfluenceCount += imp.Delta.MoveInfluence;
                        d.MainActionCount += imp.Delta.MainAction;
                        d.EnterpriseUpgradeCount += imp.Delta.EnterpriseUpgrade;
                        d.EnterpriseSpecialCount += imp.Delta.EnterpriseSpecial;
                        d.CoverCharacterCount += imp.Delta.CoverCharacter;
                        d.BuildFacilityCount += imp.Delta.BuildFacility;
                    });
                }
            }
        }

        private CandidateEffectSummary EvaluateSpecList(
            IList<EffectSpec> specs,
            AnalysisContext ctx,
            int depth,
            out bool quantified,
            out bool hasUncovered)
        {
            quantified = false;
            hasUncovered = false;
            var total = new CandidateEffectSummary();
            if (specs == null) return total;
            for (int i = 0; i < specs.Count; i++)
            {
                var piece = EvaluateSingleSpec(specs[i], ctx, depth, out bool pq, out bool punc);
                MergeSummary(total, piece);
                quantified |= pq;
                hasUncovered |= punc;
            }
            return total;
        }

        private void EvaluateItemTransferSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            CandidateEffectSummary s,
            ref bool quantified,
            ref bool hasUncovered)
        {
            var args = spec.NormalizedArguments;
            string opProfile = ReadString(args, "operationProfileId");
            string operation = ReadString(args, "operation");
            int reqCount = Math.Max(1, ReadInt(args, "requiredCount", 1));
            var itemIds = GetProp(args, "itemIds");
            if (itemIds?.Kind == NormalizedValueKind.Array && itemIds.Items != null && itemIds.Items.Count > reqCount)
                reqCount = itemIds.Items.Count;

            string destZoneId = ReadString(GetProp(args, "destination"), "zoneId");
            string destKind = ReadString(GetProp(args, "destination"), "kind");
            string srcZoneId = ReadString(GetProp(args, "expectedSource"), "zoneId");

            bool isDestRetiredOrSupply = destKind == "original_supply" ||
                                         destZoneId.IndexOf("retired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                         destZoneId.IndexOf("supply", StringComparison.OrdinalIgnoreCase) >= 0;

            if (string.Equals(opProfile, "core.character_card_transfer", StringComparison.Ordinal) ||
                spec.EffectTypeId == LuaDomainEffectTypeIds.MoveCharacterCard)
            {
                // 弃牌回手 / 抽牌正收益；手牌回弃牌或退回为负向成本
                bool toHand = destZoneId.IndexOf("hand", StringComparison.OrdinalIgnoreCase) >= 0;
                bool toDiscard = destZoneId.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0;
                if (toHand)
                {
                    s.MechanismScoreBonus += reqCount * (ctx.ValueProfile.Profile?.FormulaTuning?.CharacterCardToHandValue ?? 6.0);
                    quantified = true;
                }
                else if (toDiscard)
                {
                    double discCost = ctx.ValueProfile.GetEffectValue("card.discard_hand", ctx.Round);
                    s.MechanismScoreBonus += reqCount * discCost;
                    quantified = true;
                }
                else
                {
                    s.MechanismScoreBonus += reqCount * 3.0;
                    quantified = true;
                }
                return;
            }

            if (string.Equals(opProfile, "core.cube_storage", StringComparison.Ordinal) ||
                opProfile.IndexOf("marker", StringComparison.OrdinalIgnoreCase) >= 0 ||
                opProfile.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0 ||
                string.Equals(operation, "transfer", StringComparison.Ordinal))
            {
                var entTuning = ctx.ValueProfile.Profile?.ActiveEntrepreneurTuning;
                double gainScale = entTuning?.FuelTokenGainScale ?? 1.0;
                double spendScale = entTuning?.FuelTokenSpendScale ?? 1.0;

                bool isDestRetired = destZoneId.IndexOf("retired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                     destZoneId.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isDestOriginalSupply = string.Equals(destKind, "original_supply", StringComparison.OrdinalIgnoreCase) ||
                                            (!isDestRetired && destZoneId.IndexOf("supply", StringComparison.OrdinalIgnoreCase) >= 0);

                // 检查是否引用了已配置 RoundValues 的 SpecialMarkerValues（例如终身合作标记等）
                string tokenDefId = ReadString(args, "definitionId");
                double markerUnit = 0.0;
                bool hasTokenMarker = !string.IsNullOrEmpty(tokenDefId) &&
                                      ctx.ValueProfile.TryGetSpecialMarkerValue(tokenDefId, ctx.Round, out markerUnit);

                if (isDestRetired)
                {
                    // 永久移除到弃盒：消耗燃料/销毁标记
                    double unitLoss = hasTokenMarker
                        ? -markerUnit
                        : ctx.ValueProfile.GetEffectValue("card.remove_marker", ctx.Round);
                    s.MechanismScoreBonus += reqCount * unitLoss * spendScale;
                }
                else if (isDestOriginalSupply ||
                         (srcZoneId.IndexOf("ability", StringComparison.OrdinalIgnoreCase) >= 0 && !destZoneId.Contains("ability")))
                {
                    // 将己方蓄能/占用标记退回原供应区：实质同时补充可部署影响力供应，仅计温和燃料机会成本
                    double unitLoss = hasTokenMarker
                        ? -markerUnit * 0.5
                        : ((ctx.SelfPlayer?.InfluenceSupply ?? 10) <= 3 ? -1.0 : -2.2);
                    s.MechanismScoreBonus += reqCount * unitLoss * spendScale;
                }
                else
                {
                    // 往技能卡/载体上蓄能或获得特殊标记（保护最后可部署/调度的棋子不被抽干锁死）
                    double unitGain = hasTokenMarker ? markerUnit : 6.0;
                    bool fromPlayerSupply = string.Equals(opProfile, "core.player_marker_storage", StringComparison.Ordinal) ||
                        (string.Equals(opProfile, "core.cube_storage", StringComparison.Ordinal) &&
                         (srcZoneId.IndexOf("supply", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          (ctx.View?.ItemZones?.Zones != null && ctx.View.ItemZones.Zones.Any(z =>
                              z?.Zone != null &&
                              string.Equals(z.Zone.ZoneId, srcZoneId, StringComparison.Ordinal) &&
                              string.Equals(z.Zone.TemplateId, "core.zone.player_supply", StringComparison.Ordinal)))));
                    if (!ctx.IgnoreCurrentAffordability &&
                        ctx.SelfPlayer != null &&
                        fromPlayerSupply)
                    {
                        int curSupply = ctx.SelfPlayer.InfluenceSupply;
                        int supplyAfter = curSupply - reqCount;
                        int ownOnMap = ctx.View?.Map?.Influences?.Count(i =>
                            i != null && i.PlayerId == ctx.SelfPlayerId && i.OwnerSubject?.SubjectType != "company") ?? 0;
                        bool isCubePairCarrier = string.Equals(opProfile, "core.cube_storage", StringComparison.Ordinal);
                        if (supplyAfter < 0)
                        {
                            s.MechanismScoreBonus -= 30.0;
                        }
                        else if (supplyAfter == 0 && ownOnMap <= 1)
                        {
                            s.MechanismScoreBonus -= (ctx.ValueProfile.Profile?.FormulaTuning?.CarrierSupplyStarvationPenalty ?? 18.0);
                        }
                        else if (isCubePairCarrier && supplyAfter < 2 && ctx.Round <= 6)
                        {
                            // 多萝西类双标载体在行动轮开启时至少为当回合部署/探索预留 2 枚供应子，避免抽干当回合行动力
                            int safeCount = Math.Max(0, curSupply - 2);
                            int drainedCount = reqCount - safeCount;
                            double drainPen = ctx.ValueProfile.Profile?.FormulaTuning?.CubeCarrierDrainUnitPenalty ?? 3.5;
                            s.MechanismScoreBonus += (safeCount * unitGain - drainedCount * drainPen) * gainScale;
                        }
                        else if (supplyAfter == 0 && ctx.Round <= 6)
                        {
                            s.MechanismScoreBonus += Math.Max(0, reqCount - 1) * unitGain * gainScale + 1.5 * gainScale;
                        }
                        else
                        {
                            double oddRemainderDiscount = (isCubePairCarrier && (reqCount % 2 == 1) && supplyAfter <= 3) ? -1.5 : 0.0;
                            s.MechanismScoreBonus += (reqCount * unitGain + oddRemainderDiscount) * gainScale;
                        }
                    }
                    else
                    {
                        s.MechanismScoreBonus += reqCount * unitGain * gainScale;
                    }
                }
                quantified = true;
                return;
            }

            if (string.Equals(opProfile, "core.facility_card_transfer", StringComparison.Ordinal) ||
                spec.EffectTypeId == LuaDomainEffectTypeIds.MoveFacilityCard)
            {
                s.MechanismScoreBonus += reqCount * 5.0;
                quantified = true;
                return;
            }

            if (spec.EffectTypeId == LuaDomainEffectTypeIds.OperateToken)
            {
                // 如调动衍生 Token（核心指挥塔/特殊位置 token）
                s.MechanismScoreBonus += 6.0;
                quantified = true;
                return;
            }

            hasUncovered = true;
            s.CoverageGaps.Add("item_transfer:" + opProfile);
        }

        private void EvaluateTransferCountSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            CandidateEffectSummary s,
            ref bool quantified,
            ref bool hasUncovered)
        {
            var args = spec.NormalizedArguments;
            var itemIdsProp = GetProp(args, "itemIds");
            int itemCount = itemIdsProp?.Kind == NormalizedValueKind.Array && itemIdsProp.Items != null ? itemIdsProp.Items.Count : 0;
            bool isSequence = spec.EffectTypeId == TransferCountChoiceFlow.SequenceTypeId;
            int maxCount = isSequence ? Math.Max(1, itemCount) : Math.Max(1, ReadInt(args, "maximumCount", Math.Max(1, itemCount)));
            if (itemCount > 0) maxCount = Math.Min(maxCount, itemCount);
            bool allowDecline = !isSequence && ReadBool(args, "allowDecline", true);

            string destZoneId = ReadString(args, "destinationZoneId");
            string srcZoneId = ReadString(args, "sourceZoneId");
            bool isSpendToBox = destZoneId.IndexOf("retired", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                destZoneId.IndexOf("supply", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                destZoneId.IndexOf("box", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (srcZoneId.IndexOf("ability", StringComparison.OrdinalIgnoreCase) >= 0 && destZoneId.IndexOf("ability", StringComparison.OrdinalIgnoreCase) < 0);

            string firstItemId = itemCount > 0 ? (itemIdsProp.Items[0]?.StringValue ?? string.Empty) : string.Empty;
            string markerDefId = string.Empty;
            if (!string.IsNullOrEmpty(firstItemId) && ctx.View?.ItemZones?.Items != null)
            {
                markerDefId = ctx.View.ItemZones.Items
                    .FirstOrDefault(i => i != null && string.Equals(i.ItemId, firstItemId, StringComparison.Ordinal))?.DefinitionId ?? string.Empty;
            }
            double markerUnit = 0.0;
            bool hasTransferMarker = !string.IsNullOrEmpty(markerDefId) &&
                                     ctx.ValueProfile.TryGetSpecialMarkerValue(markerDefId, ctx.Round, out markerUnit);
            double unitGainVal = isSpendToBox
                ? (hasTransferMarker ? -markerUnit : ctx.ValueProfile.GetEffectValue("card.remove_marker", ctx.Round))
                : (hasTransferMarker ? markerUnit : 6.5);

            var unitCostDelta = new AssetDelta();
            var unitCostProp = GetProp(args, "unitCost");
            if (unitCostProp?.Kind == NormalizedValueKind.Object && unitCostProp.Properties != null)
            {
                foreach (var p in unitCostProp.Properties)
                {
                    if (TryParseResourceType(p.Name, out var rt) && p.Value?.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                    {
                        unitCostDelta.AddResource(rt, -checked((int)p.Value.IntegerValue));
                    }
                }
            }

            double unitCostVal = unitCostDelta.IsZero()
                ? 0.0
                : -ctx.ValueProfile.EvaluateDelta(unitCostDelta, ctx.Round, isExchange: true).TotalValue;

            int minK = allowDecline ? 0 : 1;
            int bestK = minK;
            double bestNet = double.NegativeInfinity;
            int curSupplyTc = ctx.SelfPlayer?.InfluenceSupply ?? 20;
            int ownOnMapTc = (!isSpendToBox && !ctx.IgnoreCurrentAffordability && ctx.SelfPlayer != null)
                ? (ctx.View?.Map?.Influences?.Count(i =>
                    i != null && i.PlayerId == ctx.SelfPlayerId && i.OwnerSubject?.SubjectType != "company") ?? 0)
                : 99;
            for (int k = minK; k <= maxCount; k++)
            {
                var kCost = new AssetDelta
                {
                    Originium = unitCostDelta.Originium * k,
                    OriginiumShard = unitCostDelta.OriginiumShard * k,
                    Iron = unitCostDelta.Iron * k,
                    PureOriginium = unitCostDelta.PureOriginium * k,
                    GoldVoucher = unitCostDelta.GoldVoucher * k
                };
                bool affordable = k == 0 || CanAffordDelta(ctx.SelfPlayer?.Resources, kCost);
                if (!affordable && allowDecline) break;
                double starvationPenalty = (!isSpendToBox && !ctx.IgnoreCurrentAffordability && ctx.SelfPlayer != null && k > 0 && curSupplyTc - k == 0 && ownOnMapTc <= 1)
                    ? -(ctx.ValueProfile.Profile?.FormulaTuning?.CarrierSupplyStarvationPenalty ?? 18.0)
                    : 0.0;
                double net = k * (unitGainVal - unitCostVal) + starvationPenalty - (affordable ? 0.0 : 35.0);
                if (net > bestNet)
                {
                    bestNet = net;
                    bestK = k;
                }
            }

            if (bestK > 0)
            {
                s.SelfDelta.Originium += unitCostDelta.Originium * bestK;
                s.SelfDelta.OriginiumShard += unitCostDelta.OriginiumShard * bestK;
                s.SelfDelta.Iron += unitCostDelta.Iron * bestK;
                s.SelfDelta.PureOriginium += unitCostDelta.PureOriginium * bestK;
                s.SelfDelta.GoldVoucher += unitCostDelta.GoldVoucher * bestK;
                if (!unitCostDelta.IsZero()) s.IsExchange = true;
                s.MechanismScoreBonus += bestK * unitGainVal;
            }
            quantified = true;
        }

        private void EvaluateSubActionInvokeSpec(
            EffectSpec spec,
            AnalysisContext ctx,
            int depth,
            CandidateEffectSummary s,
            ref bool quantified,
            ref bool hasUncovered)
        {
            if (depth >= MaxRecursionDepth || ctx.EffectRegistry == null || ctx.PreviewState == null)
            {
                s.MechanismScoreBonus += 6.0;
                quantified = true;
                return;
            }

            var args = spec.NormalizedArguments;
            IList<EffectSpec> costSpecs = null, bodySpecs = null, afterSpecs = null;
            bool ok = false;
            bool omitCost = false;
            bool omitAfter = false;
            bool omitMainAction = false;
            string actionIdForDiag = string.Empty;

            if (spec.EffectTypeId == AbilityActionExecutor.DirectTypeId)
            {
                string itemId = ReadString(args, "itemId");
                string actionId = ReadString(args, "actionId");
                actionIdForDiag = actionId;
                omitCost = ReadBool(args, "omitEntryCost", false);
                omitAfter = ReadBool(args, "omitEntryAfterEffects", false);
                omitMainAction = ReadBool(args, "omitMainAction", false);
                if (!string.IsNullOrEmpty(actionId))
                {
                    ok = ctx.EffectRegistry.TryPreviewAuthorizedActionSpecs(ctx.PreviewState, ctx.SelfPlayerId, itemId, actionId,
                        out costSpecs, out bodySpecs, out afterSpecs);
                }
            }
            else
            {
                string optionId = ReadString(args, "optionId");
                actionIdForDiag = optionId;
                var opt = ctx.View?.AbilityActions?.FirstOrDefault(a => a != null && string.Equals(a.OptionId, optionId, StringComparison.Ordinal));
                if (opt?.SourceRef != null && !string.IsNullOrEmpty(opt.ActionId))
                {
                    ok = ctx.EffectRegistry.TryPreviewAbilityActionSpecs(ctx.PreviewState, opt.SourceRef, opt.ActionId, null,
                        out costSpecs, out bodySpecs, out afterSpecs);
                }
            }

            if (!ok)
            {
                hasUncovered = true;
                s.CoverageGaps.Add("invoke_action_unpreviewed:" + actionIdForDiag);
                return;
            }

            if (!omitCost && costSpecs != null && costSpecs.Count > 0)
            {
                bool prevCost = ctx.DefaultAsCost;
                ctx.DefaultAsCost = true;
                try
                {
                    var cs = EvaluateSpecList(costSpecs, ctx, depth + 1, out bool cq, out bool cunc);
                    MergeSummary(s, cs);
                    quantified |= cq;
                    hasUncovered |= cunc;
                }
                finally { ctx.DefaultAsCost = prevCost; }
            }
            if (bodySpecs != null && bodySpecs.Count > 0)
            {
                bool prevOuter = ctx.OuterConsumesMainAction;
                if (omitMainAction)
                    ctx.OuterConsumesMainAction = true; // 里层已豁免主行动时，禁止再次奖励或双扣抽象主行动
                try
                {
                    var bs = EvaluateSpecList(bodySpecs, ctx, depth + 1, out bool bq, out bool bunc);
                    if (omitMainAction)
                        bs.ConsumesMainAction = false;
                    MergeSummary(s, bs);
                    quantified |= bq;
                    hasUncovered |= bunc;
                }
                finally { ctx.OuterConsumesMainAction = prevOuter; }
            }
            if (!omitAfter && afterSpecs != null && afterSpecs.Count > 0)
            {
                var afs = EvaluateSpecList(afterSpecs, ctx, depth + 1, out bool aq, out bool aunc);
                MergeSummary(s, afs);
                quantified |= aq;
                hasUncovered |= aunc;
            }
            quantified = true;
        }

        private static bool TryResolveOwningSpecsFromView(
            EffectRegistry registry,
            GameState previewState,
            GameStateView view,
            string ownerEffectId,
            int playerId,
            out IList<EffectSpec> specs,
            out bool isCleanup)
        {
            specs = Array.Empty<EffectSpec>();
            isCleanup = false;
            if (registry == null || previewState == null || view?.Effects == null || string.IsNullOrEmpty(ownerEffectId))
                return false;

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var cur = view.Effects.FirstOrDefault(e => e != null && string.Equals(e.EffectId, ownerEffectId, StringComparison.Ordinal));
            while (cur != null && visited.Add(cur.EffectId))
            {
                string typeId = cur.EffectTypeId ?? string.Empty;
                var args = cur.NormalizedArguments;

                if (typeId == CharacterContentEffectExecutor.CleanupOfferTypeId)
                    isCleanup = true;

                // A. 角色模式激活节点
                if (typeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId ||
                    typeId == CharacterAbilityEffectExecutor.AbilityEffectTypeId)
                {
                    string abilityId = ReadString(args, "abilityId");
                    string cardId = ReadRefOrString(args, "cardInstanceId");
                    if (!string.IsNullOrEmpty(abilityId) &&
                        registry.TryPreviewCharacterModeSpecs(previewState, playerId, cardId, abilityId, out _, out var imm, out var cln))
                    {
                        specs = isCleanup ? cln : imm;
                        if (specs != null && specs.Count > 0) return true;
                    }
                }

                // B. 通用 AbilityAction 调用节点（含 effect.ability.action.invoke 的 optionId 溯源与直接 actionId/abilityId）
                string actionId = ReadString(args, "actionId");
                string abilityIdArg = ReadString(args, "abilityId");
                if (string.IsNullOrEmpty(actionId) &&
                    (typeId == AbilityActionExecutor.TypeId || typeId == AbilityActionExecutor.DirectTypeId))
                {
                    string optionId = ReadString(args, "optionId");
                    if (!string.IsNullOrEmpty(optionId))
                    {
                        var matchedOpt = view.AbilityActions?.FirstOrDefault(o => o != null && string.Equals(o.OptionId, optionId, StringComparison.Ordinal));
                        if (matchedOpt != null && matchedOpt.SourceRef != null && !string.IsNullOrEmpty(matchedOpt.ActionId))
                        {
                            var actionArgs = GetProp(args, "arguments");
                            if (registry.TryPreviewAbilityActionSpecs(previewState, matchedOpt.SourceRef, matchedOpt.ActionId, actionArgs, out var c, out var b, out var af))
                            {
                                var mergedOpt = new List<EffectSpec>();
                                if (c != null) mergedOpt.AddRange(c);
                                if (b != null) mergedOpt.AddRange(b);
                                if (af != null) mergedOpt.AddRange(af);
                                specs = mergedOpt;
                                if (specs.Count > 0) return true;
                            }
                        }

                        var decls = registry.GetAllAbilityDeclarationsSummary();
                        var declByAbility = decls
                            .Where(d => d != null && !string.IsNullOrEmpty(d.AbilityId))
                            .ToDictionary(d => d.AbilityId, d => d, StringComparer.Ordinal);
                        foreach (var src in registry.QuerySources(previewState, playerId))
                        {
                            if (src == null || !declByAbility.TryGetValue(src.AbilityId, out var d) || d.Actions == null)
                                continue;
                            foreach (var act in d.Actions)
                            {
                                if (act == null) continue;
                                if (string.Equals(StableIdFactory.Create("ability-action", src.SourceKey, act.ActionId), optionId, StringComparison.Ordinal))
                                {
                                    var actionArgs = GetProp(args, "arguments");
                                    if (registry.TryPreviewAbilityActionSpecs(previewState, src, act.ActionId, actionArgs, out var c, out var b, out var af))
                                    {
                                        var mergedOpt = new List<EffectSpec>();
                                        if (c != null) mergedOpt.AddRange(c);
                                        if (b != null) mergedOpt.AddRange(b);
                                        if (af != null) mergedOpt.AddRange(af);
                                        specs = mergedOpt;
                                        if (specs.Count > 0) return true;
                                    }
                                }
                            }
                        }
                    }
                }
                if (!string.IsNullOrEmpty(actionId))
                {
                    var decls = registry.GetAllAbilityDeclarationsSummary();
                    var ownerDecl = decls.FirstOrDefault(d => d != null && d.Actions != null && d.Actions.Any(a => a != null && a.ActionId == actionId));
                    if (ownerDecl != null)
                    {
                        var srcRef = new AbilitySourceRef
                        {
                            AbilityId = ownerDecl.AbilityId,
                            DefinitionId = ownerDecl.DefinitionId,
                            AuthorizedPlayerId = playerId
                        };
                        if (registry.TryPreviewAbilityActionSpecs(previewState, srcRef, actionId, args, out var cost, out var body, out var after))
                        {
                            var merged = new List<EffectSpec>();
                            if (cost != null) merged.AddRange(cost);
                            if (body != null) merged.AddRange(body);
                            if (after != null) merged.AddRange(after);
                            specs = merged;
                            if (specs.Count > 0) return true;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(abilityIdArg))
                {
                    string itemId = ReadString(args, "itemId");
                    if (registry.TryPreviewAbilitySourceHandlerSpecs(previewState, abilityIdArg, playerId, itemId, "", out specs) && specs.Count > 0)
                        return true;
                }

                // C. 事件卡节点
                if (typeId == EventCardEffectTypeIds.Resolve)
                {
                    string cardId = ReadString(args, "cardId");
                    string choiceId = ReadString(args, "choiceId");
                    string slotId = ReadString(args, "primaryInfluenceSlotId");
                    if (!string.IsNullOrEmpty(cardId) && registry.TryPreviewEventCardSpecs(previewState, playerId, cardId, choiceId, slotId, out specs) && specs.Count > 0)
                        return true;
                }

                // D. 设施入口节点
                if (typeId == FacilityEntryEffectTypeIds.Activate ||
                    typeId == FacilityEntryEffectTypeIds.Build ||
                    typeId == ContentPrimitiveEffectExecutor.ActivateFacilityEntry)
                {
                    string facId = ReadString(args, "facilityId");
                    string instId = ReadRefOrString(args, "instanceId");
                    int? slotIdx = null;
                    if (!string.IsNullOrEmpty(instId))
                    {
                        var built = view?.Map?.Facilities?.FirstOrDefault(f =>
                            f != null && string.Equals(f.ContentInstanceId, instId, StringComparison.Ordinal));
                        if (built != null)
                        {
                            if (string.IsNullOrEmpty(facId)) facId = built.FacilityCardId;
                            if (built.CityBoardSlotIndex >= 0) slotIdx = built.CityBoardSlotIndex;
                        }
                        if (string.IsNullOrEmpty(facId))
                        {
                            var facDef = FacilityCardDatabase.Get(previewState, instId);
                            if (facDef != null) facId = facDef.FacilityId;
                        }
                    }
                    if (!string.IsNullOrEmpty(facId) && registry.TryPreviewFacilityEntrySpecs(previewState, playerId, facId, out specs, slotIdx) && specs.Count > 0)
                        return true;
                }

                // E. 企业特效节点（兼容 ActivateEnterpriseSpecial / UpgradeThenActivate / ActivateAll；从参数、激活事件或已答交互提取 selectedSpecialId）
                if (typeId == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial ||
                    typeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId ||
                    typeId == EnterpriseSpecialSelectionExecutor.ActivateAllTypeId)
                {
                    string specialId = ReadString(args, "specialId");
                    var entIds = GetProp(args, "enterpriseItemIds");
                    string entItemId = entIds?.Kind == NormalizedValueKind.Array && entIds.Items.Count > 0 ? entIds.Items[0]?.StringValue ?? string.Empty : string.Empty;

                    if (string.IsNullOrEmpty(specialId) && view.Events != null)
                    {
                        string expectedActivatedEvId = StableIdFactory.Create("event", cur.EffectId, "special_activated");
                        RuleEventView matchedEv = null;
                        for (int eIdx = view.Events.Count - 1; eIdx >= 0; eIdx--)
                        {
                            var ev = view.Events[eIdx];
                            if (ev == null || !string.Equals(ev.EventType, "EnterpriseSpecialEffectActivated", StringComparison.Ordinal))
                                continue;
                            if (string.Equals(ev.EventId, expectedActivatedEvId, StringComparison.Ordinal))
                            {
                                matchedEv = ev;
                                break;
                            }
                            if (matchedEv == null && ev.PlayerId == cur.PlayerId)
                            {
                                matchedEv = ev;
                            }
                        }
                        if (matchedEv != null)
                        {
                            specialId = ReadString(matchedEv.Payload, "specialId");
                            if (string.IsNullOrEmpty(specialId)) specialId = ReadString(matchedEv.Payload, "abilityId");
                            if (!string.IsNullOrEmpty(matchedEv.TargetEntityId)) entItemId = matchedEv.TargetEntityId;
                            else if (string.IsNullOrEmpty(entItemId)) entItemId = ReadString(matchedEv.Payload, "enterpriseItemId");
                        }
                    }

                    if (string.IsNullOrEmpty(specialId) && view.Interactions != null)
                    {
                        var spInter = view.Interactions.LastOrDefault(inter =>
                            inter != null &&
                            string.Equals(inter.OwnerEffectId, cur.EffectId, StringComparison.Ordinal) &&
                            string.Equals(inter.Kind, "enterprise.special", StringComparison.Ordinal) &&
                            inter.Answer != null);
                        if (spInter != null)
                        {
                            string ansCid = spInter.Answer.Kind == NormalizedValueKind.StableReference
                                ? spInter.Answer.ReferenceId
                                : spInter.Answer.StringValue;
                            if (string.IsNullOrEmpty(ansCid) && spInter.Answer.Kind == NormalizedValueKind.Array && spInter.Answer.Items?.Count > 0)
                            {
                                ansCid = spInter.Answer.Items[0]?.StringValue ?? string.Empty;
                            }
                            int ansIdx = !string.IsNullOrEmpty(ansCid) && spInter.CandidateIds != null
                                ? spInter.CandidateIds.IndexOf(ansCid)
                                : -1;
                            if (ansIdx >= 0)
                            {
                                var specArr = GetProp(spInter.PromptParameters, "candidateSpecialIds");
                                var entArr = GetProp(spInter.PromptParameters, "candidateEnterpriseItemIds");
                                if (specArr?.Kind == NormalizedValueKind.Array && ansIdx < specArr.Items.Count)
                                    specialId = specArr.Items[ansIdx]?.StringValue ?? string.Empty;
                                if (entArr?.Kind == NormalizedValueKind.Array && ansIdx < entArr.Items.Count)
                                    entItemId = entArr.Items[ansIdx]?.StringValue ?? string.Empty;
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(specialId) && registry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, entItemId, specialId, out specs) && specs.Count > 0)
                        return true;
                }

                // F. 企业/科室升级到达奖励节点（EnterpriseEffectExecutor 通过 enterprise.level.changed 派发科室奖励 Condition）
                if ((typeId == LuaDomainEffectTypeIds.UpgradeEnterprise ||
                     typeId == EnterpriseEffectExecutor.ChangeLevelTypeId ||
                     typeId == EnterpriseEffectExecutor.UpgradeAllPlayersTypeId ||
                     typeId == EnterpriseDistinctUpgradeFlow.TypeId ||
                     typeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId) &&
                    view.Events != null)
                {
                    string deptEvId = StableIdFactory.Create("event", cur.EffectId, "department_changed");
                    string arrivalPrefix = StableIdFactory.Create("event", cur.EffectId, "arrival", string.Empty);
                    for (int eIdx = view.Events.Count - 1; eIdx >= 0; eIdx--)
                    {
                        var ev = view.Events[eIdx];
                        if (ev == null ||
                            (ev.EventType != EnterpriseEffectExecutor.LevelChangedEvent &&
                             ev.EventType != EnterpriseEffectExecutor.DepartmentChangedEvent))
                            continue;
                        bool sameSource = string.Equals(ev.EventId, deptEvId, StringComparison.Ordinal) ||
                                          (!string.IsNullOrEmpty(arrivalPrefix) &&
                                           !string.IsNullOrEmpty(ev.EventId) &&
                                           ev.EventId.StartsWith(arrivalPrefix, StringComparison.Ordinal)) ||
                                          ev.PlayerId == playerId;
                        if (!sameSource) continue;
                        string evAbilityId = ReadString(ev.Payload, "abilityId");
                        string evEntItemId = !string.IsNullOrEmpty(ev.TargetEntityId) ? ev.TargetEntityId : ReadString(ev.Payload, "enterpriseItemId");
                        if (!string.IsNullOrEmpty(evAbilityId) &&
                            registry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, evEntItemId, evAbilityId, out specs) &&
                            specs != null && specs.Count > 0)
                        {
                            return true;
                        }
                    }
                }

                if (string.IsNullOrEmpty(cur.ParentEffectId)) break;
                cur = view.Effects.FirstOrDefault(e => e != null && string.Equals(e.EffectId, cur.ParentEffectId, StringComparison.Ordinal));
            }
            return false;
        }

        private static EffectSpec LocateSubSpecForRequest(IList<EffectSpec> specs, InteractionView request)
        {
            if (specs == null || specs.Count == 0 || request == null) return null;

            string targetType = request.Kind == AllocationEffects.InteractionType ? AllocationEffects.TypeId
                : (request.Kind == "action.decline_effect" || request.Kind == "effect.condition.confirm") ? EffectTypeIds.Condition
                : (request.Kind == LuaDomainEffectTypeIds.ChoiceExecutionInteraction || request.Kind == "lua.choice") ? LuaDomainEffectTypeIds.Choice
                : string.Empty;

            if (string.IsNullOrEmpty(targetType))
                return specs.Count == 1 ? specs[0] : null;

            if (targetType == AllocationEffects.TypeId)
            {
                var reqIds = new HashSet<string>(
                    (request.CandidateIds ?? new List<string>()).Where(id => !string.IsNullOrEmpty(id)),
                    StringComparer.Ordinal);
                if (reqIds.Count == 0) return null;

                var allocMatches = new List<EffectSpec>();
                void CollectAlloc(IList<EffectSpec> list, int d)
                {
                    if (list == null || d > MaxRecursionDepth) return;
                    foreach (var sp in list)
                    {
                        if (sp == null) continue;
                        if (sp.EffectTypeId == AllocationEffects.TypeId &&
                            sp.AllocationOptions != null &&
                            sp.NestedEffectGroups != null &&
                            sp.AllocationOptions.Count == sp.NestedEffectGroups.Count &&
                            sp.AllocationOptions.Count == reqIds.Count)
                        {
                            var spIds = new HashSet<string>(
                                sp.AllocationOptions.Where(o => o != null && !string.IsNullOrEmpty(o.Id)).Select(o => o.Id),
                                StringComparer.Ordinal);
                            if (spIds.SetEquals(reqIds))
                            {
                                allocMatches.Add(sp);
                            }
                        }
                        if (sp.Children != null && sp.Children.Count > 0)
                            CollectAlloc(sp.Children, d + 1);
                        if (sp.NestedEffectGroups != null)
                        {
                            foreach (var grp in sp.NestedEffectGroups)
                                CollectAlloc(grp, d + 1);
                        }
                    }
                }
                CollectAlloc(specs, 0);
                // 仅当选项 ID 集合精确一致且唯一匹配时返回，避免同根多组同数分配误配
                return allocMatches.Count == 1 ? allocMatches[0] : null;
            }

            EffectSpec Search(IList<EffectSpec> list, int d, bool strictConditionMatch)
            {
                if (list == null || d > MaxRecursionDepth) return null;
                foreach (var sp in list)
                {
                    if (sp == null) continue;
                    if (sp.EffectTypeId == targetType)
                    {
                        if (targetType == EffectTypeIds.Condition && strictConditionMatch)
                        {
                            string declKey = ReadString(sp.NormalizedArguments, "declinePromptKey");
                            if (!string.IsNullOrEmpty(declKey) && string.Equals(declKey, request.PromptKey, StringComparison.Ordinal))
                                return sp;
                            var reqCostObj = GetProp(request.PromptParameters, "remainingCost") ?? GetProp(request.PromptParameters, "cost");
                            if (reqCostObj?.Kind == NormalizedValueKind.Object && ConditionLeftMatchesCost(sp, reqCostObj))
                                return sp;
                        }
                        else
                        {
                            return sp;
                        }
                    }
                    var found = Search(sp.Children, d + 1, strictConditionMatch);
                    if (found != null) return found;
                    if (sp.NestedEffectGroups != null)
                    {
                        foreach (var grp in sp.NestedEffectGroups)
                        {
                            found = Search(grp, d + 1, strictConditionMatch);
                            if (found != null) return found;
                        }
                    }
                }
                return null;
            }

            if (targetType == EffectTypeIds.Condition)
            {
                var exact = Search(specs, 0, strictConditionMatch: true);
                if (exact != null) return exact;
            }
            return Search(specs, 0, strictConditionMatch: false);
        }

        private static bool ConditionLeftMatchesCost(EffectSpec condSpec, NormalizedValue reqCostObj)
        {
            var left = condSpec?.NestedEffectGroups != null && condSpec.NestedEffectGroups.Count > 0
                ? condSpec.NestedEffectGroups[0]
                : null;
            if (left == null || left.Count == 0 || reqCostObj?.Properties == null) return false;

            var leftResources = new Dictionary<ResourceType, int>();
            foreach (var sp in left)
            {
                if (sp == null || sp.EffectTypeId != ResourceEffectTypeIds.Pay) continue;
                var args = sp.NormalizedArguments;
                var costNode = GetProp(args, "cost");
                if (costNode?.Kind == NormalizedValueKind.Object && costNode.Properties != null)
                {
                    foreach (var p in costNode.Properties)
                    {
                        if (TryParseResourceType(p.Name, out var rt) && p.Value?.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                            leftResources[rt] = (leftResources.TryGetValue(rt, out int c) ? c : 0) + (int)p.Value.IntegerValue;
                    }
                }
                else if (TryParseResourceType(ReadString(args, "resourceType"), out var rt))
                {
                    int amt = ReadInt(args, "amount", 0);
                    if (amt > 0) leftResources[rt] = (leftResources.TryGetValue(rt, out int c) ? c : 0) + amt;
                }
            }
            if (leftResources.Count == 0) return false;

            var reqResources = new Dictionary<ResourceType, int>();
            foreach (var p in reqCostObj.Properties)
            {
                if (TryParseResourceType(p.Name, out var rt) && p.Value?.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                    reqResources[rt] = (reqResources.TryGetValue(rt, out int c) ? c : 0) + (int)p.Value.IntegerValue;
            }
            if (reqResources.Count != leftResources.Count) return false;
            foreach (var kv in reqResources)
            {
                if (!leftResources.TryGetValue(kv.Key, out int lv) || lv != kv.Value) return false;
            }
            return true;
        }

        private static void ApplyFlexibleBasicCost(AssetDelta delta, int totalAmount, IList<NormalizedValue> allowedTypes, AnalysisContext ctx)
        {
            var candidates = new List<(ResourceType Type, double UnitCost, int Have)>();
            var res = ctx.SelfPlayer?.Resources;
            foreach (var item in allowedTypes)
            {
                string name = item?.Kind == NormalizedValueKind.String ? item.StringValue : string.Empty;
                if (!TryParseResourceType(name, out var rt)) continue;
                var kind = ValueProfile.ToAssetKind(rt);
                double price = ctx.ValueProfile.GetEffectiveUnitPrice(kind, ctx.Round);
                int have = Math.Max(0, (res?.Get(rt) ?? 0) + Math.Min(0, ctx.PendingCostDelta?.GetResource(rt) ?? 0));
                candidates.Add((rt, price, have));
            }
            if (candidates.Count == 0)
            {
                delta.Originium -= totalAmount;
                return;
            }

            int remaining = totalAmount;
            // 先从持有足量且单价最低的资源里扣减
            foreach (var c in candidates.OrderBy(x => x.UnitCost).ThenByDescending(x => x.Have))
            {
                if (remaining <= 0) break;
                int curHave = Math.Max(0, c.Have + delta.GetResource(c.Type));
                int take = Math.Min(remaining, curHave);
                if (take > 0)
                {
                    delta.AddResource(c.Type, -take);
                    remaining -= take;
                }
            }
            if (remaining > 0)
            {
                var cheapest = candidates.OrderBy(x => x.UnitCost).First();
                delta.AddResource(cheapest.Type, -remaining);
            }
        }

        private static ResourceType PickHighestValueAllowedResource(NormalizedValue args, AnalysisContext ctx)
        {
            var candidates = new List<ResourceType>();
            var prop = GetProp(args, "allowedResourceTypes") ?? GetProp(args, "resourceTypes") ?? GetProp(args, "options");
            if (prop?.Kind == NormalizedValueKind.Array && prop.Items != null)
            {
                foreach (var it in prop.Items)
                {
                    string s = it?.Kind == NormalizedValueKind.String ? it.StringValue : string.Empty;
                    if (TryParseResourceType(s, out var rt) && !candidates.Contains(rt))
                        candidates.Add(rt);
                }
            }
            if (candidates.Count == 0)
            {
                candidates.Add(ResourceType.Originium);
                candidates.Add(ResourceType.OriginiumShard);
                candidates.Add(ResourceType.Iron);
            }

            ResourceType best = candidates[0];
            double bestVal = double.NegativeInfinity;
            foreach (var rt in candidates)
            {
                double v = ctx.ValueProfile.GetEffectiveUnitPrice(ValueProfile.ToAssetKind(rt), ctx.Round);
                if (v > bestVal)
                {
                    bestVal = v;
                    best = rt;
                }
            }
            return best;
        }

        private static double EstimateBestResourceSaleGain(AnalysisContext ctx)
        {
            var vp = ctx.ValueProfile;
            var ft = vp?.Profile?.FormulaTuning;
            double spreadScale = ft?.SalePreviewSpreadScale ?? 0.65;
            double remUnitBonus = ft?.SalePreviewRemainderUnitBonus ?? 1.20;
            int r = Math.Max(1, ctx.Round);
            double vGold = vp != null ? vp.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, r) : 1.0;
            double spO = (YC.Domain.Economy.ResourceSaleService.OriginiumUnitPrice * vGold) - (vp != null ? vp.GetEffectiveUnitPrice(AssetValueKind.Originium, r) : 3.0);
            double spS = (YC.Domain.Economy.ResourceSaleService.OriginiumShardUnitPrice * vGold) - (vp != null ? vp.GetEffectiveUnitPrice(AssetValueKind.OriginiumShard, r) : 3.0);
            double spI = (YC.Domain.Economy.ResourceSaleService.IronUnitPrice * vGold) - (vp != null ? vp.GetEffectiveUnitPrice(AssetValueKind.Iron, r) : 4.0);
            double spP = (YC.Domain.Economy.ResourceSaleService.PureOriginiumUnitPrice * vGold) - (vp != null ? vp.GetEffectiveUnitPrice(AssetValueKind.PureOriginium, r) : 12.0);

            if (ctx.IgnoreCurrentAffordability)
            {
                double maxPos = Math.Max(0.0, Math.Max(Math.Max(spO * 2.0, spS * 2.0), Math.Max(spI * 2.0, spP)));
                return maxPos * spreadScale + remUnitBonus * 2.5;
            }
            var res = ctx.SelfPlayer?.Resources;
            if (res == null) return 0.0;

            int remO = res.Originium % 9;
            int remS = res.OriginiumShard % 8;
            int remI = res.Iron % 6;
            double spreadGain = Math.Max(0.0, spO) * res.Originium
                              + Math.Max(0.0, spS) * res.OriginiumShard
                              + Math.Max(0.0, spI) * res.Iron
                              + Math.Max(0.0, spP) * res.PureOriginium;
            double ironRemW = ft?.SalePreviewIronRemWeight ?? 1.25;
            double lateCap = ft?.SalePreviewLateCap ?? 16.00;
            double earlyRemR = ft?.SalePreviewEarlyRemRatio ?? 0.45;
            double remGain = (remO + remS + remI * ironRemW) * remUnitBonus;
            if (r >= 6 && (remO + remS + remI) > 0)
            {
                return Math.Min(lateCap, spreadGain * spreadScale + remGain);
            }
            double total = spreadGain * spreadScale + ((res.Originium + res.OriginiumShard + res.Iron) > 0 ? remGain * earlyRemR : 0.0);
            return Math.Max(0.0, total);
        }

        private static IMapQueryService ResolveMapQuery(AnalysisContext ctx)
        {
            if (ctx.MapQuery != null) return ctx.MapQuery;
            string mapId = ctx.View?.MapId ?? string.Empty;
            if (string.IsNullOrEmpty(mapId)) return null;
            return FallbackMapCache.GetOrAdd(mapId, id =>
            {
                try { return new MapQueryService(StaticMapDefinitions.Resolve(id)); }
                catch { return null; }
            });
        }

        private static bool CanAffordDeltaWithPending(ResourceSet resources, AssetDelta delta, AssetDelta pending)
        {
            if (delta == null) return true;
            if (resources == null) return CanAffordDelta(null, delta);
            int pOri = Math.Min(0, pending?.Originium ?? 0);
            int pSh = Math.Min(0, pending?.OriginiumShard ?? 0);
            int pIr = Math.Min(0, pending?.Iron ?? 0);
            int pPure = Math.Min(0, pending?.PureOriginium ?? 0);
            int pGold = Math.Min(0, pending?.GoldVoucher ?? 0);
            if (delta.GoldVoucher < 0 && resources.GoldVoucher + pGold < -delta.GoldVoucher) return false;
            if (delta.Originium < 0 && resources.Originium + pOri < -delta.Originium) return false;
            if (delta.OriginiumShard < 0 && resources.OriginiumShard + pSh < -delta.OriginiumShard) return false;
            if (delta.Iron < 0 && resources.Iron + pIr < -delta.Iron) return false;
            if (delta.PureOriginium < 0 && resources.PureOriginium + pPure < -delta.PureOriginium) return false;
            return true;
        }

        private static void EvaluateClearRouteRoadSpec(NormalizedValue args, AnalysisContext ctx, CandidateEffectSummary s)
        {
            int oppScore = ReadInt(args, "scoreRemovedPlayers", 1);
            int selfScore = ReadInt(args, "scoreExecutor", 1);
            s.SelfDelta.PlaceInfluenceCount += 1;
            s.SelfDelta.Score += selfScore;

            if (!ctx.IgnoreCurrentAffordability && ctx.View?.Map != null)
            {
                var effMap = ResolveMapQuery(ctx);
                if (effMap?.Map?.Routes != null)
                {
                    var roads = new HashSet<string>(ctx.View.Map.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);
                    var candidateRoutes = effMap.Map.Routes.Where(r => r != null && !roads.Contains(r.RouteId)).ToList();
                    if (candidateRoutes.Count == 0)
                    {
                        s.SelfDelta.PlaceInfluenceCount -= 1;
                        s.SelfDelta.Score -= selfScore;
                        return;
                    }
                    if (oppScore > 0)
                    {
                        HashSet<int> minOppSet = null;
                        foreach (var route in candidateRoutes)
                        {
                            var oppsOnRoute = new HashSet<int>();
                            if (ctx.View.Map.Influences != null)
                            {
                                foreach (var inf in ctx.View.Map.Influences)
                                {
                                    if (inf == null || inf.PlayerId <= 0 || inf.PlayerId == ctx.SelfPlayerId) continue;
                                    if (inf.OwnerSubject?.SubjectType == "company") continue;
                                    string rId = inf.RouteId;
                                    if (string.IsNullOrEmpty(rId) && !string.IsNullOrEmpty(inf.SlotId) && inf.SlotId.StartsWith("route:", StringComparison.Ordinal))
                                    {
                                        var parts = inf.SlotId.Split(':');
                                        if (parts.Length >= 2) rId = parts[1];
                                    }
                                    if (string.Equals(rId, route.RouteId, StringComparison.Ordinal))
                                        oppsOnRoute.Add(inf.PlayerId);
                                }
                            }
                            if (oppsOnRoute.Count == 0)
                            {
                                minOppSet = oppsOnRoute;
                                break;
                            }
                            if (minOppSet == null || oppsOnRoute.Count < minOppSet.Count)
                            {
                                minOppSet = oppsOnRoute;
                            }
                        }
                        if (minOppSet != null && minOppSet.Count > 0)
                        {
                            foreach (int pid in minOppSet)
                                AddOpponentDelta(s, pid, d => d.Score += oppScore);
                        }
                    }
                }
            }
            s.MechanismScoreBonus += 2.0;
        }

        private static bool HasFreeFacilityBuildSlot(AnalysisContext ctx, string probeSupplyItemId = "")
        {
            if (ctx.IgnoreCurrentAffordability || ctx.View?.Map?.Facilities == null) return true;
            int occupiedDistinct = ctx.View.Map.Facilities
                .Where(f => f != null && f.PlayerId == ctx.SelfPlayerId && f.CityBoardSlotIndex >= 0)
                .Select(f => f.CityBoardSlotIndex)
                .Distinct()
                .Count();
            if (occupiedDistinct + ctx.ExtraOccupiedBoardSlots < BuildFacilityService.CityBoardSlotCount)
                return true;

            if (ctx.PreviewState != null && ctx.EffectRegistry?.FacilityBuildQueries != null && !string.IsNullOrEmpty(probeSupplyItemId))
            {
                try
                {
                    return ctx.EffectRegistry.FacilityBuildQueries
                        .ResolveSlots(ctx.PreviewState, ctx.SelfPlayerId, probeSupplyItemId)
                        .Any(slot => slot != null && slot.IsOverlay);
                }
                catch { }
            }

            bool hasOverlayCapableEntrepreneur = ctx.View?.Entrepreneurs?.Players?.Any(p =>
                p != null &&
                p.PlayerId == ctx.SelfPlayerId &&
                !string.IsNullOrEmpty(p.DefinitionId) &&
                p.DefinitionId.IndexOf("M13", StringComparison.OrdinalIgnoreCase) >= 0) == true;
            return hasOverlayCapableEntrepreneur && occupiedDistinct < BuildFacilityService.CityBoardSlotCount + 6;
        }

        internal static Dictionary<string, int> ComputeExploreReachableTolls(
            IMapQueryService effMap,
            GameStateView view,
            int selfPlayerId,
            int round,
            int availableGold,
            GameState previewState = null,
            string cityLocationIdOverride = null)
        {
            var result = new Dictionary<string, int>(StringComparer.Ordinal);
            if (view?.Map == null || effMap?.Map?.Locations == null || effMap.Map.Routes == null)
                return result;

            var selfPlayer = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == selfPlayerId);
            bool hasCityOverride = !string.IsNullOrEmpty(cityLocationIdOverride);
            string selfCity = hasCityOverride
                ? cityLocationIdOverride
                : (selfPlayer?.CityLocationId ?? string.Empty);
            if (string.IsNullOrEmpty(selfCity))
                return result;

            var legalTargets = new HashSet<string>(StringComparer.Ordinal);
            if (previewState != null && !hasCityOverride)
            {
                try
                {
                    var expSvc = new ExplorationService(effMap);
                    foreach (string locId in expSvc.GetSelectableLocationIds(previewState, selfPlayerId, allowFacilityEntry: true))
                        legalTargets.Add(locId);
                }
                catch { }
            }
            if (legalTargets.Count == 0 && (previewState == null || hasCityOverride))
            {
                var tokens = new HashSet<string>(StringComparer.Ordinal);
                if (view.Map.ResourceTokens != null)
                {
                    foreach (var t in view.Map.ResourceTokens)
                    {
                        if (t != null && !string.IsNullOrEmpty(t.LocationId)) tokens.Add(t.LocationId);
                    }
                }
                var occupied = new HashSet<string>(StringComparer.Ordinal);
                if (view.Map.Influences != null)
                {
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf != null && !string.IsNullOrEmpty(inf.SlotId)) occupied.Add(inf.SlotId);
                    }
                }
                var otherCities = new HashSet<string>(StringComparer.Ordinal);
                if (view.Players != null)
                {
                    foreach (var p in view.Players)
                    {
                        if (p != null && p.PlayerId != selfPlayerId && !string.IsNullOrEmpty(p.CityLocationId))
                            otherCities.Add(p.CityLocationId);
                    }
                }
                var decks = view.Decks;
                foreach (var loc in effMap.Map.Locations)
                {
                    if (loc == null || tokens.Contains(loc.LocationId) || otherCities.Contains(loc.LocationId)) continue;
                    if (loc.IsRedZone && round < 4) continue;
                    bool hasSlot = false;
                    for (int idx = 0; idx < loc.InfluenceSlotCount; idx++)
                    {
                        if (!occupied.Contains(InfluenceService.GetLocationSlotId(loc.LocationId, idx)))
                        {
                            hasSlot = true;
                            break;
                        }
                    }
                    if (!hasSlot) continue;
                    if (decks != null)
                    {
                        int deckCnt = loc.EventColor == EventColor.Red ? decks.EventDeckRedCount
                            : loc.EventColor == EventColor.Yellow ? decks.EventDeckYellowCount
                            : decks.EventDeckGreenCount;
                        if (deckCnt <= 0) continue;
                    }
                    legalTargets.Add(loc.LocationId);
                }
            }

            if (legalTargets.Count == 0)
                return result;

            var tollByRouteId = new Dictionary<string, int>(StringComparer.Ordinal);
            if (previewState != null)
            {
                try
                {
                    var tollFacts = new RouteTollService(effMap).ReadRouteFacts(previewState, selfPlayerId);
                    foreach (var rf in tollFacts)
                    {
                        if (rf != null && !string.IsNullOrEmpty(rf.RouteId))
                            tollByRouteId[rf.RouteId] = rf.TollGoldVoucherAmount;
                    }
                }
                catch { }
            }
            if (tollByRouteId.Count == 0)
            {
                var roads = new HashSet<string>(view.Map.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);
                var ownRoutes = new HashSet<string>(StringComparer.Ordinal);
                if (view.Map.Influences != null)
                {
                    foreach (var inf in view.Map.Influences)
                    {
                        if (inf == null || inf.PlayerId != selfPlayerId || inf.OwnerSubject?.SubjectType == "company")
                            continue;
                        if (!string.IsNullOrEmpty(inf.RouteId))
                        {
                            ownRoutes.Add(inf.RouteId);
                        }
                        else if (!string.IsNullOrEmpty(inf.SlotId) &&
                                 InfluenceSlotReference.TryParse(effMap, inf.SlotId, out var slotRef, out _) &&
                                 slotRef.Kind == InfluenceSlotKind.Route &&
                                 !string.IsNullOrEmpty(slotRef.RouteId))
                        {
                            ownRoutes.Add(slotRef.RouteId);
                        }
                    }
                }
                foreach (var r in effMap.Map.Routes)
                {
                    if (r == null || string.IsNullOrEmpty(r.RouteId)) continue;
                    tollByRouteId[r.RouteId] = (roads.Contains(r.RouteId) || ownRoutes.Contains(r.RouteId))
                        ? 0
                        : RouteTollService.RouteCostGoldVoucher;
                }
            }

            var adj = new Dictionary<string, List<(string To, int Cost)>>(StringComparer.Ordinal);
            foreach (var r in effMap.Map.Routes)
            {
                if (r == null || string.IsNullOrEmpty(r.RouteId)) continue;
                int cost = tollByRouteId.TryGetValue(r.RouteId, out int c) ? c : RouteTollService.RouteCostGoldVoucher;
                var covered = new List<string>();
                if (r.CoveredLocationIds != null)
                {
                    foreach (string locId in r.CoveredLocationIds)
                    {
                        if (!string.IsNullOrEmpty(locId) && !covered.Contains(locId))
                            covered.Add(locId);
                    }
                }
                if (!string.IsNullOrEmpty(r.FromLocationId) && !covered.Contains(r.FromLocationId))
                    covered.Add(r.FromLocationId);
                if (!string.IsNullOrEmpty(r.ToLocationId) && !covered.Contains(r.ToLocationId))
                    covered.Add(r.ToLocationId);

                for (int i = 0; i < covered.Count; i++)
                {
                    for (int j = 0; j < covered.Count; j++)
                    {
                        if (i == j) continue;
                        if (!adj.TryGetValue(covered[i], out var list))
                        {
                            list = new List<(string To, int Cost)>();
                            adj[covered[i]] = list;
                        }
                        list.Add((covered[j], cost));
                    }
                }
            }

            var dist = new Dictionary<string, int>(StringComparer.Ordinal) { [selfCity] = 0 };
            var unvisited = new HashSet<string>(StringComparer.Ordinal) { selfCity };
            while (unvisited.Count > 0)
            {
                string cur = null;
                int curDist = int.MaxValue;
                foreach (string cand in unvisited)
                {
                    if (dist.TryGetValue(cand, out int cd) && cd < curDist)
                    {
                        curDist = cd;
                        cur = cand;
                    }
                }
                if (cur == null || curDist > availableGold)
                    break;
                unvisited.Remove(cur);
                if (cur != selfCity && legalTargets.Contains(cur))
                {
                    result[cur] = curDist;
                }
                if (!adj.TryGetValue(cur, out var edges)) continue;
                for (int i = 0; i < edges.Count; i++)
                {
                    var (to, w) = edges[i];
                    int nd = curDist + w;
                    if (nd > availableGold) continue;
                    if (!dist.TryGetValue(to, out int old) || nd < old)
                    {
                        dist[to] = nd;
                        unvisited.Add(to);
                    }
                }
            }

            return result;
        }

        private static bool TryFindMinExploreGoldToll(AnalysisContext ctx, out int minGoldToll)
        {
            minGoldToll = 0;
            if (ctx.IgnoreCurrentAffordability || ctx.View?.Map == null)
                return true;

            var effMap = ResolveMapQuery(ctx);
            if (effMap?.Map?.Locations == null || effMap.Map.Routes == null)
                return true;

            string selfCity = ctx.SelfPlayer?.CityLocationId ?? string.Empty;
            if (string.IsNullOrEmpty(selfCity))
                return false;

            int availableGold = Math.Max(0, (ctx.SelfPlayer?.Resources?.GoldVoucher ?? 0) + Math.Min(0, ctx.PendingCostDelta?.GoldVoucher ?? 0));
            var tolls = ComputeExploreReachableTolls(effMap, ctx.View, ctx.SelfPlayerId, ctx.Round, availableGold, ctx.PreviewState);
            if (tolls.Count == 0)
                return false;

            int bestMinToll = int.MaxValue;
            foreach (var kv in tolls)
            {
                if (kv.Value < bestMinToll) bestMinToll = kv.Value;
            }
            if (bestMinToll == int.MaxValue || bestMinToll > availableGold)
                return false;

            minGoldToll = bestMinToll;
            return true;
        }

        private static void EvaluateUnfreeBuildSpec(NormalizedValue args, string payMode, bool consumeMain, AnalysisContext ctx, CandidateEffectSummary s)
        {
            int disc = Math.Max(0, ReadInt(args, "resourceDiscount", 0));
            string sourceKind = ReadString(args, "sourceKind", "supply");
            double boardProg = Math.Max(0.0, ctx.ValueProfile.Profile.BuildFacilityBoardProgressBonus);
            if (ctx.IgnoreCurrentAffordability || ctx.SelfPlayer?.Resources == null)
            {
                s.SelfDelta.BuildFacilityCount += 1;
                // 前瞻自费建设（仍需全额付建房资源与占槽）：仅计“免主行动节奏 + 牌库定向检索”边际净值，不重复全额叠加常规建房的 boardProg
                double discUnitScaled = (ctx.ValueProfile.Profile?.FormulaTuning?.ResourceDiscountUnitValue ?? 3.0) * (2.5 / 3.0);
                double estNet = string.Equals(sourceKind, "deck", StringComparison.OrdinalIgnoreCase)
                    ? (12.0 + boardProg * 0.45 + disc * discUnitScaled)
                    : (7.5 + boardProg * 0.40 + disc * discUnitScaled);
                if (TryConsumeAsBonusAction(consumeMain, ctx))
                {
                    s.ExtraActionCount += 1;
                    s.MechanismScoreBonus += Math.Max(0.0, estNet - ctx.OverflowActionValue);
                }
                else
                {
                    s.MechanismScoreBonus += estNet;
                }
                return;
            }

            var res = ctx.SelfPlayer.Resources;
            int remOri = Math.Max(0, res.Originium + Math.Min(0, ctx.PendingCostDelta?.Originium ?? 0));
            int remShard = Math.Max(0, res.OriginiumShard + Math.Min(0, ctx.PendingCostDelta?.OriginiumShard ?? 0));
            int remIron = Math.Max(0, res.Iron + Math.Min(0, ctx.PendingCostDelta?.Iron ?? 0));
            int remPure = Math.Max(0, res.PureOriginium + Math.Min(0, ctx.PendingCostDelta?.PureOriginium ?? 0));
            int remGold = Math.Max(0, res.GoldVoucher + Math.Min(0, ctx.PendingCostDelta?.GoldVoucher ?? 0));

            double scorePrice = ctx.ValueProfile.GetBaseUnitPrice(AssetValueKind.Score);
            var ftBuildSpec = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
            bool allowGold = string.Equals(payMode, "auto", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(payMode, BuildFacilityService.PaymentModeGold, StringComparison.OrdinalIgnoreCase);
            bool allowRes = string.Equals(payMode, "auto", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(payMode, BuildFacilityService.PaymentModeResources, StringComparison.OrdinalIgnoreCase);

            var ownedUniqueGroups = CollectOwnedUniqueFacilityGroups(ctx);

            if (string.Equals(sourceKind, "deck", StringComparison.OrdinalIgnoreCase))
            {
                if (!HasFreeFacilityBuildSlot(ctx)) return;
                var deckIds = CollectDeckFacilityIds(ctx);
                if (deckIds != null && deckIds.Count > 0)
                {
                    bool anyDeckAffordable = false;
                    double bestDeckNet = double.NegativeInfinity;
                    foreach (string dId in deckIds)
                    {
                        var dDef = ResolveFacilityDefInSpec(ctx, dId);
                        if (dDef == null) continue;
                        if (dDef.Unique && ownedUniqueGroups.Contains(string.IsNullOrEmpty(dDef.UniqueGroupId) ? dDef.FacilityId : dDef.UniqueGroupId))
                            continue;
                        if (!TryComputeCheapestFacilityCostValue(dDef, allowGold, allowRes, remOri, remShard, remIron, remPure, remGold, disc, ctx, out double costVal))
                            continue;
                        anyDeckAffordable = true;
                        double rewVal = ComputeOnBuiltRewardValue(dDef, ctx);
                        // 从整副牌库精确检索单张任意颜色/高直分建筑，自带强选色补齐样式优势
                        double gross = dDef.Score * (scorePrice + ftBuildSpec.FacilityDirectVpSlotBonus * ftBuildSpec.BuildSpecDirectVpSlotScale) + rewVal + (dDef.HasEntryEffect ? ftBuildSpec.BuildSpecEntryEffectEstimate : 0.0) + boardProg + ftBuildSpec.BuildSpecDeckSearchBonus;
                        double net = gross - costVal;
                        if (net > bestDeckNet) bestDeckNet = net;
                    }
                    if (!anyDeckAffordable) return;
                    double cleanDeckNet = Math.Max(0.0, bestDeckNet);
                    s.SelfDelta.BuildFacilityCount += 1;
                    if (TryConsumeAsBonusAction(consumeMain, ctx))
                    {
                        s.ExtraActionCount += 1;
                        s.MechanismScoreBonus += Math.Max(0.0, cleanDeckNet - ctx.OverflowActionValue);
                    }
                    else
                    {
                        s.MechanismScoreBonus += cleanDeckNet;
                    }
                }
                else if (remGold >= 10 || remOri + remShard + remIron + remPure >= 4)
                {
                    double estDeckNet = 16.0 + boardProg + (disc > 0 ? disc * ftBuildSpec.ResourceDiscountUnitValue * (2.5 / 3.0) : 0.0);
                    s.SelfDelta.BuildFacilityCount += 1;
                    if (TryConsumeAsBonusAction(consumeMain, ctx))
                    {
                        s.ExtraActionCount += 1;
                        s.MechanismScoreBonus += Math.Max(0.0, estDeckNet - ctx.OverflowActionValue);
                    }
                    else
                    {
                        s.MechanismScoreBonus += estDeckNet;
                    }
                }
                return;
            }

            List<string> supplyIds = CollectSupplyFacilityIds(ctx);
            if (supplyIds == null)
            {
                if (!HasFreeFacilityBuildSlot(ctx)) return;
                double estNet = 10.0 + boardProg + (disc > 0 ? disc * ftBuildSpec.ResourceDiscountUnitValue * (2.5 / 3.0) : 0.0);
                s.SelfDelta.BuildFacilityCount += 1;
                if (TryConsumeAsBonusAction(consumeMain, ctx))
                {
                    s.ExtraActionCount += 1;
                    s.MechanismScoreBonus += Math.Max(0.0, estNet - ctx.OverflowActionValue);
                }
                else
                {
                    s.MechanismScoreBonus += estNet;
                }
                return;
            }

            string probeSupplyId = supplyIds.FirstOrDefault(id => !string.Equals(id, ctx.ExcludeFacilityItemId, StringComparison.Ordinal)) ?? string.Empty;
            if (!HasFreeFacilityBuildSlot(ctx, probeSupplyId)) return;

            bool anyAffordable = false;
            double bestFollowupNet = double.NegativeInfinity;
            foreach (string facId in supplyIds)
            {
                if (!string.IsNullOrEmpty(ctx.ExcludeFacilityItemId) &&
                    string.Equals(facId, ctx.ExcludeFacilityItemId, StringComparison.Ordinal))
                {
                    continue;
                }

                FacilityCardDefinition def = ResolveFacilityDefInSpec(ctx, facId);
                if (def == null) continue;
                if (def.Unique)
                {
                    string uKey = string.IsNullOrEmpty(def.UniqueGroupId) ? def.FacilityId : def.UniqueGroupId;
                    if (ownedUniqueGroups.Contains(uKey)) continue;
                }

                if (!TryComputeCheapestFacilityCostValue(def, allowGold, allowRes, remOri, remShard, remIron, remPure, remGold, disc, ctx, out double cheapestCostVal))
                    continue;

                anyAffordable = true;
                double rewardVal = ComputeOnBuiltRewardValue(def, ctx);
                double rawBenefit = def.Score * (scorePrice + ftBuildSpec.FacilityDirectVpSlotBonus * ftBuildSpec.BuildSpecDirectVpSlotScale) + rewardVal + (def.HasEntryEffect ? ftBuildSpec.BuildSpecEntryEffectEstimate : 0.0) + boardProg;
                double net = rawBenefit - cheapestCostVal;
                if (net > bestFollowupNet) bestFollowupNet = net;
            }

            if (!anyAffordable)
            {
                // 扣除外层左式代价后买不起供应区任何一座合法设施：净期望收益为 0
                return;
            }

            double cleanSupplyNet = double.IsNegativeInfinity(bestFollowupNet) ? 0.0 : Math.Max(0.0, bestFollowupNet);
            s.SelfDelta.BuildFacilityCount += 1;
            if (TryConsumeAsBonusAction(consumeMain, ctx))
            {
                s.ExtraActionCount += 1;
                s.MechanismScoreBonus += Math.Max(0.0, cleanSupplyNet - ctx.OverflowActionValue);
            }
            else
            {
                s.MechanismScoreBonus += cleanSupplyNet;
            }
        }

        private static double EvaluateBestFreeBuildGrossValue(AnalysisContext ctx)
        {
            double scorePrice = ctx.ValueProfile.GetBaseUnitPrice(AssetValueKind.Score);
            double boardProg = Math.Max(0.0, ctx.ValueProfile.Profile.BuildFacilityBoardProgressBonus);
            var ft = ctx.ValueProfile.Profile?.FormulaTuning ?? new TacticalFormulaParams();
            var ownedUniqueGroups = CollectOwnedUniqueFacilityGroups(ctx);
            var supplyIds = CollectSupplyFacilityIds(ctx);
            double bestGross = 0.0;
            if (supplyIds != null)
            {
                foreach (string facId in supplyIds)
                {
                    if (!string.IsNullOrEmpty(ctx.ExcludeFacilityItemId) &&
                        string.Equals(facId, ctx.ExcludeFacilityItemId, StringComparison.Ordinal))
                        continue;
                    var def = ResolveFacilityDefInSpec(ctx, facId);
                    if (def == null) continue;
                    if (def.Unique && ownedUniqueGroups.Contains(string.IsNullOrEmpty(def.UniqueGroupId) ? def.FacilityId : def.UniqueGroupId))
                        continue;
                    double rew = ComputeOnBuiltRewardValue(def, ctx);
                    double gross = def.Score * (scorePrice + ft.FacilityDirectVpSlotBonus * ft.BuildSpecDirectVpSlotScale) + rew + (def.HasEntryEffect ? ft.BuildSpecEntryEffectEstimate : 0.0) + boardProg;
                    if (gross > bestGross) bestGross = gross;
                }
            }
            if (ctx.HasSupplyRefreshInContext || supplyIds == null || ctx.IgnoreCurrentAffordability)
            {
                // 刷新供应区后或前瞻态下，6 张新鲜市场牌中期望最高直分/入场建筑毛值
                bestGross = Math.Max(bestGross, 22.0 + boardProg);
            }
            return bestGross > 0.0 ? bestGross : (16.0 + boardProg);
        }

        private static HashSet<string> CollectOwnedUniqueFacilityGroups(AnalysisContext ctx)
        {
            var owned = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(ctx.SourceDefinitionId))
            {
                FacilityCardDefinition srcDef = null;
                if (ctx.PreviewState != null) srcDef = FacilityCardDatabase.Get(ctx.PreviewState, ctx.SourceDefinitionId);
                if (srcDef == null) FacilityCardDatabase.TryGet(ctx.SourceDefinitionId, out srcDef);
                if (srcDef != null && srcDef.Unique)
                    owned.Add(string.IsNullOrEmpty(srcDef.UniqueGroupId) ? srcDef.FacilityId : srcDef.UniqueGroupId);
            }
            if (ctx.View?.Map?.Facilities != null)
            {
                foreach (var built in ctx.View.Map.Facilities)
                {
                    if (built == null || built.PlayerId != ctx.SelfPlayerId || string.IsNullOrEmpty(built.FacilityCardId)) continue;
                    FacilityCardDefinition bDef = null;
                    if (ctx.PreviewState != null) bDef = FacilityCardDatabase.Get(ctx.PreviewState, built.FacilityCardId);
                    if (bDef == null) FacilityCardDatabase.TryGet(built.FacilityCardId, out bDef);
                    if (bDef != null && bDef.Unique)
                        owned.Add(string.IsNullOrEmpty(bDef.UniqueGroupId) ? bDef.FacilityId : bDef.UniqueGroupId);
                }
            }
            return owned;
        }

        private static List<string> CollectSupplyFacilityIds(AnalysisContext ctx)
        {
            if (ctx.PreviewState != null && ItemZoneLegacyProjection.IsActive(ctx.PreviewState))
                return FacilityLayerQuery.Supply(ctx.PreviewState).Select(x => x.TopItemId).Where(id => !string.IsNullOrEmpty(id)).ToList();
            if (ctx.View?.Decks?.PublicFacilitySupplyIds != null)
                return ctx.View.Decks.PublicFacilitySupplyIds.ToList();
            return null;
        }

        private static List<string> CollectDeckFacilityIds(AnalysisContext ctx)
        {
            if (ctx.PreviewState?.ItemZones?.Zones != null && ctx.PreviewState.ItemZones.Items != null)
            {
                var deckZones = new HashSet<string>(
                    ctx.PreviewState.ItemZones.Zones
                        .Where(z => z != null && (z.TemplateId == "core.zone.facility_deck" || string.Equals(z.LocalZoneId, "facility_deck", StringComparison.Ordinal)))
                        .Select(z => z.ZoneId),
                    StringComparer.Ordinal);
                if (deckZones.Count > 0)
                {
                    return ctx.PreviewState.ItemZones.Items
                        .Where(it => it != null && deckZones.Contains(it.ZoneId))
                        .Select(it => !string.IsNullOrEmpty(it.DefinitionId) ? it.DefinitionId : it.ItemId)
                        .Where(id => !string.IsNullOrEmpty(id))
                        .ToList();
                }
            }
            return null;
        }

        private static FacilityCardDefinition ResolveFacilityDefInSpec(AnalysisContext ctx, string facId)
        {
            FacilityCardDefinition def = null;
            if (ctx.PreviewState != null) def = FacilityCardDatabase.Get(ctx.PreviewState, facId);
            if (def == null)
            {
                string defId = facId;
                if (ctx.View?.ItemZones?.Items != null)
                {
                    var item = ctx.View.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ItemId, facId, StringComparison.Ordinal));
                    if (item != null && !string.IsNullOrEmpty(item.DefinitionId)) defId = item.DefinitionId;
                }
                FacilityCardDatabase.TryGet(defId, out def);
                if (def == null) FacilityCardDatabase.TryGet(facId, out def);
            }
            return def;
        }

        private static bool TryComputeCheapestFacilityCostValue(
            FacilityCardDefinition def,
            bool allowGold,
            bool allowRes,
            int remOri,
            int remShard,
            int remIron,
            int remPure,
            int remGold,
            int disc,
            AnalysisContext ctx,
            out double cheapestCostVal)
        {
            cheapestCostVal = 0.0;
            bool canGold = allowGold && def.GoldVoucherCost > 0 && remGold >= def.GoldVoucherCost;
            bool canRes = false;
            if (allowRes && def.ResourceCost != null)
            {
                int shortfall = Math.Max(0, def.ResourceCost.Originium - remOri)
                              + Math.Max(0, def.ResourceCost.OriginiumShard - remShard)
                              + Math.Max(0, def.ResourceCost.Iron - remIron)
                              + Math.Max(0, def.ResourceCost.PureOriginium - remPure);
                canRes = shortfall <= disc;
            }
            if (!canGold && !canRes) return false;

            double goldCostVal = canGold
                ? def.GoldVoucherCost * ctx.ValueProfile.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, ctx.Round)
                : double.PositiveInfinity;
            double resCostVal = double.PositiveInfinity;
            if (canRes && def.ResourceCost != null)
            {
                double discUnitVal = ctx.ValueProfile.Profile?.FormulaTuning?.ResourceDiscountUnitValue ?? 3.0;
                resCostVal = def.ResourceCost.Originium * ctx.ValueProfile.GetEffectiveUnitPrice(AssetValueKind.Originium, ctx.Round)
                           + def.ResourceCost.OriginiumShard * ctx.ValueProfile.GetEffectiveUnitPrice(AssetValueKind.OriginiumShard, ctx.Round)
                           + def.ResourceCost.Iron * ctx.ValueProfile.GetEffectiveUnitPrice(AssetValueKind.Iron, ctx.Round)
                           + def.ResourceCost.PureOriginium * ctx.ValueProfile.GetEffectiveUnitPrice(AssetValueKind.PureOriginium, ctx.Round)
                           - disc * discUnitVal;
                resCostVal = Math.Max(0.0, resCostVal);
            }
            cheapestCostVal = Math.Min(goldCostVal, resCostVal);
            if (double.IsInfinity(cheapestCostVal)) cheapestCostVal = 0.0;
            return true;
        }

        private static double ComputeOnBuiltRewardValue(FacilityCardDefinition def, AnalysisContext ctx)
        {
            double rewardVal = 0.0;
            if (def?.OnBuiltReward != null)
            {
                foreach (var kv in def.OnBuiltReward.Enumerate())
                {
                    if (kv.Value == 0) continue;
                    rewardVal += kv.Value * ctx.ValueProfile.GetEffectiveUnitPrice(ValueProfile.ToAssetKind(kv.Key), ctx.Round);
                }
            }
            return rewardVal;
        }

        private static void EvaluateImmediateBoardHarvest(AnalysisContext ctx, CandidateEffectSummary s)
        {
            var effMap = ResolveMapQuery(ctx);
            if (effMap?.Map?.Locations == null)
            {
                s.MechanismScoreBonus += ctx.ValueProfile.GetEffectValue("location.harvest", ctx.Round);
                return;
            }

            // 1. 合法可采集有矿点与免连线地点集合（与正式 extra 采集同源）
            var selectable = new HashSet<string>(StringComparer.Ordinal);
            var freeLocs = new HashSet<string>(StringComparer.Ordinal);
            if (ctx.PreviewState != null)
            {
                try
                {
                    var rc = new ResourceCollectionService(effMap) { RuleRegistry = ctx.EffectRegistry };
                    foreach (string locId in rc.GetSelectableLocationIds(ctx.PreviewState, ctx.SelfPlayerId, extra: true))
                        selectable.Add(locId);
                }
                catch { }

                if (selectable.Count > 0 && ctx.EffectRegistry != null && ctx.SelfPlayer != null)
                {
                    try
                    {
                        var qCtx = new CollectionQueryContext(ctx.SelfPlayerId, "extra", string.Empty, "ai.harvest.preview",
                            ctx.SelfPlayer.CityLocationId ?? string.Empty, ctx.PreviewState.ContentPackHash ?? string.Empty, selectable.ToArray());
                        var freeRes = new CollectionFreeLocationQuery(ctx.EffectRegistry, effMap).Query(ctx.PreviewState, qCtx);
                        if (freeRes?.FreeLocationIds != null)
                        {
                            foreach (string fid in freeRes.FreeLocationIds)
                                freeLocs.Add(fid);
                        }
                    }
                    catch { }
                }
            }
            else if (ctx.View?.Map?.ResourceTokens != null)
            {
                string selfCity = ctx.SelfPlayer?.CityLocationId ?? string.Empty;
                var ownLocs = new HashSet<string>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(selfCity)) ownLocs.Add(selfCity);
                if (ctx.View.Map.Influences != null)
                {
                    foreach (var inf in ctx.View.Map.Influences)
                    {
                        if (inf == null || inf.PlayerId != ctx.SelfPlayerId || inf.OwnerSubject?.SubjectType == "company") continue;
                        if (!string.IsNullOrEmpty(inf.LocationId)) ownLocs.Add(inf.LocationId);
                    }
                }
                foreach (var tok in ctx.View.Map.ResourceTokens)
                {
                    if (tok != null && !string.IsNullOrEmpty(tok.LocationId) && ownLocs.Contains(tok.LocationId))
                        selectable.Add(tok.LocationId);
                }
            }

            if (selectable.Count == 0)
            {
                return;
            }

            // 2. 地块现有矿产映射
            var tokenDeltaByLoc = new Dictionary<string, AssetDelta>(StringComparer.Ordinal);
            if (ctx.View?.Map?.ResourceTokens != null)
            {
                foreach (var tok in ctx.View.Map.ResourceTokens)
                {
                    if (tok == null || tok.Amount <= 0 || string.IsNullOrEmpty(tok.LocationId) || !selectable.Contains(tok.LocationId))
                        continue;
                    if (!tokenDeltaByLoc.TryGetValue(tok.LocationId, out var ld))
                    {
                        ld = new AssetDelta();
                        tokenDeltaByLoc[tok.LocationId] = ld;
                    }
                    ld.AddResource(tok.ResourceType, tok.Amount);
                }
            }

            // 3. 航道费用与归属事实
            var roadRoutes = new HashSet<string>(ctx.View?.Map?.RoadRouteIds ?? new List<string>(), StringComparer.Ordinal);
            var ownInfRoutes = new HashSet<string>(StringComparer.Ordinal);
            var oppByRoute = new Dictionary<string, int>(StringComparer.Ordinal);
            var oppScores = new Dictionary<int, int>();
            if (ctx.View?.Players != null)
            {
                foreach (var p in ctx.View.Players)
                {
                    if (p != null && p.PlayerId > 0) oppScores[p.PlayerId] = p.Score;
                }
            }
            var routeOppSet = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            var routeHasBank = new HashSet<string>(StringComparer.Ordinal);
            if (ctx.View?.Map?.Influences != null)
            {
                foreach (var inf in ctx.View.Map.Influences)
                {
                    if (inf == null) continue;
                    string rId = inf.RouteId;
                    if (string.IsNullOrEmpty(rId) && !string.IsNullOrEmpty(inf.SlotId) && inf.SlotId.StartsWith("route:", StringComparison.Ordinal))
                    {
                        var parts = inf.SlotId.Split(':');
                        if (parts.Length >= 2) rId = parts[1];
                    }
                    if (string.IsNullOrEmpty(rId)) continue;
                    bool isCompany = inf.OwnerSubject?.SubjectType == "company";
                    if (!isCompany && inf.PlayerId == ctx.SelfPlayerId)
                    {
                        ownInfRoutes.Add(rId);
                    }
                    else if (isCompany || inf.PlayerId <= 0)
                    {
                        routeHasBank.Add(rId);
                    }
                    else
                    {
                        if (!routeOppSet.TryGetValue(rId, out var set))
                        {
                            set = new HashSet<int>();
                            routeOppSet[rId] = set;
                        }
                        set.Add(inf.PlayerId);
                    }
                }
            }
            foreach (var kv in routeOppSet)
            {
                if (routeHasBank.Contains(kv.Key)) continue;
                int bestOpp = -1;
                int minScore = int.MaxValue;
                foreach (int pid in kv.Value)
                {
                    int sc = oppScores.TryGetValue(pid, out int v) ? v : 0;
                    if (bestOpp < 0 || sc < minScore) { minScore = sc; bestOpp = pid; }
                }
                if (bestOpp > 0) oppByRoute[kv.Key] = bestOpp;
            }

            // 4. 构造免费航道连通分量并邻接图
            var allLocIds = effMap.Map.Locations.Where(l => l != null && !string.IsNullOrEmpty(l.LocationId)).Select(l => l.LocationId).ToList();
            var freeAdj = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var paidEdges = new List<(string A, string B, string RouteId, int OppPid)>();
            foreach (string lid in allLocIds) freeAdj[lid] = new List<string>();
            if (effMap.Map.Routes != null)
            {
                foreach (var r in effMap.Map.Routes)
                {
                    if (r == null || string.IsNullOrEmpty(r.FromLocationId) || string.IsNullOrEmpty(r.ToLocationId)) continue;
                    if (roadRoutes.Contains(r.RouteId) || ownInfRoutes.Contains(r.RouteId))
                    {
                        if (freeAdj.TryGetValue(r.FromLocationId, out var l1)) l1.Add(r.ToLocationId);
                        if (freeAdj.TryGetValue(r.ToLocationId, out var l2)) l2.Add(r.FromLocationId);
                    }
                    else
                    {
                        int oppPid = oppByRoute.TryGetValue(r.RouteId, out int op) ? op : -1;
                        paidEdges.Add((r.FromLocationId, r.ToLocationId, r.RouteId, oppPid));
                    }
                }
            }

            var compOfLoc = new Dictionary<string, int>(StringComparer.Ordinal);
            var compDeltas = new List<AssetDelta>();
            var queue = new Queue<string>();
            foreach (string root in allLocIds)
            {
                if (compOfLoc.ContainsKey(root)) continue;
                int compId = compDeltas.Count;
                var compDelta = new AssetDelta();
                compOfLoc[root] = compId;
                queue.Enqueue(root);
                while (queue.Count > 0)
                {
                    string cur = queue.Dequeue();
                    if (tokenDeltaByLoc.TryGetValue(cur, out var ld)) AddAssetDelta(compDelta, ld);
                    if (freeAdj.TryGetValue(cur, out var nbrs))
                    {
                        for (int i = 0; i < nbrs.Count; i++)
                        {
                            string nxt = nbrs[i];
                            if (!compOfLoc.ContainsKey(nxt))
                            {
                                compOfLoc[nxt] = compId;
                                queue.Enqueue(nxt);
                            }
                        }
                    }
                }
                compDeltas.Add(compDelta);
            }

            int compCount = compDeltas.Count;
            var reachedComps = new bool[compCount];
            var harvestDelta = new AssetDelta();
            string startLoc = ctx.SelfPlayer?.CityLocationId ?? string.Empty;
            if (!string.IsNullOrEmpty(startLoc) && compOfLoc.TryGetValue(startLoc, out int startComp))
            {
                reachedComps[startComp] = true;
                AddAssetDelta(harvestDelta, compDeltas[startComp]);
            }
            foreach (string fid in freeLocs)
            {
                if (compOfLoc.TryGetValue(fid, out int fComp) && !reachedComps[fComp])
                {
                    reachedComps[fComp] = true;
                    AddAssetDelta(harvestDelta, compDeltas[fComp]);
                }
            }

            // 5. 贪心付费航道扩展（扣除外层左式消耗后的真实起始金券预算，支持 R7/R8 累计库存取整，支持 1 跳空分量桥接）
            int availGold = Math.Max(0, (ctx.SelfPlayer?.Resources?.GoldVoucher ?? 0) + Math.Min(0, ctx.PendingCostDelta?.GoldVoucher ?? 0));
            double goldUnit = ctx.ValueProfile.GetEffectiveUnitPrice(AssetValueKind.GoldVoucher, ctx.Round);
            double oppCoeff = ctx.ValueProfile.Profile.OpponentHarmWeight * (ctx.ValueProfile.Profile?.FormulaTuning?.OpponentBenefitPenaltyRatio ?? 0.60);
            ResourceSet runningInv = null;
            if (ctx.Round >= 7)
            {
                runningInv = ctx.SelfPlayer?.Resources != null ? ctx.SelfPlayer.Resources.Clone() : new ResourceSet();
                ApplyPendingToResourceSet(runningInv, ctx.PendingCostDelta);
                ApplyPendingToResourceSet(runningInv, harvestDelta);
            }

            var compPaidAdj = new List<(int ToComp, int OppPid)>[compCount];
            for (int i = 0; i < compCount; i++) compPaidAdj[i] = new List<(int, int)>();
            foreach (var e in paidEdges)
            {
                if (!compOfLoc.TryGetValue(e.A, out int ca) || !compOfLoc.TryGetValue(e.B, out int cb) || ca == cb) continue;
                compPaidAdj[ca].Add((cb, e.OppPid));
                compPaidAdj[cb].Add((ca, e.OppPid));
            }

            double EvalDeltaValue(AssetDelta d)
            {
                if (d == null || d.IsZero()) return 0.0;
                return ctx.ValueProfile.EvaluateDelta(d, ctx.Round, isExchange: false).TotalValue;
            }

            for (int step = 0; step < 7 && availGold >= 2; step++)
            {
                int bestComp1 = -1;
                int bestOpp1 = -1;
                int bestComp2 = -1;
                int bestOpp2 = -1;
                double bestNet = 0.0;

                for (int c = 0; c < compCount; c++)
                {
                    if (!reachedComps[c]) continue;
                    foreach (var edge in compPaidAdj[c])
                    {
                        int c1 = edge.ToComp;
                        if (reachedComps[c1]) continue;
                        double v1 = EvalDeltaValue(compDeltas[c1]);
                        double toll1 = 2.0 * goldUnit * (edge.OppPid > 0 ? (1.0 + oppCoeff) : 1.0);
                        double net1 = v1 - toll1;
                        if (net1 > bestNet)
                        {
                            bestNet = net1;
                            bestComp1 = c1;
                            bestOpp1 = edge.OppPid;
                            bestComp2 = -1;
                            bestOpp2 = -1;
                        }
                        if (v1 <= 1e-6 && availGold >= 4)
                        {
                            foreach (var edge2 in compPaidAdj[c1])
                            {
                                int c2 = edge2.ToComp;
                                if (c2 == c || reachedComps[c2]) continue;
                                double v2 = EvalDeltaValue(compDeltas[c2]);
                                if (v2 <= 1e-6) continue;
                                double toll2 = 2.0 * goldUnit * (edge2.OppPid > 0 ? (1.0 + oppCoeff) : 1.0);
                                double net2 = v2 - toll1 - toll2;
                                if (net2 > bestNet)
                                {
                                    bestNet = net2;
                                    bestComp1 = c1;
                                    bestOpp1 = edge.OppPid;
                                    bestComp2 = c2;
                                    bestOpp2 = edge2.OppPid;
                                }
                            }
                        }
                    }
                }

                if (bestComp1 < 0 || bestNet <= 0.0) break;

                reachedComps[bestComp1] = true;
                AddAssetDelta(harvestDelta, compDeltas[bestComp1]);
                availGold -= 2;
                harvestDelta.GoldVoucher -= 2;
                if (bestOpp1 > 0) AddOpponentDelta(s, bestOpp1, d => d.GoldVoucher += 2);
                if (runningInv != null)
                {
                    ApplyPendingToResourceSet(runningInv, compDeltas[bestComp1]);
                    runningInv.GoldVoucher = Math.Max(0, runningInv.GoldVoucher - 2);
                }
                if (bestComp2 >= 0)
                {
                    reachedComps[bestComp2] = true;
                    AddAssetDelta(harvestDelta, compDeltas[bestComp2]);
                    availGold -= 2;
                    harvestDelta.GoldVoucher -= 2;
                    if (bestOpp2 > 0) AddOpponentDelta(s, bestOpp2, d => d.GoldVoucher += 2);
                    if (runningInv != null)
                    {
                        ApplyPendingToResourceSet(runningInv, compDeltas[bestComp2]);
                        runningInv.GoldVoucher = Math.Max(0, runningInv.GoldVoucher - 2);
                    }
                }
            }

            AddAssetDelta(s.SelfDelta, harvestDelta);
        }

        private static void ApplyPendingToResourceSet(ResourceSet rs, AssetDelta delta)
        {
            if (rs == null || delta == null) return;
            rs.Originium = Math.Max(0, rs.Originium + delta.Originium);
            rs.OriginiumShard = Math.Max(0, rs.OriginiumShard + delta.OriginiumShard);
            rs.Iron = Math.Max(0, rs.Iron + delta.Iron);
            rs.PureOriginium = Math.Max(0, rs.PureOriginium + delta.PureOriginium);
            rs.GoldVoucher = Math.Max(0, rs.GoldVoucher + delta.GoldVoucher);
        }

        private static string BuildFullCacheKey(GameStateView view, int playerId, string cacheKey)
        {
            var pl = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            return (view?.GameId ?? string.Empty) + "|" +
                   (view?.ContentPackHash ?? string.Empty) + "|" +
                   (view?.StateRevision ?? 0).ToString(CultureInfo.InvariantCulture) + "|" +
                   (view?.Round ?? 0).ToString(CultureInfo.InvariantCulture) + "|" +
                   ((int)(view?.Phase ?? GamePhase.Setup)).ToString(CultureInfo.InvariantCulture) + "|" +
                   (view?.StartPlayerId ?? 0).ToString(CultureInfo.InvariantCulture) + "|" +
                   (pl != null && pl.UsedCharacterThisRound ? "uc1" : "uc0") + "|" +
                   playerId.ToString(CultureInfo.InvariantCulture) + "|" +
                   cacheKey;
        }

        private static void AddOpponentDelta(CandidateEffectSummary summary, int oppPlayerId, Action<AssetDelta> mutator)
        {
            var imp = summary.DirectPlayerImpacts.FirstOrDefault(x => x.TargetPlayerId == oppPlayerId);
            if (imp == null)
            {
                imp = new DirectPlayerImpact { TargetPlayerId = oppPlayerId };
                summary.DirectPlayerImpacts.Add(imp);
            }
            mutator(imp.TargetDelta);
        }

        public static void MergeSummary(CandidateEffectSummary target, CandidateEffectSummary add)
        {
            if (target == null || add == null) return;
            AddAssetDelta(target.SelfDelta, add.SelfDelta);
            target.MechanismScoreBonus += add.MechanismScoreBonus;
            if (add.IsExchange) target.IsExchange = true;
            if (add.IncludesWholeActionBudget) target.IncludesWholeActionBudget = true;
            if (add.ConsumesMainAction) target.ConsumesMainAction = true;
            if (add.IsOverlayBuild) target.IsOverlayBuild = true;
            if (add.GrantsActionRoundCharacterDoubleUse) target.GrantsActionRoundCharacterDoubleUse = true;
            if (add.ActionRoundDoubleUseFallbackAdded) target.ActionRoundDoubleUseFallbackAdded = true;
            if (add.ExtraActionCount > 0 || add.ExtraActionCount < 0) target.ExtraActionCount += add.ExtraActionCount;
            if (add.HasTraversedRoutePlacement) target.HasTraversedRoutePlacement = true;
            target.UnboundCityMoveCount += add.UnboundCityMoveCount;
            target.UnboundExploreCount += add.UnboundExploreCount;
            target.ExplorePlaceholderAdded += add.ExplorePlaceholderAdded;
            target.CityMovePlaceholderAdded += add.CityMovePlaceholderAdded;
            target.BonusCityMoveCount += add.BonusCityMoveCount;
            target.CompanyPlaceInfluenceCount += add.CompanyPlaceInfluenceCount;
            target.CompanyMoveInfluenceCount += add.CompanyMoveInfluenceCount;
            if (!string.IsNullOrEmpty(add.SourceDefinitionId) && string.IsNullOrEmpty(target.SourceDefinitionId))
                target.SourceDefinitionId = add.SourceDefinitionId;
            if (!string.IsNullOrEmpty(add.TargetEnterpriseUpgradeId) && string.IsNullOrEmpty(target.TargetEnterpriseUpgradeId))
                target.TargetEnterpriseUpgradeId = add.TargetEnterpriseUpgradeId;
            if (add.TargetedEnterpriseUpgradeSteps != null && add.TargetedEnterpriseUpgradeSteps.Count > 0)
            {
                foreach (var kv in add.TargetedEnterpriseUpgradeSteps)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value <= 0) continue;
                    target.TargetedEnterpriseUpgradeSteps[kv.Key] =
                        (target.TargetedEnterpriseUpgradeSteps.TryGetValue(kv.Key, out int prevCnt) ? prevCnt : 0) + kv.Value;
                }
            }
            if (add.AllowedWrappedMainActions != null && add.AllowedWrappedMainActions.Count > 0)
            {
                foreach (var act in add.AllowedWrappedMainActions)
                {
                    if (!string.IsNullOrEmpty(act) && !target.AllowedWrappedMainActions.Contains(act))
                        target.AllowedWrappedMainActions.Add(act);
                }
            }
            if (add.DirectPlayerImpacts != null && add.DirectPlayerImpacts.Count > 0)
            {
                foreach (var imp in add.DirectPlayerImpacts)
                {
                    if (imp == null) continue;
                    var existing = target.DirectPlayerImpacts.FirstOrDefault(x => x.TargetPlayerId == imp.TargetPlayerId);
                    if (existing == null)
                    {
                        var copy = new DirectPlayerImpact
                        {
                            TargetPlayerId = imp.TargetPlayerId,
                            IsUnknownAmount = imp.IsUnknownAmount
                        };
                        AddAssetDelta(copy.TargetDelta, imp.TargetDelta);
                        target.DirectPlayerImpacts.Add(copy);
                    }
                    else
                    {
                        AddAssetDelta(existing.TargetDelta, imp.TargetDelta);
                        if (imp.IsUnknownAmount) existing.IsUnknownAmount = true;
                    }
                }
            }
            if (add.CoverageGaps != null && add.CoverageGaps.Count > 0)
            {
                foreach (var gap in add.CoverageGaps)
                {
                    if (!string.IsNullOrEmpty(gap) && !target.CoverageGaps.Contains(gap))
                        target.CoverageGaps.Add(gap);
                }
            }
        }

        private static void CopySummaryInto(CandidateEffectSummary source, CandidateEffectSummary dest)
        {
            if (source == null || dest == null) return;
            dest.SelfDelta = new AssetDelta();
            AddAssetDelta(dest.SelfDelta, source.SelfDelta);
            dest.IsExchange = source.IsExchange;
            dest.IncludesWholeActionBudget = source.IncludesWholeActionBudget;
            dest.ConsumesMainAction = source.ConsumesMainAction;
            dest.IsOverlayBuild = source.IsOverlayBuild;
            dest.GrantsActionRoundCharacterDoubleUse = source.GrantsActionRoundCharacterDoubleUse;
            dest.ActionRoundDoubleUseFallbackAdded = source.ActionRoundDoubleUseFallbackAdded;
            dest.ExtraActionCount = source.ExtraActionCount;
            dest.HasTraversedRoutePlacement = source.HasTraversedRoutePlacement;
            dest.UnboundCityMoveCount = source.UnboundCityMoveCount;
            dest.UnboundExploreCount = source.UnboundExploreCount;
            dest.ExplorePlaceholderAdded = source.ExplorePlaceholderAdded;
            dest.CityMovePlaceholderAdded = source.CityMovePlaceholderAdded;
            dest.BonusCityMoveCount = source.BonusCityMoveCount;
            dest.CompanyPlaceInfluenceCount = source.CompanyPlaceInfluenceCount;
            dest.CompanyMoveInfluenceCount = source.CompanyMoveInfluenceCount;
            dest.TargetEnterpriseUpgradeId = source.TargetEnterpriseUpgradeId ?? string.Empty;
            dest.MechanismScoreBonus = source.MechanismScoreBonus;
            dest.AllowedWrappedMainActions.Clear();
            if (source.AllowedWrappedMainActions != null)
                dest.AllowedWrappedMainActions.AddRange(source.AllowedWrappedMainActions);
            dest.CoverageLevel = source.CoverageLevel;
            if (source.CoverageLevel == ValuationCoverageLevel.Full)
                dest.CoverageGaps.Clear();
            dest.DirectPlayerImpacts.Clear();
            if (source.DirectPlayerImpacts != null)
            {
                foreach (var imp in source.DirectPlayerImpacts)
                {
                    if (imp == null) continue;
                    var impCopy = new DirectPlayerImpact
                    {
                        TargetPlayerId = imp.TargetPlayerId,
                        IsUnknownAmount = imp.IsUnknownAmount
                    };
                    AddAssetDelta(impCopy.TargetDelta, imp.TargetDelta);
                    dest.DirectPlayerImpacts.Add(impCopy);
                }
            }
        }

        private static CandidateEffectSummary CloneSummary(CandidateEffectSummary src)
        {
            var copy = new CandidateEffectSummary
            {
                IsExchange = src.IsExchange,
                IncludesWholeActionBudget = src.IncludesWholeActionBudget,
                ConsumesMainAction = src.ConsumesMainAction,
                IsDeclineOrEnd = src.IsDeclineOrEnd,
                IsOptional = src.IsOptional,
                GrantsActionRoundCharacterDoubleUse = src.GrantsActionRoundCharacterDoubleUse,
                ActionRoundDoubleUseFallbackAdded = src.ActionRoundDoubleUseFallbackAdded,
                SourceCategory = src.SourceCategory,
                SourceDefinitionId = src.SourceDefinitionId,
                TargetLocationId = src.TargetLocationId,
                TargetRouteId = src.TargetRouteId,
                TargetSlotId = src.TargetSlotId,
                FacilityDefinitionId = src.FacilityDefinitionId,
                CityBoardSlotIndex = src.CityBoardSlotIndex,
                IsOverlayBuild = src.IsOverlayBuild,
                ExtraActionCount = src.ExtraActionCount,
                HasTraversedRoutePlacement = src.HasTraversedRoutePlacement,
                UnboundCityMoveCount = src.UnboundCityMoveCount,
                UnboundExploreCount = src.UnboundExploreCount,
                ExplorePlaceholderAdded = src.ExplorePlaceholderAdded,
                CityMovePlaceholderAdded = src.CityMovePlaceholderAdded,
                BonusCityMoveCount = src.BonusCityMoveCount,
                CompanyPlaceInfluenceCount = src.CompanyPlaceInfluenceCount,
                CompanyMoveInfluenceCount = src.CompanyMoveInfluenceCount,
                TargetEnterpriseUpgradeId = src.TargetEnterpriseUpgradeId ?? string.Empty,
                CityStyleId = src.CityStyleId,
                MechanismScoreBonus = src.MechanismScoreBonus,
                AllowedWrappedMainActions = new List<string>(src.AllowedWrappedMainActions ?? new List<string>()),
                CoverageLevel = src.CoverageLevel,
                CoverageGaps = new List<string>(src.CoverageGaps ?? new List<string>())
            };
            AddAssetDelta(copy.SelfDelta, src.SelfDelta);
            if (src.DirectPlayerImpacts != null)
            {
                foreach (var imp in src.DirectPlayerImpacts)
                {
                    if (imp == null) continue;
                    var impCopy = new DirectPlayerImpact
                    {
                        TargetPlayerId = imp.TargetPlayerId,
                        IsUnknownAmount = imp.IsUnknownAmount
                    };
                    AddAssetDelta(impCopy.TargetDelta, imp.TargetDelta);
                    copy.DirectPlayerImpacts.Add(impCopy);
                }
            }
            return copy;
        }

        public static void AddAssetDelta(AssetDelta target, AssetDelta add)
        {
            if (target == null || add == null) return;
            target.Originium += add.Originium;
            target.OriginiumShard += add.OriginiumShard;
            target.Iron += add.Iron;
            target.PureOriginium += add.PureOriginium;
            target.GoldVoucher += add.GoldVoucher;
            target.Score += add.Score;
            target.PlaceInfluenceCount += add.PlaceInfluenceCount;
            target.RemoveInfluenceCount += add.RemoveInfluenceCount;
            target.RemoveOwnInfluenceCount += add.RemoveOwnInfluenceCount;
            target.DelayedRemoveOwnInfluenceCount += add.DelayedRemoveOwnInfluenceCount;
            target.ReplaceInfluenceCount += add.ReplaceInfluenceCount;
            target.MoveInfluenceCount += add.MoveInfluenceCount;
            target.MainActionCount += add.MainActionCount;
            target.EnterpriseUpgradeCount += add.EnterpriseUpgradeCount;
            target.EnterpriseSpecialCount += add.EnterpriseSpecialCount;
            target.CoverCharacterCount += add.CoverCharacterCount;
            target.BuildFacilityCount += add.BuildFacilityCount;
        }

        private static NormalizedValue GetProp(NormalizedValue obj, string name)
        {
            if (obj?.Kind != NormalizedValueKind.Object || obj.Properties == null) return null;
            for (int i = 0; i < obj.Properties.Count; i++)
            {
                if (string.Equals(obj.Properties[i].Name, name, StringComparison.Ordinal))
                    return obj.Properties[i].Value;
            }
            return null;
        }

        private static string ReadString(NormalizedValue obj, string name, string fallback = "")
        {
            var v = GetProp(obj, name);
            if (v == null) return fallback;
            if (v.Kind == NormalizedValueKind.String) return v.StringValue ?? fallback;
            if (v.Kind == NormalizedValueKind.StableReference) return v.ReferenceId ?? fallback;
            return fallback;
        }

        private static string ReadRefOrString(NormalizedValue obj, string name)
        {
            return ReadString(obj, name, string.Empty);
        }

        private static int ReadInt(NormalizedValue obj, string name, int fallback = 0)
        {
            var v = GetProp(obj, name);
            if (v?.Kind == NormalizedValueKind.Integer)
                return unchecked((int)Math.Max(int.MinValue, Math.Min(int.MaxValue, v.IntegerValue)));
            return fallback;
        }

        private static bool ReadBool(NormalizedValue obj, string name, bool fallback = false)
        {
            var v = GetProp(obj, name);
            return v?.Kind == NormalizedValueKind.Boolean ? v.BooleanValue : fallback;
        }

        internal static int ResolveTargetPlayerArg(NormalizedValue obj, int fallback)
        {
            if (obj == null) return fallback;
            foreach (string key in new[] { "targetPlayer", "targetPlayerId", "playerId", "player" })
            {
                int v = ExtractPlayerId(GetProp(obj, key), -1);
                if (v > 0) return v;
            }
            return fallback;
        }

        private static int ReadPlayerArg(NormalizedValue obj, string name, int fallback)
        {
            return ExtractPlayerId(GetProp(obj, name), fallback);
        }

        private static int ExtractPlayerId(NormalizedValue v, int fallback, int depth = 0)
        {
            if (v == null || depth > 4) return fallback;
            if (v.Kind == NormalizedValueKind.Integer) return (int)v.IntegerValue;
            if (v.Kind == NormalizedValueKind.Object && v.Properties != null)
            {
                foreach (string key in new[] { "playerId", "id", "referenceId", "value" })
                {
                    var nested = GetProp(v, key);
                    if (nested != null && !ReferenceEquals(nested, v))
                    {
                        int parsed = ExtractPlayerId(nested, int.MinValue, depth + 1);
                        if (parsed != int.MinValue) return parsed;
                    }
                }
                return fallback;
            }
            string s = v.Kind == NormalizedValueKind.String ? v.StringValue :
                v.Kind == NormalizedValueKind.StableReference ? v.ReferenceId : string.Empty;
            if (string.IsNullOrEmpty(s)) return fallback;
            if (s.StartsWith("p", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ? pid : fallback;
        }

        public static bool TryParseResourceType(string raw, out ResourceType type)
        {
            type = ResourceType.Originium;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string key = raw.Trim().Replace("-", string.Empty).Replace("_", string.Empty).ToLowerInvariant();
            switch (key)
            {
                case "originium":
                case "orirock":
                    type = ResourceType.Originium;
                    return true;
                case "originiumshard":
                    type = ResourceType.OriginiumShard;
                    return true;
                case "iron":
                    type = ResourceType.Iron;
                    return true;
                case "pureoriginium":
                    type = ResourceType.PureOriginium;
                    return true;
                case "gold":
                case "goldvoucher":
                    type = ResourceType.GoldVoucher;
                    return true;
                default:
                    return false;
            }
        }

        internal const string StonehooveEnterpriseDefId = "infected.enterprise.stonehoove_security";
        internal const string CompanyMarkerTypeId = "infected.company_marker";
        internal const string CompanyMarkerDefId = "infected.component.company_marker";

        internal sealed class CompanyInfluenceBoardFacts
        {
            public readonly HashSet<int> ContractHolders = new HashSet<int>();
            public readonly List<int> OpponentContractHolders = new List<int>();
            public readonly Dictionary<int, int> StonehooveLevelByPlayer = new Dictionary<int, int>();
            public bool SelfHasContract;
            public int RemainingContractsInPool;
            public int OnBoardCompanyCount;
            public int CompanySupplyRemaining;
            public int SelfStonehooveLevel = -1;
            public int CoPlayingOpponentCount;
            public int MaxOpponentStonehooveLevel = -1;
            public int MaxNonHolderOpponentStonehooveLevel = -1;
            public double SelfContractProspectWeight;
        }

        internal static bool IsCompanyInfluence(InfluencePlacementView inf)
        {
            return inf != null &&
                   (string.Equals(inf.OwnerSubject?.SubjectType, "company", StringComparison.OrdinalIgnoreCase) ||
                    (inf.PlayerId <= 0 && !string.IsNullOrEmpty(inf.OwnerSubject?.InstanceId)));
        }

        internal static bool IsCompanyOnlyMoveSpec(NormalizedValue args, GameStateView view)
        {
            if (args == null || args.Kind != NormalizedValueKind.Object) return false;
            string promptKey = ReadString(args, "promptKey");
            if (string.Equals(promptKey, "infected.company.move", StringComparison.Ordinal))
                return true;

            var excl = GetProp(args, "excludedSubjectKeys");
            if (excl == null || excl.Kind != NormalizedValueKind.Array || excl.Items == null || excl.Items.Count == 0)
                return false;

            var exclSet = new HashSet<string>(StringComparer.Ordinal);
            bool excludesCompany = false;
            int excludedPlayerCount = 0;
            foreach (var it in excl.Items)
            {
                string key = it?.Kind == NormalizedValueKind.String ? it.StringValue : string.Empty;
                if (string.IsNullOrEmpty(key)) continue;
                exclSet.Add(key);
                if (key.StartsWith("company:", StringComparison.Ordinal)) excludesCompany = true;
                else if (key.StartsWith("player:", StringComparison.Ordinal)) excludedPlayerCount++;
            }
            if (excludesCompany || excludedPlayerCount == 0) return false;

            if (view?.Players != null && view.Players.Count > 0)
            {
                foreach (var p in view.Players)
                {
                    if (p == null || p.PlayerId <= 0) continue;
                    string pk = "player:" + p.PlayerId.ToString(CultureInfo.InvariantCulture);
                    if (!exclSet.Contains(pk)) return false;
                }
                return true;
            }
            return excludedPlayerCount >= 2;
        }

        private struct CachedCompanyFactsEntry
        {
            public string GameId;
            public string ContentPackHash;
            public int StateRevision;
            public int SelfPlayerId;
            public ulong BoardHash;
            public double W4;
            public double W3;
            public double W2;
            public double W1;
            public double W0;
            public CompanyInfluenceBoardFacts Facts;
        }

        [ThreadStatic]
        private static CachedCompanyFactsEntry[] tlsCompanyFactsCache;
        [ThreadStatic]
        private static int tlsCompanyFactsNextSlot;

        private static ulong ComputeCompanyBoardHash(GameStateView view)
        {
            unchecked
            {
                const ulong fnvPrime = 1099511628211UL;
                ulong h = 14695981039346656037UL;
                void MixInt(int v) { h = (h ^ (uint)v) * fnvPrime; }
                void MixStr(string s)
                {
                    h = (h ^ 0xFFUL) * fnvPrime;
                    if (string.IsNullOrEmpty(s)) return;
                    for (int i = 0; i < s.Length; i++) h = (h ^ s[i]) * fnvPrime;
                }

                if (view.Map?.Influences != null)
                {
                    MixInt(view.Map.Influences.Count);
                    for (int i = 0; i < view.Map.Influences.Count; i++)
                    {
                        var inf = view.Map.Influences[i];
                        if (inf == null || !IsCompanyInfluence(inf)) continue;
                        MixStr(inf.LocationId);
                        MixStr(inf.RouteId);
                        MixStr(inf.SlotId);
                    }
                }
                if (view.CompanyControl != null)
                {
                    MixInt(view.CompanyControl.Count);
                    for (int i = 0; i < view.CompanyControl.Count; i++)
                    {
                        var cc = view.CompanyControl[i];
                        if (cc != null) MixInt(cc.PlayerId);
                    }
                }
                if (view.ItemZones?.Items != null)
                {
                    MixInt(view.ItemZones.Items.Count);
                    for (int i = 0; i < view.ItemZones.Items.Count; i++)
                    {
                        var item = view.ItemZones.Items[i];
                        if (item == null) continue;
                        if (string.Equals(item.DefinitionId, CompanyInfluenceRules.ContractDefinitionId, StringComparison.Ordinal) ||
                            string.Equals(item.TypeId, ItemTypeRegistry.ContractTokenTypeId, StringComparison.Ordinal) ||
                            string.Equals(item.TypeId, CompanyMarkerTypeId, StringComparison.Ordinal) ||
                            string.Equals(item.DefinitionId, CompanyMarkerDefId, StringComparison.Ordinal) ||
                            string.Equals(item.DefinitionId, StonehooveEnterpriseDefId, StringComparison.Ordinal) ||
                            (!string.IsNullOrEmpty(item.SlotId) && item.SlotId.StartsWith("level_", StringComparison.Ordinal)))
                        {
                            MixStr(item.DefinitionId);
                            MixStr(item.ZoneId);
                            MixStr(item.SlotId);
                        }
                    }
                }
                return h;
            }
        }

        internal static CompanyInfluenceBoardFacts InspectCompanyInfluenceBoard(GameStateView view, int selfPlayerId, TacticalFormulaParams ft = null)
        {
            var effFt = ft ?? new TacticalFormulaParams();
            if (view == null)
            {
                return new CompanyInfluenceBoardFacts
                {
                    RemainingContractsInPool = 2,
                    CompanySupplyRemaining = 8
                };
            }

            int infCount = view.Map?.Influences?.Count ?? 0;
            int ccCount = view.CompanyControl?.Count ?? 0;
            int itemCount = view.ItemZones?.Items?.Count ?? 0;
            int zoneCount = view.ItemZones?.Zones?.Count ?? 0;
            string packHash = view.ContentPackHash ?? string.Empty;
            bool canCache = !string.IsNullOrEmpty(view.GameId) && view.StateRevision > 0;
            ulong boardHash = canCache ? ComputeCompanyBoardHash(view) : 0UL;
            if (canCache)
            {
                var cacheArr = tlsCompanyFactsCache;
                if (cacheArr != null)
                {
                    for (int ci = 0; ci < cacheArr.Length; ci++)
                    {
                        ref var e = ref cacheArr[ci];
                        if (e.Facts != null &&
                            e.StateRevision == view.StateRevision &&
                            e.SelfPlayerId == selfPlayerId &&
                            e.BoardHash == boardHash &&
                            e.W4 == effFt.CompanyProspectWeightLv4 &&
                            e.W3 == effFt.CompanyProspectWeightLv3 &&
                            e.W2 == effFt.CompanyProspectWeightLv2 &&
                            e.W1 == effFt.CompanyProspectWeightLv1 &&
                            e.W0 == effFt.CompanyProspectWeightLv0 &&
                            string.Equals(e.ContentPackHash, packHash, StringComparison.Ordinal) &&
                            string.Equals(e.GameId, view.GameId, StringComparison.Ordinal))
                        {
                            return e.Facts;
                        }
                    }
                }
            }

            var facts = new CompanyInfluenceBoardFacts();

            if (view.Map?.Influences != null)
            {
                for (int i = 0; i < infCount; i++)
                {
                    if (IsCompanyInfluence(view.Map.Influences[i]))
                        facts.OnBoardCompanyCount++;
                }
            }

            if (view.CompanyControl != null)
            {
                for (int i = 0; i < ccCount; i++)
                {
                    var cc = view.CompanyControl[i];
                    if (cc != null && cc.PlayerId > 0)
                        facts.ContractHolders.Add(cc.PlayerId);
                }
            }

            bool hasContractsPoolZone = false;
            bool hasCompanyMarkersPoolZone = false;
            int contractsInPool = 0;
            int companyMarkersInPool = 0;
            string stonehooveItemId = null;
            List<(string ParentId, int OwnerPid, int Level)> trackMarkers = null;

            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var zoneById = new Dictionary<string, ZoneInstanceState>(zoneCount, StringComparer.Ordinal);
                for (int i = 0; i < zoneCount; i++)
                {
                    var z = view.ItemZones.Zones[i]?.Zone;
                    if (z == null || string.IsNullOrEmpty(z.ZoneId)) continue;
                    zoneById[z.ZoneId] = z;
                    if (z.TemplateId == "core.zone.reward_pool" && z.LocalZoneId == "contracts")
                        hasContractsPoolZone = true;
                    else if (z.TemplateId == "core.zone.reward_pool" && z.LocalZoneId == "company_markers")
                        hasCompanyMarkersPoolZone = true;
                }

                for (int i = 0; i < itemCount; i++)
                {
                    var item = view.ItemZones.Items[i];
                    if (item == null) continue;
                    if (string.Equals(item.DefinitionId, StonehooveEnterpriseDefId, StringComparison.Ordinal) &&
                        !string.IsNullOrEmpty(item.ItemId))
                    {
                        stonehooveItemId = item.ItemId;
                    }
                    if (string.IsNullOrEmpty(item.ZoneId)) continue;
                    if (!zoneById.TryGetValue(item.ZoneId, out var z) || z == null) continue;

                    if (z.TemplateId == "core.zone.player_rewards" && z.OwnerPlayerId > 0 &&
                        string.Equals(item.DefinitionId, CompanyInfluenceRules.ContractDefinitionId, StringComparison.Ordinal))
                    {
                        facts.ContractHolders.Add(z.OwnerPlayerId);
                    }
                    else if (z.TemplateId == "core.zone.reward_pool" && z.LocalZoneId == "contracts" &&
                             (string.Equals(item.DefinitionId, CompanyInfluenceRules.ContractDefinitionId, StringComparison.Ordinal) ||
                              string.Equals(item.TypeId, ItemTypeRegistry.ContractTokenTypeId, StringComparison.Ordinal)))
                    {
                        contractsInPool++;
                    }
                    else if (z.TemplateId == "core.zone.reward_pool" && z.LocalZoneId == "company_markers" &&
                             (string.Equals(item.TypeId, CompanyMarkerTypeId, StringComparison.Ordinal) ||
                              string.Equals(item.DefinitionId, CompanyMarkerDefId, StringComparison.Ordinal)))
                    {
                        companyMarkersInPool++;
                    }
                    else if (z.ParentKind == ZoneParentKind.Item &&
                             z.TemplateId == "core.zone.board_marker_track" &&
                             z.OwnerPlayerId > 0 &&
                             !string.IsNullOrEmpty(z.LocalZoneId) &&
                             z.LocalZoneId.StartsWith("cooperation_", StringComparison.Ordinal) &&
                             int.TryParse(z.LocalZoneId.Substring(12), NumberStyles.None, CultureInfo.InvariantCulture, out int trackOwnerPid) &&
                             trackOwnerPid == z.OwnerPlayerId &&
                             !string.IsNullOrEmpty(item.SlotId) &&
                             item.SlotId.StartsWith("level_", StringComparison.Ordinal) &&
                             int.TryParse(item.SlotId.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out int lvl))
                    {
                        if (trackMarkers == null) trackMarkers = new List<(string, int, int)>(24);
                        trackMarkers.Add((z.ParentId, z.OwnerPlayerId, lvl));
                    }
                }
            }

            facts.RemainingContractsInPool = hasContractsPoolZone
                ? contractsInPool
                : Math.Max(0, 2 - facts.ContractHolders.Count);
            facts.CompanySupplyRemaining = hasCompanyMarkersPoolZone
                ? companyMarkersInPool
                : Math.Max(0, 8 - facts.OnBoardCompanyCount);

            facts.SelfHasContract = selfPlayerId > 0 && facts.ContractHolders.Contains(selfPlayerId);
            foreach (int pid in facts.ContractHolders)
            {
                if (pid > 0 && pid != selfPlayerId)
                    facts.OpponentContractHolders.Add(pid);
            }

            if (trackMarkers != null && view.Players != null)
            {
                string targetParentId = !string.IsNullOrEmpty(stonehooveItemId) ? stonehooveItemId : StonehooveEnterpriseDefId;
                for (int i = 0; i < view.Players.Count; i++)
                {
                    var p = view.Players[i];
                    if (p == null || p.PlayerId <= 0) continue;
                    for (int m = 0; m < trackMarkers.Count; m++)
                    {
                        var tm = trackMarkers[m];
                        if (tm.OwnerPid != p.PlayerId) continue;
                        if (!string.Equals(tm.ParentId, targetParentId, StringComparison.Ordinal)) continue;
                        int lv = tm.Level;
                        facts.StonehooveLevelByPlayer[p.PlayerId] = lv;
                        if (p.PlayerId == selfPlayerId)
                        {
                            facts.SelfStonehooveLevel = lv;
                        }
                        else
                        {
                            if (lv > facts.MaxOpponentStonehooveLevel)
                                facts.MaxOpponentStonehooveLevel = lv;
                            if (!facts.ContractHolders.Contains(p.PlayerId) && lv > facts.MaxNonHolderOpponentStonehooveLevel)
                                facts.MaxNonHolderOpponentStonehooveLevel = lv;
                            if (lv >= 1 || facts.ContractHolders.Contains(p.PlayerId))
                                facts.CoPlayingOpponentCount++;
                        }
                        break;
                    }
                }
            }

            if (facts.SelfHasContract)
            {
                facts.SelfContractProspectWeight = 1.0;
            }
            else if (facts.RemainingContractsInPool <= 0)
            {
                facts.SelfContractProspectWeight = 0.0;
            }
            else if (facts.SelfStonehooveLevel >= 4)
            {
                facts.SelfContractProspectWeight = effFt.CompanyProspectWeightLv4;
            }
            else if (facts.SelfStonehooveLevel == 3)
            {
                facts.SelfContractProspectWeight = effFt.CompanyProspectWeightLv3;
            }
            else if (facts.SelfStonehooveLevel == 2)
            {
                facts.SelfContractProspectWeight = effFt.CompanyProspectWeightLv2;
            }
            else if (facts.SelfStonehooveLevel == 1)
            {
                facts.SelfContractProspectWeight = effFt.CompanyProspectWeightLv1;
            }
            else if (facts.SelfStonehooveLevel == 0)
            {
                facts.SelfContractProspectWeight = effFt.CompanyProspectWeightLv0;
            }
            else
            {
                facts.SelfContractProspectWeight = 0.0;
            }

            if (canCache)
            {
                var cacheArr = tlsCompanyFactsCache;
                if (cacheArr == null)
                {
                    cacheArr = new CachedCompanyFactsEntry[4];
                    tlsCompanyFactsCache = cacheArr;
                }
                int slot = tlsCompanyFactsNextSlot++ & 3;
                cacheArr[slot] = new CachedCompanyFactsEntry
                {
                    GameId = view.GameId,
                    ContentPackHash = packHash,
                    StateRevision = view.StateRevision,
                    SelfPlayerId = selfPlayerId,
                    BoardHash = boardHash,
                    W4 = effFt.CompanyProspectWeightLv4,
                    W3 = effFt.CompanyProspectWeightLv3,
                    W2 = effFt.CompanyProspectWeightLv2,
                    W1 = effFt.CompanyProspectWeightLv1,
                    W0 = effFt.CompanyProspectWeightLv0,
                    Facts = facts
                };
            }

            return facts;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IList<EffectSpec>> StaticDeptAbilitySpecCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, IList<EffectSpec>>(StringComparer.Ordinal);

        internal static bool TryPreviewCachedDepartmentOrSwitchSpecs(
            EffectRegistry registry,
            GameState previewState,
            int playerId,
            string enterpriseItemId,
            string abilityId,
            out IList<EffectSpec> specs)
        {
            specs = null;
            if (registry == null || previewState == null || string.IsNullOrEmpty(abilityId))
                return false;
            string packHash = registry.ContentPackHash ?? previewState.ContentPackHash ?? string.Empty;
            string key = $"{packHash}|{playerId}|{enterpriseItemId ?? string.Empty}|{abilityId}";
            if (StaticDeptAbilitySpecCache.TryGetValue(key, out var cached))
            {
                specs = cached;
                return specs != null && specs.Count > 0;
            }
            if (registry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, enterpriseItemId ?? string.Empty, abilityId, out var resolved) &&
                resolved != null && resolved.Count > 0)
            {
                if (StaticDeptAbilitySpecCache.Count >= 1024)
                    StaticDeptAbilitySpecCache.Clear();
                StaticDeptAbilitySpecCache[key] = resolved;
                specs = resolved;
                return true;
            }
            return false;
        }

        private string ResolveArrivalAbilityForNegativeLevelChange(AnalysisContext ctx, string entRef, int toLv)
        {
            var entDefs = ctx.EffectRegistry?.EnterpriseDefinitions;
            if (entDefs == null || toLv < 1) return string.Empty;

            // 1. 若当前分析的源能力本身属于某个科室奖励（如 structural.level_5.reward），同科室降级仍结算该在位科室的 toLv 奖励
            if (!string.IsNullOrEmpty(ctx.SourceDefinitionId))
            {
                var allEnts = ctx.View?.ItemZones?.Items?
                    .Where(i => i != null && !string.IsNullOrEmpty(i.DefinitionId))
                    .Select(i => i.DefinitionId)
                    .Distinct(StringComparer.Ordinal)
                    .ToList() ?? new List<string>();
                if (!allEnts.Contains("enterprise.rhine_lab"))
                    allEnts.Add("enterprise.rhine_lab");

                foreach (string edId in allEnts)
                {
                    var ed = entDefs.FindEnterprise(edId);
                    if (ed == null) continue;
                    var depts = entDefs.GetDepartmentsForEnterprise(ed.RuntimeId);
                    if (depts == null) continue;
                    for (int d = 0; d < depts.Count; d++)
                    {
                        var dept = depts[d];
                        if (dept?.Rewards == null) continue;
                        bool ownsSource = ctx.SourceDefinitionId.StartsWith(dept.DefinitionId, StringComparison.Ordinal) ||
                                          dept.Rewards.Any(r => r != null && string.Equals(r.AbilityId, ctx.SourceDefinitionId, StringComparison.Ordinal));
                        if (ownsSource)
                        {
                            return dept.Rewards.FirstOrDefault(r => r != null && r.Level == toLv)?.AbilityId ?? string.Empty;
                        }
                    }
                }
            }

            // 2. 否则查盘面当前在位科室或企业本体定义在 toLv 的奖励能力
            if (!string.IsNullOrEmpty(entRef) && ctx.PreviewState != null)
            {
                try
                {
                    var query = new EnterpriseStateQuery(entDefs);
                    string ab = query.GetRewardAbilityId(ctx.PreviewState, entRef, toLv, out _);
                    if (!string.IsNullOrEmpty(ab)) return ab;
                }
                catch
                {
                    // 忽略非实例 ID 的静态前瞻回退
                }
            }
            var fallbackEnt = !string.IsNullOrEmpty(entRef) ? entDefs.FindEnterprise(entRef) : null;
            return fallbackEnt?.Levels?.FirstOrDefault(l => l != null && l.Level == toLv)?.AbilityId ?? string.Empty;
        }

        private void EvaluateSwitchDepartmentSpec(NormalizedValue args, AnalysisContext ctx, CandidateEffectSummary s)
        {
            double swVal = ctx.ValueProfile?.Profile?.FormulaTuning?.SwitchDepartmentValue ?? 6.0;
            var entDefs = ctx.EffectRegistry?.EnterpriseDefinitions;
            if (entDefs == null || ctx.PreviewState == null || ctx.View == null || ctx.DepartmentRecursionDepth >= 2)
            {
                s.MechanismScoreBonus += swVal;
                return;
            }

            string entItemId = ReadRefOrString(args, "enterpriseItemId");
            if (string.IsNullOrEmpty(entItemId)) entItemId = ReadRefOrString(args, "enterpriseId");

            var seatStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(ctx.View, ctx.SelfPlayerId);
            EnterpriseSeatState matchedSeat = default;
            bool foundSeat = false;
            EnterpriseDefinition entDef = null;

            if (!string.IsNullOrEmpty(entItemId))
            {
                for (int i = 0; i < seatStates.Count; i++)
                {
                    if (string.Equals(seatStates[i].ItemId, entItemId, StringComparison.Ordinal) ||
                        string.Equals(seatStates[i].DefId, entItemId, StringComparison.Ordinal))
                    {
                        matchedSeat = seatStates[i];
                        foundSeat = true;
                        entDef = entDefs.FindEnterprise(matchedSeat.DefId);
                        break;
                    }
                }
                if (entDef == null)
                {
                    string resolvedDefId = ctx.View.ItemZones?.Items?
                        .FirstOrDefault(i => i != null && string.Equals(i.ItemId, entItemId, StringComparison.Ordinal))
                        ?.DefinitionId ?? entItemId;
                    entDef = entDefs.FindEnterprise(resolvedDefId);
                }
            }

            if (entDef == null)
            {
                for (int i = 0; i < seatStates.Count; i++)
                {
                    var ed = entDefs.FindEnterprise(seatStates[i].DefId);
                    if (ed != null && (entDefs.GetDepartmentsForEnterprise(ed.RuntimeId)?.Count ?? 0) > 0)
                    {
                        matchedSeat = seatStates[i];
                        foundSeat = true;
                        entDef = ed;
                        if (string.IsNullOrEmpty(entItemId)) entItemId = matchedSeat.ItemId;
                        break;
                    }
                }
            }

            if (entDef == null)
            {
                s.MechanismScoreBonus += swVal;
                return;
            }

            var allDepts = entDefs.GetDepartmentsForEnterprise(entDef.RuntimeId);
            if (allDepts == null || allDepts.Count == 0)
            {
                s.MechanismScoreBonus += swVal;
                return;
            }

            int effectiveLevel = ctx.SwitchDepartmentLevelOverride >= 0
                ? ctx.SwitchDepartmentLevelOverride
                : (foundSeat ? matchedSeat.Level : 0);

            string activeDeptDefId = string.Empty;
            var candidateDepts = new List<DepartmentDefinition>();
            if (!string.IsNullOrEmpty(entItemId) && ctx.PreviewState.ItemZones?.Items != null)
            {
                try
                {
                    var query = new EnterpriseStateQuery(entDefs);
                    string activeItemId = query.GetActiveDepartmentItemId(ctx.PreviewState, entItemId);
                    if (!string.IsNullOrEmpty(activeItemId))
                    {
                        activeDeptDefId = ctx.PreviewState.ItemZones.Items
                            .FirstOrDefault(i => i != null && string.Equals(i.ItemId, activeItemId, StringComparison.Ordinal))
                            ?.DefinitionId ?? string.Empty;
                    }

                    if (!ctx.IgnoreCurrentAffordability)
                    {
                        var candItemIds = query.GetDepartmentCandidates(ctx.PreviewState, entItemId);
                        if (candItemIds != null && candItemIds.Count > 0)
                        {
                            var candDefSet = new HashSet<string>(
                                ctx.PreviewState.ItemZones.Items
                                    .Where(i => i != null && candItemIds.Contains(i.ItemId) && !string.IsNullOrEmpty(i.DefinitionId))
                                    .Select(i => i.DefinitionId),
                                StringComparer.Ordinal);
                            foreach (var d in allDepts)
                            {
                                if (d != null && candDefSet.Contains(d.DefinitionId))
                                    candidateDepts.Add(d);
                            }
                        }
                    }
                }
                catch
                {
                    // 静态投影缺区域时回退按全量科室排除在位科室
                }
            }

            if (candidateDepts.Count == 0)
            {
                foreach (var d in allDepts)
                {
                    if (d == null) continue;
                    if (!ctx.IgnoreCurrentAffordability &&
                        !string.IsNullOrEmpty(activeDeptDefId) &&
                        string.Equals(d.DefinitionId, activeDeptDefId, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    candidateDepts.Add(d);
                }
            }

            var ft = ctx.ValueProfile?.Profile?.FormulaTuning ?? new TacticalFormulaParams();
            double swScale = Math.Max(0.35, Math.Min(2.00, swVal / 6.0));
            DepartmentDefinition activeDept = !string.IsNullOrEmpty(activeDeptDefId)
                ? allDepts.FirstOrDefault(d => d != null && string.Equals(d.DefinitionId, activeDeptDefId, StringComparison.Ordinal))
                : null;

            double ScoreFutureAbove(DepartmentDefinition dept, int baseLv)
            {
                if (dept?.Rewards == null || baseLv >= 5) return 0.0;
                int effBase = Math.Max(1, baseLv);
                double sumFut = 0.0;
                for (int i = 0; i < dept.Rewards.Count; i++)
                {
                    var rew = dept.Rewards[i];
                    if (rew == null || rew.Level <= effBase || string.IsNullOrEmpty(rew.AbilityId)) continue;
                    int dist = rew.Level - effBase;
                    int estRound = Math.Min(8, ctx.Round + Math.Max(0, dist - 1));
                    if (!TryPreviewCachedDepartmentOrSwitchSpecs(ctx.EffectRegistry, ctx.PreviewState, ctx.SelfPlayerId, entItemId ?? string.Empty, rew.AbilityId, out var fSpecs) ||
                        fSpecs == null || fSpecs.Count == 0)
                    {
                        continue;
                    }
                    var fSum = AnalyzeSpecs(
                        fSpecs,
                        ctx.View,
                        ctx.SelfPlayerId,
                        estRound,
                        ctx.ValueProfile,
                        isCleanupContext: false,
                        defaultAsCost: false,
                        cacheKey: $"sw_dept_fut:{entItemId}:{rew.AbilityId}:r{estRound}",
                        sourceCategory: "enterprise.department",
                        sourceDefinitionId: rew.AbilityId,
                        effectRegistry: ctx.EffectRegistry,
                        previewState: ctx.PreviewState,
                        ignoreCurrentAffordability: true,
                        preserveDirectConditionNetValue: true,
                        mapQuery: ctx.MapQuery,
                        overflowActionValue: ctx.OverflowActionValue,
                        departmentRecursionDepth: ctx.DepartmentRecursionDepth + 1);
                    if (fSum == null || fSum.CoverageLevel == ValuationCoverageLevel.Uncovered) continue;
                    double rv = Math.Max(0.0, EvaluateSummaryNetValue(fSum, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, estRound, ctx.OverflowActionValue));
                    double w = dist == 1 ? 1.00 : dist == 2 ? ft.RhineDeptRank2Discount : dist == 3 ? ft.RhineDeptRank3Discount : 0.30;
                    sumFut += rv * w;
                }
                return sumFut;
            }

            // 1 级（或未入轨 0 级）：1 级切换不发放任何即时科室等级奖励
            if (effectiveLevel <= 1)
            {
                if (ctx.IgnoreCurrentAffordability)
                {
                    s.MechanismScoreBonus += Math.Min(3.0, swVal * 0.35);
                    return;
                }
                if (candidateDepts.Count == 0)
                {
                    s.MechanismScoreBonus -= 35.0;
                    return;
                }
                double activeFut = ScoreFutureAbove(activeDept, 1);
                double bestCandFut = 0.0;
                for (int i = 0; i < candidateDepts.Count; i++)
                {
                    double cf = ScoreFutureAbove(candidateDepts[i], 1);
                    if (cf > bestCandFut) bestCandFut = cf;
                }
                double futGain = Math.Max(0.0, bestCandFut - activeFut);
                s.MechanismScoreBonus += (ctx.Round <= 6 && futGain > 1.0)
                    ? Math.Min(3.5, futGain * 0.40 * swScale)
                    : 0.0;
                return;
            }

            // 2~5 级：切换科室后立即按当前合作等级 effectiveLevel 结算新科室的到达奖励！
            if (candidateDepts.Count == 0)
            {
                if (!ctx.IgnoreCurrentAffordability)
                    s.MechanismScoreBonus -= 35.0;
                return;
            }

            double activeFutureAbove = effectiveLevel < 5 ? ScoreFutureAbove(activeDept, effectiveLevel) : 0.0;
            int selfScore = ctx.SelfPlayer?.Score ?? 0;

            if (ctx.IgnoreCurrentAffordability)
            {
                // 前瞻/轨道估值：评估在 effectiveLevel 触发切换科室时的候选科室期望/最优混合收益
                double sumCand = 0.0;
                double bestCandScore = double.NegativeInfinity;
                CandidateEffectSummary bestCandSum = null;
                int validCount = 0;
                for (int i = 0; i < candidateDepts.Count; i++)
                {
                    var d = candidateDepts[i];
                    var immRew = d.Rewards?.FirstOrDefault(r => r != null && r.Level == effectiveLevel);
                    if (immRew == null || string.IsNullOrEmpty(immRew.AbilityId)) continue;
                    if (!TryPreviewCachedDepartmentOrSwitchSpecs(ctx.EffectRegistry, ctx.PreviewState, ctx.SelfPlayerId, entItemId ?? string.Empty, immRew.AbilityId, out var cSpecs) ||
                        cSpecs == null || cSpecs.Count == 0)
                    {
                        continue;
                    }
                    var cSum = AnalyzeSpecs(
                        cSpecs,
                        ctx.View,
                        ctx.SelfPlayerId,
                        ctx.Round,
                        ctx.ValueProfile,
                        isCleanupContext: false,
                        defaultAsCost: false,
                        cacheKey: $"sw_dept_ign:{entItemId}:{immRew.AbilityId}:r{ctx.Round}",
                        sourceCategory: "enterprise.special",
                        sourceDefinitionId: immRew.AbilityId,
                        effectRegistry: ctx.EffectRegistry,
                        previewState: ctx.PreviewState,
                        ignoreCurrentAffordability: true,
                        preserveDirectConditionNetValue: ctx.PreserveDirectConditionNetValue,
                        mapQuery: ctx.MapQuery,
                        overflowActionValue: ctx.OverflowActionValue,
                        departmentRecursionDepth: ctx.DepartmentRecursionDepth + 1);
                    if (cSum == null || cSum.CoverageLevel == ValuationCoverageLevel.Uncovered) continue;
                    double cVal = Math.Max(0.0, EvaluateSummaryNetValue(cSum, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue));
                    sumCand += cVal;
                    validCount++;
                    if (cVal > bestCandScore)
                    {
                        bestCandScore = cVal;
                        bestCandSum = cSum;
                    }
                }
                if (validCount > 0 && bestCandSum != null)
                {
                    double maxW = Math.Max(0.0, Math.Min(1.0, ft.EnterpriseDepartmentMaxBlendWeight));
                    double blended = (sumCand / validCount) * (1.0 - maxW) + Math.Max(0.0, bestCandScore) * maxW;
                    MergeSummary(s, bestCandSum);
                    s.MechanismScoreBonus += (blended - bestCandScore);
                }
                return;
            }

            double bestLiveTotal = double.NegativeInfinity;
            CandidateEffectSummary bestLiveSum = null;
            double bestLiveAlign = 0.0;

            for (int i = 0; i < candidateDepts.Count; i++)
            {
                var d = candidateDepts[i];
                var immRew = d.Rewards?.FirstOrDefault(r => r != null && r.Level == effectiveLevel);
                if (immRew == null || string.IsNullOrEmpty(immRew.AbilityId)) continue;
                if (!TryPreviewCachedDepartmentOrSwitchSpecs(ctx.EffectRegistry, ctx.PreviewState, ctx.SelfPlayerId, entItemId ?? string.Empty, immRew.AbilityId, out var lSpecs) ||
                    lSpecs == null || lSpecs.Count == 0)
                {
                    continue;
                }
                var lSum = AnalyzeSpecs(
                    lSpecs,
                    ctx.View,
                    ctx.SelfPlayerId,
                    ctx.Round,
                    ctx.ValueProfile,
                    isCleanupContext: false,
                    defaultAsCost: false,
                    cacheKey: $"sw_dept_live:{entItemId}:{immRew.AbilityId}:r{ctx.Round}",
                    sourceCategory: "enterprise.special",
                    sourceDefinitionId: immRew.AbilityId,
                    effectRegistry: ctx.EffectRegistry,
                    previewState: ctx.PreviewState,
                    ignoreCurrentAffordability: false,
                    preserveDirectConditionNetValue: false,
                    mapQuery: ctx.MapQuery,
                    overflowActionValue: ctx.OverflowActionValue,
                    departmentRecursionDepth: ctx.DepartmentRecursionDepth + 1);
                if (lSum == null || lSum.CoverageLevel == ValuationCoverageLevel.Uncovered) continue;
                if (lSum.MechanismScoreBonus <= -30.0 ||
                    !CanAffordDelta(ctx.SelfPlayer?.Resources, lSum.SelfDelta, selfScore))
                {
                    continue;
                }

                double immNet = EvaluateSummaryNetValue(lSum, ctx.ValueProfile, ctx.View, ctx.SelfPlayerId, ctx.Round, ctx.OverflowActionValue);
                double futAlign = effectiveLevel < 5 && ctx.Round <= 7
                    ? Math.Max(-1.5, Math.Min(3.0, (ScoreFutureAbove(d, effectiveLevel) - activeFutureAbove) * 0.22 * swScale))
                    : 0.0;
                double candTotal = immNet + futAlign;
                if (candTotal > bestLiveTotal)
                {
                    bestLiveTotal = candTotal;
                    bestLiveSum = lSum;
                    bestLiveAlign = futAlign;
                }
            }

            if (bestLiveSum != null && bestLiveTotal > 0.05)
            {
                MergeSummary(s, bestLiveSum);
                s.MechanismScoreBonus += bestLiveAlign;
            }
            else
            {
                // 当前两个可切换科室的即时到达奖励均不可支付或无正净值时（如均需放弃可选付款条件），不浪费企特发动机会
                s.MechanismScoreBonus += 0.0;
            }
        }
    }
}
