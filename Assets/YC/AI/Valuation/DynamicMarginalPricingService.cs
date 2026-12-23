using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using YC.AI.Contracts;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Valuation
{
    public readonly struct ResourceBracketSpan
    {
        public readonly int EndUnitInclusive;
        public readonly double FloorUnitPrice;
        public readonly bool IsCleanupOrQuick;

        public ResourceBracketSpan(int endUnitInclusive, double floorUnitPrice, bool isCleanupOrQuick)
        {
            EndUnitInclusive = endUnitInclusive;
            FloorUnitPrice = floorUnitPrice;
            IsCleanupOrQuick = isCleanupOrQuick;
        }
    }

    public sealed class ResourceMarginalCurve
    {
        public AssetValueKind Kind;
        public int CurrentInventory;
        public List<ResourceBracketSpan> OutletSpans = new List<ResourceBracketSpan>(4);
        public int CleanupOrQuickOutletCap;
        public int TotalOutletCap;
        public int NearDeficitTarget;
        public double NearDeficitBoost;
        public bool HasEarlyShardScarcity;
        public int SaturationCap;
        public int EndgameUnitsPerBatch;
        public int EndgamePointsPerBatch = 1;
        public double AvgEndgameUnitValue;
        public bool HasCustomEndgameRule;
    }

    /// <summary>
    /// 单个席位在当前观测瞬间的动态边际定价快照（纯只读无副作用）：
    /// 统一承载持续牌/企业/样式创造的单矿燃料出口、库存饱和递减、终局阶梯凑整（含 P07 等自定义计分规则）与自拆触发补偿。
    /// </summary>
    public sealed class SeatDynamicPricingSnapshot
    {
        public string GameId = string.Empty;
        public int ObserverPlayerId;
        public int SeatPlayerId;
        public string ContentPackHash = string.Empty;
        public string ConfigFingerprint = string.Empty;
        public int StateRevision;
        public int Round;
        public int MaxRounds = 8;
        public GamePhase Phase;
        public int RemainingMainActionsInRound;
        public SeatActionBudgetFacts ActionBudget;

        /// <summary>
        /// 处于最终回合且无剩余主行动的清算窗口（末轮采集/末轮收尾/终局计分）：
        /// 超出可用收尾/快速出口的纯剩余资源直接按正式资源计分跨档清算，不给无条件零头奖励。
        /// </summary>
        public bool IsTerminalLiquidationWindow =>
            Round >= (MaxRounds > 0 ? MaxRounds : 8) &&
            RemainingMainActionsInRound <= 0 &&
            (Phase == GamePhase.ResourceCollection ||
             Phase == GamePhase.Cleanup ||
             Phase == GamePhase.FinalScoring);
        public int InfluenceSupply;
        public double RemoveOwnTriggerBonusPerUse;
        public bool HasActivePersistentDoubleUse;
        public int SubstituteBasicTokenCount;
        public double PaymentSubstitutionMarkerValue;
        public List<StructuredOutletSpec> StructuredOutlets = new List<StructuredOutletSpec>();

        public bool HasActiveCleanupConstraintOutlets =>
            IsTerminalLiquidationWindow &&
            StructuredOutlets != null &&
            StructuredOutlets.Any(o => o != null && o.IsCleanupOrQuick);

        /// <summary>
        /// 终局清算窗口且存在可用收尾/快速转换出口时，按联合约束求解器（固定费 + 合计费 + 互斥出口 + 剩余资源计分）
        /// 精确计算整组资源变化 ΔV = V(after) - V(before)，避免各资源独立虚占同一出口或无条件零头失真。
        /// </summary>
        public bool TryEvaluateTerminalConstrainedDelta(AssetDelta delta, ValueProfileService vp, out double netValue)
        {
            netValue = 0.0;
            if (!HasActiveCleanupConstraintOutlets || delta == null || vp == null)
                return false;

            double scorePrice = vp.GetBaseUnitPrice(AssetValueKind.Score);
            var beforeInv = new ResourceSet
            {
                Originium = originiumCurve?.CurrentInventory ?? 0,
                OriginiumShard = shardCurve?.CurrentInventory ?? 0,
                Iron = ironCurve?.CurrentInventory ?? 0,
                PureOriginium = pureOriginiumCurve?.CurrentInventory ?? 0,
                GoldVoucher = goldCurve?.CurrentInventory ?? 0
            };
            var afterInv = new ResourceSet
            {
                Originium = Math.Max(0, beforeInv.Originium + delta.Originium),
                OriginiumShard = Math.Max(0, beforeInv.OriginiumShard + delta.OriginiumShard),
                Iron = Math.Max(0, beforeInv.Iron + delta.Iron),
                PureOriginium = Math.Max(0, beforeInv.PureOriginium + delta.PureOriginium),
                GoldVoucher = Math.Max(0, beforeInv.GoldVoucher + delta.GoldVoucher)
            };

            double EvalResidual(ResourceSet inv)
            {
                double v = 0.0;
                double EvalCurve(ResourceMarginalCurve c, int qty)
                {
                    if (c == null || qty <= 0) return 0.0;
                    if (c.Kind == AssetValueKind.GoldVoucher)
                    {
                        if (c.HasCustomEndgameRule && c.EndgameUnitsPerBatch > 0)
                            return (qty / c.EndgameUnitsPerBatch) * c.EndgamePointsPerBatch * scorePrice + qty * 1e-4 * scorePrice;
                        return qty * 1e-4 * scorePrice;
                    }
                    if (c.EndgameUnitsPerBatch <= 0) return 0.0;
                    return (qty / c.EndgameUnitsPerBatch) * c.EndgamePointsPerBatch * scorePrice;
                }
                v += EvalCurve(originiumCurve, inv.Originium);
                v += EvalCurve(shardCurve, inv.OriginiumShard);
                v += EvalCurve(ironCurve, inv.Iron);
                v += EvalCurve(pureOriginiumCurve, inv.PureOriginium);
                v += EvalCurve(goldCurve, inv.GoldVoucher);
                return v;
            }

            var opps = new List<ResourceUseOpportunity>();
            for (int i = 0; i < StructuredOutlets.Count; i++)
            {
                var so = StructuredOutlets[i];
                if (so == null || !so.IsCleanupOrQuick) continue;
                opps.Add(new ResourceUseOpportunity
                {
                    OpportunityId = $"outlet:{i}:{so.SourceId}",
                    SourceId = so.SourceId,
                    FixedCost = so.FixedCost ?? new AssetDelta(),
                    FlexibleTotalAmount = so.FlexibleTotalAmount,
                    FlexibleAllowedKinds = so.FlexibleAllowedKinds ?? new List<AssetValueKind>(),
                    MaxUses = Math.Max(1, so.MaxUses),
                    OutputDelta = so.OutputDelta ?? new AssetDelta(),
                    ExtraNonResourceOutputValue = Math.Max(0.0, so.DeliverableGrossValue - ((so.OutputDelta?.Score ?? 0) * scorePrice)),
                    IsCleanupOrQuick = true
                });
            }

            var beforeRes = ResourceConstraintSolver.Solve(beforeInv, opps, EvalResidual, scorePrice);
            var afterRes = ResourceConstraintSolver.Solve(afterInv, opps, EvalResidual, scorePrice);
            netValue = (afterRes.TotalOptimalValue - beforeRes.TotalOptimalValue) + delta.Score * scorePrice;
            return true;
        }

        public bool MatchesWindowIdentity(
            string gameId,
            int observerPlayerId,
            int seatPlayerId,
            int round,
            GamePhase phase,
            int stateRevision,
            string configFingerprint,
            string contentPackHash = null)
        {
            return SeatPlayerId == seatPlayerId &&
                   ObserverPlayerId == observerPlayerId &&
                   Round == Math.Max(1, round) &&
                   Phase == phase &&
                   StateRevision == stateRevision &&
                   string.Equals(GameId ?? string.Empty, gameId ?? string.Empty, StringComparison.Ordinal) &&
                   string.Equals(ConfigFingerprint ?? string.Empty, configFingerprint ?? string.Empty, StringComparison.Ordinal) &&
                   (contentPackHash == null || string.Equals(ContentPackHash ?? string.Empty, contentPackHash, StringComparison.Ordinal));
        }

        private readonly ResourceMarginalCurve originiumCurve;
        private readonly ResourceMarginalCurve shardCurve;
        private readonly ResourceMarginalCurve ironCurve;
        private readonly ResourceMarginalCurve goldCurve;
        private readonly ResourceMarginalCurve pureOriginiumCurve;

        public SeatDynamicPricingSnapshot(
            int seatPlayerId,
            int round,
            GamePhase phase,
            int remainingMainActionsInRound,
            int influenceSupply,
            double removeOwnTriggerBonusPerUse,
            bool hasActivePersistentDoubleUse,
            int substituteBasicTokenCount,
            double paymentSubstitutionMarkerValue,
            ResourceMarginalCurve originiumCurve,
            ResourceMarginalCurve shardCurve,
            ResourceMarginalCurve ironCurve,
            ResourceMarginalCurve goldCurve,
            ResourceMarginalCurve pureOriginiumCurve)
        {
            SeatPlayerId = seatPlayerId;
            Round = round;
            Phase = phase;
            RemainingMainActionsInRound = remainingMainActionsInRound;
            InfluenceSupply = influenceSupply;
            RemoveOwnTriggerBonusPerUse = removeOwnTriggerBonusPerUse;
            HasActivePersistentDoubleUse = hasActivePersistentDoubleUse;
            SubstituteBasicTokenCount = substituteBasicTokenCount;
            PaymentSubstitutionMarkerValue = paymentSubstitutionMarkerValue;
            this.originiumCurve = originiumCurve;
            this.shardCurve = shardCurve;
            this.ironCurve = ironCurve;
            this.goldCurve = goldCurve;
            this.pureOriginiumCurve = pureOriginiumCurve;
        }

        public ResourceMarginalCurve GetCurve(AssetValueKind kind)
        {
            switch (kind)
            {
                case AssetValueKind.Originium: return originiumCurve;
                case AssetValueKind.OriginiumShard: return shardCurve;
                case AssetValueKind.Iron: return ironCurve;
                case AssetValueKind.GoldVoucher: return goldCurve;
                case AssetValueKind.PureOriginium: return pureOriginiumCurve;
                default: return null;
            }
        }

        /// <summary>
        /// 按势函数 F(inv) = sum_{u=1..inv} m(u) 计算从当前库存 cur 变为 cur + deltaQty 的积分净值。
        /// 严格保证正向获取与反向支付完全守恒（无套利环），并在分段出口、饱和区间与终局凑整阈值上精确阶跃。
        /// </summary>
        public double EvaluateResourceDelta(AssetValueKind kind, int deltaQty, ValueProfileService vp, int round)
        {
            if (deltaQty == 0 || vp == null) return 0.0;
            if (kind == AssetValueKind.Score)
            {
                return deltaQty * vp.GetEffectiveUnitPrice(AssetValueKind.Score, round);
            }

            var curve = GetCurve(kind);
            if (curve == null)
            {
                return deltaQty * vp.GetEffectiveUnitPrice(kind, round);
            }

            int r = Math.Max(1, round);
            int cur = Math.Max(0, curve.CurrentInventory);
            double sum = 0.0;

            if (deltaQty > 0)
            {
                int target = cur + deltaQty;
                for (int u = cur + 1; u <= target; u++)
                {
                    sum += ComputeUnitMarginalValue(curve, u, vp, r);
                }
                return sum;
            }
            else
            {
                int after = cur + deltaQty;
                int lowPositive = Math.Max(1, after + 1);
                for (int u = lowPositive; u <= cur; u++)
                {
                    sum -= ComputeUnitMarginalValue(curve, u, vp, r);
                }
                if (after < 0)
                {
                    // ignoreCurrentAffordability 前瞻透支部分按第 1 单位边际价计入
                    int overdraft = -after;
                    sum -= overdraft * ComputeUnitMarginalValue(curve, 1, vp, r);
                }
                return sum;
            }
        }

        public double PeekNextUnitMarginalValue(AssetValueKind kind, ValueProfileService vp, int round)
        {
            var curve = GetCurve(kind);
            if (curve == null) return vp.GetEffectiveUnitPrice(kind, round);
            return ComputeUnitMarginalValue(curve, Math.Max(1, curve.CurrentInventory + 1), vp, Math.Max(1, round));
        }

        private double ComputeUnitMarginalValue(ResourceMarginalCurve curve, int unitIndex1Based, ValueProfileService vp, int round)
        {
            int u = Math.Max(1, unitIndex1Based);
            double scorePrice = vp.GetBaseUnitPrice(AssetValueKind.Score);
            var scoringCfg = vp.Profile.ScoringConfig ?? new EndgameScoringConfig();
            double baseUnit = Math.Max(0.05, vp.GetEffectiveUnitPrice(curve.Kind, round));

            if (curve.Kind == AssetValueKind.PureOriginium)
            {
                if (curve.HasCustomEndgameRule)
                {
                    double customPureVal = curve.EndgameUnitsPerBatch > 0
                        ? (curve.EndgamePointsPerBatch * scorePrice) / curve.EndgameUnitsPerBatch
                        : 1.8; // 若规则移除了至纯源石终局直分，仅保留卖 6 金的流动性底价
                    double ratio = customPureVal / Math.Max(1.0, scorePrice);
                    return baseUnit * ratio;
                }
                return baseUnit;
            }

            double val = baseUnit;

            // 1. 自定义终局资源计分规则（如 P07）在 R5-R8 对基准单价的牵引
            if (curve.HasCustomEndgameRule && round >= 5)
            {
                double customBlend = Math.Min(0.80, (round - 4) * 0.22);
                val = val * (1.0 - customBlend) + curve.AvgEndgameUnitValue * customBlend;
            }

            // 2. 已激活持续牌 / 企业特效 / 城市样式的专项燃料分段出口保底单价
            if (curve.OutletSpans != null && curve.OutletSpans.Count > 0 && u <= curve.TotalOutletCap)
            {
                for (int i = 0; i < curve.OutletSpans.Count; i++)
                {
                    if (u <= curve.OutletSpans[i].EndUnitInclusive)
                    {
                        if (curve.OutletSpans[i].FloorUnitPrice > val)
                            val = curve.OutletSpans[i].FloorUnitPrice;
                        break;
                    }
                }
            }

            // 3. 红区前中期源石碎刚需 & 供应区高价值设施差 1~2 矿凑齐的缺口溢价
            var ftUnit = vp?.Profile?.FormulaTuning;
            if (curve.HasEarlyShardScarcity && u <= 2 && round <= 6)
            {
                val = Math.Max(val, baseUnit + (ftUnit?.EarlyShardScarcityUnitPremium ?? 1.15));
            }
            if (curve.NearDeficitTarget > 0 && u <= curve.NearDeficitTarget && curve.NearDeficitBoost > 0.0 && round <= 7)
            {
                val += curve.NearDeficitBoost;
            }

            // 4. 库存溢出边际递减（超出本局发动机与建房消化上限的囤积部分向终局保底汇率衰减）
            if (u > curve.SaturationCap)
            {
                int excess = u - curve.SaturationCap;
                double decay = Math.Exp(-(ftUnit?.InventoryOverflowDecayRate ?? 0.30) * excess);
                if (val > curve.AvgEndgameUnitValue)
                {
                    val = curve.AvgEndgameUnitValue + (val - curve.AvgEndgameUnitValue) * decay;
                }
            }

            // 5. R7-R8 终局阶梯凑整（6 铁 / 8 碎 / 9 岩 = 1VP，余金平局权重，或 P07 自定义倍率）
            if (IsTerminalLiquidationWindow && u > curve.CleanupOrQuickOutletCap)
            {
                // 最终回合清算窗口（末轮采集/末轮收尾且无后续常规行动）：超出可用收尾/快速出口的部分严格按正式资源计分跨档计价，
                // 撤掉无条件零头奖励；金券仅保留极小同分裁决权重，绝不压过任何整胜利分。
                if (curve.Kind == AssetValueKind.GoldVoucher)
                {
                    if (curve.HasCustomEndgameRule && curve.EndgameUnitsPerBatch > 0)
                    {
                        double customBatch = curve.EndgamePointsPerBatch * scorePrice;
                        return (u % curve.EndgameUnitsPerBatch == 0) ? customBatch : 1e-4 * scorePrice;
                    }
                    return 1e-4 * scorePrice;
                }
                int k = curve.EndgameUnitsPerBatch;
                if (k <= 0) return 0.0;
                double batchValue = curve.EndgamePointsPerBatch * scorePrice;
                return (u % k == 0) ? batchValue : 0.0;
            }

            if (round >= 7 && u > curve.CleanupOrQuickOutletCap)
            {
                double stepVal = ComputeEndgameStepValue(curve, u, scorePrice, scoringCfg.TailFractionDiscount, scoringCfg.GoldVoucherTiebreakWeight);
                double wEnd = 0.0;
                if (round >= 8)
                {
                    if (RemainingMainActionsInRound <= 0)
                    {
                        // R8 第二主行动已执行完毕但尚未进入清算窗口（如 AR2 刚行动完、还有采集）：高权重向终局阶梯收敛
                        wEnd = 1.0;
                    }
                    else if (RemainingMainActionsInRound == 1)
                    {
                        wEnd = u <= curve.TotalOutletCap
                            ? (ftUnit?.EndgameStepWeightR8OneActInOutlet ?? 0.15)
                            : (ftUnit?.EndgameStepWeightR8OneActExcess ?? 0.78);
                    }
                    else
                    {
                        wEnd = u <= curve.TotalOutletCap
                            ? (ftUnit?.EndgameStepWeightR8TwoActInOutlet ?? 0.10)
                            : (ftUnit?.EndgameStepWeightR8TwoActExcess ?? 0.50);
                    }
                }
                else // round == 7
                {
                    if (u > curve.TotalOutletCap + 2)
                        wEnd = ftUnit?.EndgameStepWeightR7Excess ?? 0.28;
                }

                if (wEnd > 0.0)
                {
                    val = val * (1.0 - wEnd) + stepVal * wEnd;
                }
            }

            return Math.Max(0.01, val);
        }

        private static double ComputeEndgameStepValue(
            ResourceMarginalCurve curve,
            int unitIndex1Based,
            double scorePrice,
            double tailDiscount,
            double goldTiebreakWeight)
        {
            int k = curve.EndgameUnitsPerBatch;
            if (k <= 0)
            {
                return curve.Kind == AssetValueKind.GoldVoucher ? Math.Max(0.02, goldTiebreakWeight) : 0.05;
            }

            double batchValue = curve.EndgamePointsPerBatch * scorePrice;
            if (k == 1)
            {
                return batchValue;
            }

            double clampedTail = Math.Max(0.0, Math.Min(0.95, tailDiscount));
            if (unitIndex1Based % k == 0)
            {
                // 跨过整分线（如第 6 铁、第 8 碎、第 9 岩、P07 第 25 金）：回收前面 k-1 个零头的折价差额，严格满足 sum_{1..k} == batchValue
                return (1.0 - ((k - 1.0) / k) * clampedTail) * batchValue;
            }
            return (clampedTail / k) * batchValue;
        }
    }

    /// <summary>
    /// 提取盘面已激活持续引擎 / 已解锁企业与样式出口 / 支付替代 / 终局计分修正，并构建分段边际定价快照。
    /// </summary>
    public static class DynamicMarginalPricingService
    {
        private const int MaxBoardPlanCacheEntries = 256;
        private static readonly object boardCacheLock = new object();
        private static readonly Dictionary<string, DynamicBoardEnginePlan> boardPlanCache =
            new Dictionary<string, DynamicBoardEnginePlan>(StringComparer.Ordinal);

        public static string BuildBoardEngineSignature(GameStateView view, int playerId)
        {
            if (view == null || playerId <= 0) return string.Empty;
            var sb = new StringBuilder(192);
            sb.Append(view.GameId ?? string.Empty).Append('|')
              .Append(view.ContentPackHash ?? string.Empty).Append('|')
              .Append(view.ViewerPlayerId).Append('|')
              .Append(Math.Max(1, view.Round)).Append('|')
              .Append((int)view.Phase).Append('|')
              .Append(playerId).Append('|');

            var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            sb.Append(self?.InfluenceSupply > 0 ? '1' : '0').Append('|');

            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var cardMarkerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                var activeZoneIds = new HashSet<string>(StringComparer.Ordinal);
                var supplyZoneIds = new HashSet<string>(StringComparer.Ordinal);

                foreach (var zv in view.ItemZones.Zones)
                {
                    var z = zv?.Zone;
                    if (z == null) continue;
                    string tpl = z.TemplateId ?? string.Empty;
                    string loc = z.LocalZoneId ?? string.Empty;
                    if (z.OwnerPlayerId == playerId &&
                        (tpl == "core.zone.character_persistent" ||
                         tpl == "core.zone.player_rewards" ||
                         tpl == "core.zone.entrepreneur_active" ||
                         tpl == "core.zone.entrepreneur_cards"))
                    {
                        activeZoneIds.Add(z.ZoneId);
                    }
                    else if (z.ParentKind == ZoneParentKind.Item && !string.IsNullOrEmpty(z.ParentId))
                    {
                        int cnt = 0;
                        for (int i = 0; i < view.ItemZones.Items.Count; i++)
                        {
                            var it = view.ItemZones.Items[i];
                            if (it != null && string.Equals(it.ZoneId, z.ZoneId, StringComparison.Ordinal))
                                cnt++;
                        }
                        if (cnt > 0)
                        {
                            cardMarkerCounts.TryGetValue(z.ParentId, out int prev);
                            cardMarkerCounts[z.ParentId] = prev + cnt;
                        }
                    }
                }

                var activeTokens = new List<string>(8);
                for (int i = 0; i < view.ItemZones.Items.Count; i++)
                {
                    var it = view.ItemZones.Items[i];
                    if (it == null || !activeZoneIds.Contains(it.ZoneId)) continue;
                    string face = it.LocalState?.Properties?.FirstOrDefault(p => p.Name == "activeFaceId")?.Value?.StringValue ?? string.Empty;
                    cardMarkerCounts.TryGetValue(it.ItemId ?? string.Empty, out int mCnt);
                    activeTokens.Add($"{it.DefinitionId}#{face}:{mCnt}");
                }
                activeTokens.Sort(StringComparer.Ordinal);
                for (int i = 0; i < activeTokens.Count; i++)
                    sb.Append(activeTokens[i]).Append(',');
                sb.Append('|');
            }

            var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, playerId);
            for (int i = 0; i < entStates.Count; i++)
            {
                sb.Append(entStates[i].DefId).Append('=').Append(entStates[i].Level).Append(',');
            }
            sb.Append('|');

            if (self?.DeclaredCityStyles != null)
            {
                for (int i = 0; i < self.DeclaredCityStyles.Count; i++)
                {
                    var d = self.DeclaredCityStyles[i];
                    if (d == null) continue;
                    sb.Append(d.CityStyleId).Append(':').Append(d.RemainingSpecialActionUses).Append(',');
                }
            }
            return sb.ToString();
        }

        public static DynamicBoardEnginePlan ExtractOrGetCachedBoardEnginePlan(
            GameState previewState,
            GameStateView view,
            int playerId,
            int round,
            EffectRegistry effectRegistry,
            GameContentDefinitions definitions,
            EffectSpecValuationAnalyzer specAnalyzer,
            ValueProfileService baseStaticProfile,
            StrategicContext strategicContext = null)
        {
            if (view == null || playerId <= 0)
                return new DynamicBoardEnginePlan();

            var staticVp = baseStaticProfile?.WithoutDynamicPricing() ?? new ValueProfileService();
            int r = Math.Max(1, round);
            double overflowVal = strategicContext?.OverflowAction?.MarginalActionValue ?? 12.0;
            bool hasRedZoneShardDemand = ComputeCurrentRedZoneShardDemand(view, r, strategicContext);
            string sig = BuildBoardEngineSignature(view, playerId);
            string profileFp = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(staticVp.Profile);
            string cacheKey = $"{sig}|{profileFp}|r={r}|ov={Math.Round(overflowVal, 2).ToString(CultureInfo.InvariantCulture)}";

            lock (boardCacheLock)
            {
                if (!string.IsNullOrEmpty(sig) && boardPlanCache.TryGetValue(cacheKey, out var cached))
                    return CloneBoardPlanWithWindowFacts(cached, hasRedZoneShardDemand);
            }

            var plan = new DynamicBoardEnginePlan
            {
                BoardSignature = sig
            };

            var self = view.Players?.FirstOrDefault(p => p != null && p.PlayerId == playerId);
            double placeVal = staticVp.GetEffectValue("influence.place", r);

            // 1. 扫描持续区 / 奖励区 / 企业家激活区的实体能力（双发角色、离场储物自拆引擎、支付替代、收尾资源转化）
            var persistentZoneIds = new HashSet<string>(StringComparer.Ordinal);
            var rewardOrEntZoneIds = new HashSet<string>(StringComparer.Ordinal);
            var supplyZoneIds = new HashSet<string>(StringComparer.Ordinal);
            var childZonesByParentItem = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            if (view.ItemZones?.Zones != null)
            {
                foreach (var zv in view.ItemZones.Zones)
                {
                    var z = zv?.Zone;
                    if (z == null) continue;
                    string tpl = z.TemplateId ?? string.Empty;
                    string loc = z.LocalZoneId ?? string.Empty;
                    if (z.OwnerPlayerId == playerId)
                    {
                        if (tpl == "core.zone.character_persistent" || loc == "persistent")
                            persistentZoneIds.Add(z.ZoneId);
                        else if (tpl == "core.zone.player_rewards" ||
                                 tpl == "core.zone.entrepreneur_active" ||
                                 tpl == "core.zone.entrepreneur_cards")
                            rewardOrEntZoneIds.Add(z.ZoneId);
                    }
                    if (tpl == "core.zone.facility_supply" || loc.StartsWith("facility_supply", StringComparison.Ordinal))
                    {
                        supplyZoneIds.Add(z.ZoneId);
                    }
                    if (z.ParentKind == ZoneParentKind.Item && !string.IsNullOrEmpty(z.ParentId))
                    {
                        if (!childZonesByParentItem.TryGetValue(z.ParentId, out var cz))
                        {
                            cz = new List<string>(2);
                            childZonesByParentItem[z.ParentId] = cz;
                        }
                        cz.Add(z.ZoneId);
                    }
                }
            }

            int CountStoredTokensOnItem(string itemId)
            {
                if (string.IsNullOrEmpty(itemId) || view.ItemZones?.Items == null ||
                    !childZonesByParentItem.TryGetValue(itemId, out var czList))
                    return 0;
                int count = 0;
                for (int i = 0; i < view.ItemZones.Items.Count; i++)
                {
                    var child = view.ItemZones.Items[i];
                    if (child != null && czList.Contains(child.ZoneId))
                        count++;
                }
                return count;
            }

            if (view.ItemZones?.Items != null)
            {
                foreach (var item in view.ItemZones.Items)
                {
                    if (item == null || string.IsNullOrEmpty(item.DefinitionId)) continue;
                    bool inPersistent = persistentZoneIds.Contains(item.ZoneId);
                    bool inRewardOrEnt = rewardOrEntZoneIds.Contains(item.ZoneId);
                    if (!inPersistent && !inRewardOrEnt) continue;

                    if (item.ControllerSubject != null &&
                        item.ControllerSubject.Kind == ItemSubjectKind.Player &&
                        item.ControllerSubject.PlayerId > 0 &&
                        item.ControllerSubject.PlayerId != playerId)
                    {
                        continue;
                    }

                    string defId = item.DefinitionId;
                    int storedCount = CountStoredTokensOnItem(item.ItemId);

                    if (inPersistent)
                    {
                        var charDef = definitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, defId, StringComparison.Ordinal))
                                   ?? CharacterCardDatabase.Get(defId);
                        string tacticAbId = charDef?.TacticAbilityId ?? (defId + ".tactic");
                        string stratAbId = charDef?.StrategyAbilityId ?? (defId + ".strategy");

                        foreach (string abId in new[] { tacticAbId, stratAbId })
                        {
                            if (string.IsNullOrEmpty(abId)) continue;
                            CharacterModeContract contract = null;
                            effectRegistry?.CharacterAbilityContracts.TryGetValue(abId, out contract);

                            // (a) 持续双发角色增益（如阿米娅计谋）
                            if (contract != null &&
                                string.Equals(contract.SettlementActionId, CharacterSettlementOptionQuery.DoubleUseActionId, StringComparison.Ordinal))
                            {
                                plan.HasActivePersistentDoubleUse = true;
                            }

                            // (b) 持续监听己方影响力移除/替换（如多萝西计谋）
                            bool observesRemove = effectRegistry != null &&
                                (effectRegistry.HasCharacterPersistentEventObserver(abId, InfluenceEventTypeIds.InfluenceRemoved) ||
                                 effectRegistry.HasCharacterPersistentEventObserver(abId, InfluenceEventTypeIds.InfluenceReplaced));

                            IList<EffectSpec> clnSpecs = null;
                            if (effectRegistry != null && previewState != null &&
                                (observesRemove || (contract != null && string.Equals(contract.SkillType, "persistent", StringComparison.OrdinalIgnoreCase))))
                            {
                                effectRegistry.TryPreviewCharacterModeSpecs(previewState, playerId, item.ItemId ?? string.Empty, abId, out _, out _, out clnSpecs);
                            }

                            if (observesRemove)
                            {
                                var ftRem = staticVp.Profile?.FormulaTuning;
                                double baseR = ftRem?.RemoveOwnObserverBaseRatio ?? 0.52;
                                double oddR = ftRem?.RemoveOwnObserverOddPairRatio ?? 0.65;
                                double r8EmptyR = ftRem?.RemoveOwnObserverR8EmptyRatio ?? 0.40;
                                double clnNetR = ftRem?.RemoveOwnObserverCleanupNetRatio ?? 0.55;
                                double remBonus = placeVal * baseR;
                                if (clnSpecs != null && clnSpecs.Count > 0 && specAnalyzer != null)
                                {
                                    var clnSum = specAnalyzer.AnalyzeSpecs(clnSpecs, view, playerId, r, staticVp, isCleanupContext: true,
                                        effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true, overflowActionValue: overflowVal);
                                    double clnVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(clnSum, staticVp, view, playerId, r, overflowVal);
                                    if (clnSum.SelfDelta.PlaceInfluenceCount > 0)
                                    {
                                        // 双标换 1 部署：奇数库存时下一枚立即凑成一对在当回合收尾兑现，边际价值更高
                                        double pairFactor = (storedCount % 2 == 1) ? oddR : (r >= 8 && storedCount == 0 ? r8EmptyR : baseR);
                                        remBonus = Math.Max(remBonus, placeVal * pairFactor);
                                    }
                                    else if (clnVal > 0.0)
                                    {
                                        remBonus = Math.Max(remBonus, Math.Min(placeVal, clnVal * clnNetR));
                                    }
                                }
                                else if (storedCount % 2 == 1)
                                {
                                    remBonus = placeVal * oddR;
                                }
                                plan.ActiveRemoveOwnTriggerBonusPerUse += remBonus;
                            }

                            // (c) 持续角色收尾资源转化出口（如泥岩计谋 2 源岩 -> 1 部署、涤火杰西卡计谋 绑定金券+2 -> 2 分）
                            if (clnSpecs != null && clnSpecs.Count > 0 && specAnalyzer != null)
                            {
                                ExtractConditionOutletsFromSpecs(
                                    clnSpecs, abId, isCleanupOrQuick: true, self?.InfluenceSupply ?? 10,
                                    view, playerId, r, staticVp, specAnalyzer, effectRegistry, previewState, overflowVal,
                                    actionCostDiscount: 0.0, discountMultiplier: 1.0, plan.ResourceOutlets, plan.StructuredOutlets);
                            }
                        }
                    }

                    // (d) 检查 AbilitySources（支付替代如异客/M01、离场触发如 P09/T09/A06、奖励/企业家收尾兑换如 D01/D02/永久授勋）
                    if (effectRegistry != null)
                    {
                        string itemFace = item.LocalState?.Properties?.FirstOrDefault(p => p.Name == "activeFaceId")?.Value?.StringValue ?? string.Empty;
                        var decls = effectRegistry.GetAbilityDeclarationsForDefinition(defId);
                        foreach (var d in decls)
                        {
                            if (d == null) continue;
                            if (!string.IsNullOrEmpty(d.ActiveFaceId) && !string.Equals(d.ActiveFaceId, itemFace, StringComparison.Ordinal))
                                continue;

                            if (d.QueryKinds != null && d.QueryKinds.Contains(ResourcePaymentSourceService.QueryKind))
                            {
                                if (!plan.PaymentSubstitutionCardDefIds.Contains(defId))
                                    plan.PaymentSubstitutionCardDefIds.Add(defId);
                                // 若是卡面标记替代（如异客 markers），按实际存标计；若是无卡标常驻替代（如 M01 授勋），记 1 单位缓冲
                                int availSub = childZonesByParentItem.ContainsKey(item.ItemId ?? string.Empty)
                                    ? Math.Min(2, storedCount)
                                    : 1;
                                plan.SubstituteBasicTokenCount += availSub;
                            }

                            if (d.ObservedEvents != null &&
                                (d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceRemoved) ||
                                 d.ObservedEvents.Contains(InfluenceEventTypeIds.InfluenceReplaced)))
                            {
                                bool isGangLoop = d.AllowedOperations != null && d.AllowedOperations.Any(op => op != null && op.Contains("gang_marker"));
                                double abRemR = staticVp.Profile?.FormulaTuning?.RemoveOwnAbilityObserverRatio ?? 0.48;
                                double entRemBonus = isGangLoop ? placeVal * 0.85 : Math.Max(4.8, placeVal * abRemR);
                                plan.ActiveRemoveOwnTriggerBonusPerUse = Math.Max(plan.ActiveRemoveOwnTriggerBonusPerUse, entRemBonus);
                            }

                            if ((d.Kind == "cleanup" || d.Kind == "quick") &&
                                previewState != null && specAnalyzer != null && !string.IsNullOrEmpty(d.HandlerRef) &&
                                effectRegistry.TryPreviewAbilitySourceHandlerSpecs(previewState, d.AbilityId, playerId, item.ItemId ?? string.Empty, d.ActiveFaceId, out var srcSpecs) &&
                                srcSpecs != null && srcSpecs.Count > 0)
                            {
                                ExtractConditionOutletsFromSpecs(
                                    srcSpecs, d.AbilityId, isCleanupOrQuick: true, self?.InfluenceSupply ?? 10,
                                    view, playerId, r, staticVp, specAnalyzer, effectRegistry, previewState, overflowVal,
                                    actionCostDiscount: 0.0, discountMultiplier: 1.0, plan.ResourceOutlets, plan.StructuredOutlets);
                            }
                        }
                    }
                }
            }

            // 同步第三层 ComboSynergy 缩放（若存在）
            double remSynergyScale = staticVp.Profile?.StrategicTuning?.RemoveOwnSynergyScale ?? 1.0;
            if (plan.ActiveRemoveOwnTriggerBonusPerUse > 0.0)
            {
                plan.ActiveRemoveOwnTriggerBonusPerUse *= Math.Max(0.5, remSynergyScale);
            }
            if (strategicContext?.ComboSynergy != null &&
                strategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse > plan.ActiveRemoveOwnTriggerBonusPerUse)
            {
                plan.ActiveRemoveOwnTriggerBonusPerUse = strategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse;
            }

            // 2. 已解锁（及差 1 级解锁）企业特效的单矿/金券燃料出口（精确区分源岩 vs 源石碎 vs 异铁 vs 金券）
            if (effectRegistry?.EnterpriseDefinitions != null && previewState != null && specAnalyzer != null)
            {
                var entStates = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(view, playerId);
                foreach (var st in entStates)
                {
                    var entDef = effectRegistry.EnterpriseDefinitions.FindEnterprise(st.DefId);
                    if (entDef?.Levels == null) continue;
                    int maxInspectLv = r <= 6 ? Math.Min(5, st.Level + 1) : Math.Min(5, st.Level);
                    for (int lv = 1; lv <= maxInspectLv; lv++)
                    {
                        var lvDef = entDef.Levels.FirstOrDefault(x => x != null && x.Level == lv);
                        if (lvDef == null || !string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!effectRegistry.TryPreviewEnterpriseAbilitySpecs(previewState, playerId, st.ItemId, lvDef.AbilityId, out var entSpecs) ||
                            entSpecs == null || entSpecs.Count == 0)
                        {
                            continue;
                        }
                        bool unlocked = lv <= st.Level;
                        var ftEntOut = staticVp.Profile?.FormulaTuning;
                        double disc = unlocked ? 1.0 : (ftEntOut?.NextLevelEnterpriseOutletDiscount ?? 0.60);
                        ExtractConditionOutletsFromSpecs(
                            entSpecs, lvDef.AbilityId, isCleanupOrQuick: false, self?.InfluenceSupply ?? 10,
                            view, playerId, r, staticVp, specAnalyzer, effectRegistry, previewState, overflowVal,
                            actionCostDiscount: overflowVal * (ftEntOut?.EnterpriseOutletActionCostRatio ?? 0.30), discountMultiplier: disc, plan.ResourceOutlets, plan.StructuredOutlets);
                    }
                }
            }

            // 3. 已宣告且仍有可用次数的城市样式特殊行动出口（如复合动力系统、源石工业中枢、核心商业区等）
            if (effectRegistry != null && previewState != null && specAnalyzer != null && self?.DeclaredCityStyles != null)
            {
                foreach (var declStyle in self.DeclaredCityStyles)
                {
                    if (declStyle == null || string.IsNullOrEmpty(declStyle.CityStyleId)) continue;
                    bool hasUses = string.IsNullOrEmpty(declStyle.MarkerArea) || declStyle.RemainingSpecialActionUses > 0;
                    if (!hasUses) continue;

                    var styleDecls = effectRegistry.GetAbilityDeclarationsForDefinition(declStyle.CityStyleId);
                    foreach (var sd in styleDecls)
                    {
                        if (sd?.Actions == null) continue;
                        foreach (var act in sd.Actions)
                        {
                            if (act == null || !string.Equals(act.EntryKind, "special", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var srcRef = new AbilitySourceRef
                            {
                                SourceKey = "ai-pricing-style:" + act.ActionId,
                                AbilityId = sd.AbilityId,
                                DefinitionId = sd.DefinitionId,
                                AuthorizedPlayerId = playerId
                            };
                            if (!effectRegistry.TryPreviewAbilityActionSpecs(previewState, srcRef, act.ActionId, null, out var cSpecs, out var bSpecs, out var aSpecs))
                                continue;

                            if (cSpecs != null && cSpecs.Count > 0 && bSpecs != null && bSpecs.Count > 0)
                            {
                                var costSum = specAnalyzer.AnalyzeSpecs(cSpecs, view, playerId, r, staticVp, defaultAsCost: true,
                                    effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true, overflowActionValue: overflowVal);
                                var bodyList = new List<EffectSpec>(bSpecs);
                                if (aSpecs != null && aSpecs.Count > 0) bodyList.AddRange(aSpecs);
                                var bodySum = specAnalyzer.AnalyzeSpecs(bodyList, view, playerId, r, staticVp,
                                    effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true, overflowActionValue: overflowVal, outerConsumesMainAction: true);
                                double styleActRatio = staticVp.Profile?.FormulaTuning?.CityStyleOutletActionCostRatio ?? 0.25;
                                double grossVal = EvaluatePositiveDeliverable(bodySum, staticVp, view, playerId, r, overflowVal) - overflowVal * styleActRatio;
                                AddOutletsFromCostDelta(act.ActionId, costSum.SelfDelta, grossVal, isCleanupOrQuick: false, 1.0, staticVp, r, plan.ResourceOutlets, plan.StructuredOutlets, bodySum?.SelfDelta);
                            }
                            else if (bSpecs != null && bSpecs.Count > 0)
                            {
                                double styleActRatio = staticVp.Profile?.FormulaTuning?.CityStyleOutletActionCostRatio ?? 0.25;
                                ExtractConditionOutletsFromSpecs(
                                    bSpecs, act.ActionId, isCleanupOrQuick: false, self?.InfluenceSupply ?? 10,
                                    view, playerId, r, staticVp, specAnalyzer, effectRegistry, previewState, overflowVal,
                                    actionCostDiscount: overflowVal * styleActRatio, discountMultiplier: 1.0, plan.ResourceOutlets, plan.StructuredOutlets);
                            }
                        }
                    }
                }
            }

            // 4. 终局自定义资源计分规则（如保罗 P07 resource_profile）
            if (effectRegistry != null && previewState != null &&
                effectRegistry.TryPreviewResourceScoringModifiers(previewState, playerId, out var customEntries) &&
                customEntries != null)
            {
                plan.HasCustomResourceScoringProfile = true;
                foreach (var ce in customEntries)
                {
                    if (TryMapResourceName(ce.ResourceType, out var kind))
                    {
                        plan.CustomResourceScoringEntries.Add(new CustomResourceScoringEntry
                        {
                            ResourceKind = kind,
                            UnitsPerBatch = ce.Units,
                            PointsPerBatch = ce.Points
                        });
                    }
                }
            }

            // 5. 缓存仅保存依赖稳定盘面结构的结果；红区源石碎刚需等随当前窗口变化的事实每次实时覆盖到独立副本，确保冷热缓存严格一致
            plan.HasRedZoneShardDemand = false;

            lock (boardCacheLock)
            {
                if (!string.IsNullOrEmpty(sig))
                {
                    if (boardPlanCache.Count >= MaxBoardPlanCacheEntries)
                        boardPlanCache.Clear();
                    boardPlanCache[cacheKey] = plan;
                }
            }
            return CloneBoardPlanWithWindowFacts(plan, hasRedZoneShardDemand);
        }

        private static bool ComputeCurrentRedZoneShardDemand(GameStateView view, int round, StrategicContext strategicContext)
        {
            if (round > 6) return false;
            int unrevRed = strategicContext?.CardTracker?.UnrevealedRedLocations ?? -1;
            if (unrevRed < 0)
            {
                int revealedCount = view?.Map?.ResourceTokens?.Count ?? 0;
                unrevRed = revealedCount < 14 ? 2 : 0;
            }
            return unrevRed > 0;
        }

        private static DynamicBoardEnginePlan CloneBoardPlanWithWindowFacts(DynamicBoardEnginePlan source, bool hasRedZoneShardDemand)
        {
            if (source == null)
                return new DynamicBoardEnginePlan { HasRedZoneShardDemand = hasRedZoneShardDemand };
            return new DynamicBoardEnginePlan
            {
                BoardSignature = source.BoardSignature,
                HasActivePersistentDoubleUse = source.HasActivePersistentDoubleUse,
                ActiveRemoveOwnTriggerBonusPerUse = source.ActiveRemoveOwnTriggerBonusPerUse,
                SubstituteBasicTokenCount = source.SubstituteBasicTokenCount,
                HasRedZoneShardDemand = hasRedZoneShardDemand,
                HasCustomResourceScoringProfile = source.HasCustomResourceScoringProfile,
                CustomResourceScoringEntries = source.CustomResourceScoringEntries != null
                    ? new List<CustomResourceScoringEntry>(source.CustomResourceScoringEntries)
                    : new List<CustomResourceScoringEntry>(),
                ResourceOutlets = source.ResourceOutlets != null
                    ? new List<DynamicResourceOutletSpec>(source.ResourceOutlets)
                    : new List<DynamicResourceOutletSpec>(),
                StructuredOutlets = source.StructuredOutlets != null
                    ? new List<StructuredOutletSpec>(source.StructuredOutlets)
                    : new List<StructuredOutletSpec>()
            };
        }

        public static bool TryLookupCachedBoardEnginePlan(
            GameStateView view,
            int playerId,
            ValueProfileService baseProfile,
            out DynamicBoardEnginePlan cachedPlan,
            StrategicContext strategicContext = null)
        {
            cachedPlan = null;
            if (view == null || playerId <= 0) return false;
            var staticVp = baseProfile?.WithoutDynamicPricing();
            string sig = BuildBoardEngineSignature(view, playerId);
            if (string.IsNullOrEmpty(sig)) return false;
            int r = Math.Max(1, view.Round);
            double overflowVal = strategicContext?.OverflowAction?.MarginalActionValue ?? 12.0;
            string profileFp = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(staticVp?.Profile);
            string cacheKey = $"{sig}|{profileFp}|r={r}|ov={Math.Round(overflowVal, 2).ToString(CultureInfo.InvariantCulture)}";
            lock (boardCacheLock)
            {
                if (boardPlanCache.TryGetValue(cacheKey, out var rawPlan))
                {
                    cachedPlan = CloneBoardPlanWithWindowFacts(rawPlan, ComputeCurrentRedZoneShardDemand(view, r, strategicContext));
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 按目标席位公开事实构建独立动态定价快照，绝不复用行动者库存或私有引擎。
        /// </summary>
        public static ValueProfileService ForTarget(ValueProfileService actor, GameStateView view, int targetPlayerId)
        {
            if (actor == null) return new ValueProfileService();
            var pricing = actor.DynamicPricing;
            if (pricing == null || pricing.SeatPlayerId == targetPlayerId) return actor;
            var target = view?.Players?.FirstOrDefault(p => p != null && p.PlayerId == targetPlayerId);
            var basis = actor.WithoutDynamicPricing();
            if (target?.Resources == null) return basis;
            var targetBudget = SeatActionBudgetFacts.FromPlayerView(
                target,
                view?.Phase ?? pricing.Phase,
                view?.Round ?? pricing.Round,
                view?.MaxRounds ?? 8,
                view?.ActionRound ?? 0,
                view: null);
            var obs = new BotObservation
            {
                GameId = view?.GameId ?? pricing.GameId,
                ContentPackHash = view?.ContentPackHash ?? pricing.ContentPackHash,
                StateRevision = view?.StateRevision ?? pricing.StateRevision,
                SeatPlayerId = targetPlayerId,
                Self = target,
                Round = Math.Max(1, view?.Round ?? pricing.Round),
                MaxRounds = view?.MaxRounds > 0 ? view.MaxRounds : 8,
                Phase = view?.Phase ?? pricing.Phase,
                ActionRound = view?.ActionRound ?? 0,
                View = view,
                Frame = new DecisionFrame
                {
                    GameId = view?.GameId ?? pricing.GameId,
                    ObserverPlayerId = view?.ViewerPlayerId ?? pricing.ObserverPlayerId,
                    ContentPackHash = view?.ContentPackHash ?? pricing.ContentPackHash,
                    StateRevision = view?.StateRevision ?? pricing.StateRevision,
                    Round = Math.Max(1, view?.Round ?? pricing.Round),
                    MaxRounds = view?.MaxRounds > 0 ? view.MaxRounds : 8,
                    Phase = view?.Phase ?? pricing.Phase,
                    SeatsByPlayerId = new Dictionary<int, SeatFacts>
                    {
                        [targetPlayerId] = new SeatFacts
                        {
                            PlayerId = targetPlayerId,
                            IsSelf = false,
                            IsPublicOnly = true,
                            Resources = target.Resources,
                            InfluenceSupply = target.InfluenceSupply,
                            Score = target.Score,
                            CityLocationId = target.CityLocationId ?? string.Empty,
                            ActionBudget = targetBudget
                        }
                    }
                }
            };
            return basis.WithDynamicPricing(BuildSnapshotFromBoardPlan(basis, obs, null, null));
        }

        public static ValueProfileService BindObservation(
            ValueProfileService baseProfile,
            BotObservation observation,
            StrategicContext strategicContext = null)
        {
            if (baseProfile == null || observation?.View == null || observation.Self == null)
                return baseProfile;
            if (baseProfile.Profile?.ProfileVersion != null &&
                baseProfile.Profile.ProfileVersion.EndsWith(":fixed_ref", StringComparison.Ordinal))
            {
                return baseProfile;
            }

            var boardPlan = strategicContext?.DynamicBoardEngines;
            if (boardPlan == null)
            {
                TryLookupCachedBoardEnginePlan(observation.View, observation.SeatPlayerId, baseProfile, out boardPlan, strategicContext);
            }
            else
            {
                boardPlan = CloneBoardPlanWithWindowFacts(
                    boardPlan,
                    ComputeCurrentRedZoneShardDemand(observation.View, Math.Max(1, observation.Round), strategicContext));
            }
            var snapshot = BuildSnapshotFromBoardPlan(baseProfile, observation, strategicContext, boardPlan);
            return baseProfile.WithDynamicPricing(snapshot);
        }

        public static SeatDynamicPricingSnapshot BuildSnapshotFromBoardPlan(
            ValueProfileService baseProfile,
            BotObservation observation,
            StrategicContext strategicContext,
            DynamicBoardEnginePlan boardPlan)
        {
            var staticVp = baseProfile.WithoutDynamicPricing();
            var self = observation.Self;
            int round = Math.Max(1, observation.Round);
            var phase = observation.Phase;
            var actionBudget = observation.ActionBudget
                ?? SeatActionBudgetFacts.FromPlayerView(
                    self, phase, round, observation.MaxRounds > 0 ? observation.MaxRounds : 8,
                    observation.ActionRound,
                    observation.View != null && observation.View.ViewerPlayerId == observation.SeatPlayerId ? observation.View : null);
            int remMainActions = actionBudget.TotalRemainingMainActionsThisRound;

            double remOwnBonus = boardPlan?.ActiveRemoveOwnTriggerBonusPerUse
                                 ?? strategicContext?.ComboSynergy?.RemoveOwnTriggerBonusPerUse
                                 ?? 0.0;
            bool hasDoubleUse = boardPlan?.HasActivePersistentDoubleUse ?? false;
            int subTokens = boardPlan?.SubstituteBasicTokenCount ?? 0;

            var cfg = staticVp.Profile.ScoringConfig ?? new EndgameScoringConfig();
            var cons = strategicContext?.Consumption;

            ResourceMarginalCurve BuildCurve(AssetValueKind kind, int curInv, int defaultUnitsPerScore, int defaultPts, int nearTarget, int strategicReserve)
            {
                var c = new ResourceMarginalCurve
                {
                    Kind = kind,
                    CurrentInventory = Math.Max(0, curInv),
                    EndgameUnitsPerBatch = defaultUnitsPerScore,
                    EndgamePointsPerBatch = defaultPts
                };

                if (boardPlan != null && boardPlan.HasCustomResourceScoringProfile)
                {
                    c.HasCustomEndgameRule = true;
                    var matched = boardPlan.CustomResourceScoringEntries?.FirstOrDefault(e => e != null && e.ResourceKind == kind);
                    if (matched != null && matched.UnitsPerBatch > 0)
                    {
                        c.EndgameUnitsPerBatch = matched.UnitsPerBatch;
                        c.EndgamePointsPerBatch = matched.PointsPerBatch;
                    }
                    else
                    {
                        c.EndgameUnitsPerBatch = 0;
                        c.EndgamePointsPerBatch = 0;
                    }
                }

                double scorePrice = staticVp.GetBaseUnitPrice(AssetValueKind.Score);
                c.AvgEndgameUnitValue = c.EndgameUnitsPerBatch > 0
                    ? (c.EndgamePointsPerBatch * scorePrice) / c.EndgameUnitsPerBatch
                    : (kind == AssetValueKind.GoldVoucher ? Math.Max(0.02, cfg.GoldVoucherTiebreakWeight) : 0.05);

                if (boardPlan?.ResourceOutlets != null && boardPlan.ResourceOutlets.Count > 0)
                {
                    var matching = boardPlan.ResourceOutlets
                        .Where(o => o != null && o.ResourceKind == kind && o.CapacityUnits > 0 && o.ReservationUnitFloor > 0.0)
                        .OrderByDescending(o => o.ReservationUnitFloor)
                        .ToList();

                    int cumUnits = 0;
                    int cleanCap = 0;
                    for (int i = 0; i < matching.Count && cumUnits < 40; i++)
                    {
                        int addCap = Math.Min(matching[i].CapacityUnits, 40 - cumUnits);
                        cumUnits += addCap;
                        if (matching[i].IsCleanupOrQuickOutlet)
                            cleanCap += addCap;
                        c.OutletSpans.Add(new ResourceBracketSpan(cumUnits, matching[i].ReservationUnitFloor, matching[i].IsCleanupOrQuickOutlet));
                    }
                    c.TotalOutletCap = cumUnits;
                    c.CleanupOrQuickOutletCap = cleanCap;
                }

                var ftCurve = staticVp.Profile?.FormulaTuning;
                // 兼容第三层 ConsumptionExpectation 专项预留（例如牌库中的大额金券换分终结技）
                if (kind == AssetValueKind.GoldVoucher && cons != null && cons.HasGoldToScoreOutlet && cons.GoldReserveTarget > c.TotalOutletCap)
                {
                    int extraGoldCap = Math.Min(45, cons.GoldReserveTarget) - c.TotalOutletCap;
                    if (extraGoldCap > 0)
                    {
                        double finisherFloor = Math.Max(0.85, staticVp.GetBaseUnitPrice(AssetValueKind.GoldVoucher) * (ftCurve?.GoldFinisherReserveFloorRatio ?? 0.90));
                        c.TotalOutletCap += extraGoldCap;
                        c.OutletSpans.Add(new ResourceBracketSpan(c.TotalOutletCap, finisherFloor, false));
                    }
                }
                else if (strategicReserve > c.TotalOutletCap && kind != AssetValueKind.GoldVoucher && kind != AssetValueKind.PureOriginium)
                {
                    double baseU = staticVp.GetEffectiveUnitPrice(kind, round);
                    c.TotalOutletCap = Math.Min(12, strategicReserve);
                    c.OutletSpans.Add(new ResourceBracketSpan(c.TotalOutletCap, baseU * (ftCurve?.StrategicBasicReserveFloorMult ?? 1.12), false));
                }

                if (nearTarget > 0)
                {
                    c.NearDeficitTarget = nearTarget;
                    c.NearDeficitBoost = subTokens > 0
                        ? (ftCurve?.NearFacilityDeficitBoostWithSub ?? 0.50)
                        : (ftCurve?.NearFacilityDeficitBoost ?? 1.15);
                }
                if (kind == AssetValueKind.OriginiumShard && (boardPlan?.HasRedZoneShardDemand ?? false))
                {
                    c.HasEarlyShardScarcity = true;
                }

                if (kind == AssetValueKind.GoldVoucher)
                {
                    bool hasGoldOutlet = c.TotalOutletCap >= 12 || (cons?.HasGoldToScoreOutlet ?? false);
                    double gSatRaw = round <= 5 ? 26.0 : (round == 6 ? 20.0 : (round == 7 ? 14.0 : (remMainActions > 0 ? 12.0 : 4.0)));
                    int baseGoldSat = Math.Max(2, (int)Math.Round(gSatRaw * (ftCurve?.GoldSaturationCapScale ?? 1.00)));
                    c.SaturationCap = hasGoldOutlet ? Math.Max(baseGoldSat, c.TotalOutletCap + 4) : Math.Max(c.TotalOutletCap + 2, baseGoldSat);
                }
                else
                {
                    double bSatRaw = round <= 4 ? 7.0 : (round <= 6 ? 6.0 : (remMainActions > 0 ? 5.0 : 3.0));
                    int baseMinSat = Math.Max(2, (int)Math.Round(bSatRaw * (ftCurve?.BasicSaturationCapScale ?? 1.00)));
                    c.SaturationCap = Math.Max(c.TotalOutletCap + 2, baseMinSat);
                }

                return c;
            }

            var res = self?.Resources;
            int nearO = boardPlan?.NearBuildOriginiumTarget ?? 0;
            int nearS = boardPlan?.NearBuildShardTarget ?? 0;
            int nearI = boardPlan?.NearBuildIronTarget ?? 0;
            if (nearO == 0 && nearS == 0 && nearI == 0 && round <= 7 && observation.View?.ItemZones?.Zones != null && observation.View.ItemZones.Items != null)
            {
                ComputeNearSupplyFacilityDeficit(observation.View, observation.PublicDefinitions, res, subTokens, out nearO, out nearS, out nearI);
            }

            var origCurve = BuildCurve(AssetValueKind.Originium, res?.Originium ?? 0, cfg.OriginiumUnitsPerScore, 1,
                nearO, cons?.ReservedOriginium ?? 0);
            var shardCurve = BuildCurve(AssetValueKind.OriginiumShard, res?.OriginiumShard ?? 0, cfg.OriginiumShardUnitsPerScore, 1,
                nearS, cons?.ReservedShard ?? 0);
            var ironCurve = BuildCurve(AssetValueKind.Iron, res?.Iron ?? 0, cfg.IronUnitsPerScore, 1,
                nearI, cons?.ReservedIron ?? 0);
            var goldCurve = BuildCurve(AssetValueKind.GoldVoucher, res?.GoldVoucher ?? 0, 0, 0,
                0, cons?.ReservedGold ?? 0);
            var pureCurve = BuildCurve(AssetValueKind.PureOriginium, res?.PureOriginium ?? 0, 1, cfg.PureOriginiumScorePerUnit,
                0, 0);

            var snapshot = new SeatDynamicPricingSnapshot(
                observation.SeatPlayerId,
                round,
                phase,
                remMainActions,
                self?.InfluenceSupply ?? 0,
                remOwnBonus,
                hasDoubleUse,
                subTokens,
                0.0,
                origCurve,
                shardCurve,
                ironCurve,
                goldCurve,
                pureCurve);

            double maxSubUnit = Math.Max(
                snapshot.PeekNextUnitMarginalValue(AssetValueKind.Originium, staticVp, round),
                Math.Max(
                    snapshot.PeekNextUnitMarginalValue(AssetValueKind.OriginiumShard, staticVp, round),
                    snapshot.PeekNextUnitMarginalValue(AssetValueKind.Iron, staticVp, round)));

            var finalSnapshot = new SeatDynamicPricingSnapshot(
                observation.SeatPlayerId,
                round,
                phase,
                remMainActions,
                self?.InfluenceSupply ?? 0,
                remOwnBonus,
                hasDoubleUse,
                subTokens,
                Math.Max(1.5, maxSubUnit * 0.90),
                origCurve,
                shardCurve,
                ironCurve,
                goldCurve,
                pureCurve);
            finalSnapshot.GameId = observation.GameId ?? observation.View?.GameId ?? string.Empty;
            finalSnapshot.ObserverPlayerId = observation.Frame?.ObserverPlayerId ?? observation.View?.ViewerPlayerId ?? observation.SeatPlayerId;
            finalSnapshot.ContentPackHash = observation.ContentPackHash ?? observation.View?.ContentPackHash ?? string.Empty;
            finalSnapshot.ConfigFingerprint = YC.AI.Config.BotConfigResolver.ComputeProfileFingerprint(staticVp.Profile);
            finalSnapshot.StateRevision = observation.StateRevision;
            finalSnapshot.MaxRounds = observation.MaxRounds > 0 ? observation.MaxRounds : (observation.View?.MaxRounds > 0 ? observation.View.MaxRounds : 8);
            finalSnapshot.ActionBudget = actionBudget;
            if (boardPlan?.StructuredOutlets != null && boardPlan.StructuredOutlets.Count > 0)
            {
                finalSnapshot.StructuredOutlets = new List<StructuredOutletSpec>(boardPlan.StructuredOutlets);
            }
            return finalSnapshot;
        }

        private static void ComputeNearSupplyFacilityDeficit(
            GameStateView view,
            GameContentDefinitions definitions,
            ResourceSet res,
            int substituteTokens,
            out int nearO,
            out int nearS,
            out int nearI)
        {
            nearO = 0;
            nearS = 0;
            nearI = 0;
            var supplyZones = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < view.ItemZones.Zones.Count; i++)
            {
                var z = view.ItemZones.Zones[i]?.Zone;
                if (z == null) continue;
                string tpl = z.TemplateId ?? string.Empty;
                string loc = z.LocalZoneId ?? string.Empty;
                if (tpl == "core.zone.facility_supply" || loc.StartsWith("facility_supply", StringComparison.Ordinal))
                    supplyZones.Add(z.ZoneId);
            }
            if (supplyZones.Count == 0) return;

            int curO = res?.Originium ?? 0;
            int curS = res?.OriginiumShard ?? 0;
            int curI = res?.Iron ?? 0;
            int bestScore = -1;
            for (int i = 0; i < view.ItemZones.Items.Count; i++)
            {
                var it = view.ItemZones.Items[i];
                if (it == null || !supplyZones.Contains(it.ZoneId) || string.IsNullOrEmpty(it.DefinitionId))
                    continue;
                FacilityCardDefinition fDef = null;
                if (definitions?.Facilities != null)
                {
                    for (int k = 0; k < definitions.Facilities.Count; k++)
                    {
                        var fd = definitions.Facilities[k];
                        if (fd != null && string.Equals(fd.FacilityId, it.DefinitionId, StringComparison.Ordinal))
                        {
                            fDef = fd;
                            break;
                        }
                    }
                }
                if (fDef == null && FacilityCardDatabase.IsInitialized)
                {
                    FacilityCardDatabase.TryGet(it.DefinitionId, out fDef);
                }
                if (fDef?.ResourceCost == null || fDef.Score < 2) continue;

                int reqO = fDef.ResourceCost.Originium;
                int reqS = fDef.ResourceCost.OriginiumShard;
                int reqI = fDef.ResourceCost.Iron;
                int gap = Math.Max(0, reqO - curO) + Math.Max(0, reqS - curS) + Math.Max(0, reqI - curI);
                if (gap > 0 && gap <= 2 + substituteTokens && fDef.Score > bestScore)
                {
                    bestScore = fDef.Score;
                    nearO = reqO > curO ? reqO : 0;
                    nearS = reqS > curS ? reqS : 0;
                    nearI = reqI > curI ? reqI : 0;
                }
            }
        }

        private static int ComputeRemainingMainActionsInRound(GamePhase phase, PlayerStateView self)
        {
            return SeatActionBudgetFacts.FromPlayerView(self, phase, 1, 8, 0).TotalRemainingMainActionsThisRound;
        }

        private static void ExtractConditionOutletsFromSpecs(
            IList<EffectSpec> specs,
            string sourceId,
            bool isCleanupOrQuick,
            int influenceSupply,
            GameStateView view,
            int playerId,
            int round,
            ValueProfileService staticVp,
            EffectSpecValuationAnalyzer specAnalyzer,
            EffectRegistry effectRegistry,
            GameState previewState,
            double overflowVal,
            double actionCostDiscount,
            double discountMultiplier,
            List<DynamicResourceOutletSpec> output,
            List<StructuredOutletSpec> structuredOutput = null)
        {
            if (specs == null || specs.Count == 0 || output == null) return;
            for (int i = 0; i < specs.Count; i++)
            {
                var sp = specs[i];
                if (sp == null) continue;

                if (sp.EffectTypeId == EffectTypeIds.Condition &&
                    sp.NestedEffectGroups != null &&
                    sp.NestedEffectGroups.Count >= 2)
                {
                    var leftSpecs = sp.NestedEffectGroups[0];
                    var rightSpecs = sp.NestedEffectGroups[1];
                    var leftSum = specAnalyzer.AnalyzeSpecs(leftSpecs, view, playerId, round, staticVp, defaultAsCost: true,
                        effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true, overflowActionValue: overflowVal);
                    var rightSum = specAnalyzer.AnalyzeSpecs(rightSpecs, view, playerId, round, staticVp,
                        effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true, overflowActionValue: overflowVal,
                        outerConsumesMainAction: !isCleanupOrQuick);

                    if (!string.IsNullOrEmpty(sp.CompletionHandlerId))
                    {
                        var fullCond = specAnalyzer.AnalyzeSpecs(new[] { sp }, view, playerId, round, staticVp,
                            effectRegistry: effectRegistry, previewState: previewState, ignoreCurrentAffordability: true, overflowActionValue: overflowVal,
                            outerConsumesMainAction: !isCleanupOrQuick);
                        double fullPlusLeft = EvaluatePositiveDeliverable(fullCond, staticVp, view, playerId, round, overflowVal)
                                              - EvaluatePositiveDeliverable(leftSum, staticVp, view, playerId, round, overflowVal);
                        if (fullPlusLeft > EvaluatePositiveDeliverable(rightSum, staticVp, view, playerId, round, overflowVal))
                        {
                            rightSum.MechanismScoreBonus += fullPlusLeft - EvaluatePositiveDeliverable(rightSum, staticVp, view, playerId, round, overflowVal);
                        }
                    }

                    // 若右式仅为放置己方影响力但供应堆已彻底耗尽（0 枚），当回合无法产出棋子
                    if (influenceSupply <= 0 &&
                        rightSum.SelfDelta.PlaceInfluenceCount > 0 &&
                        rightSum.SelfDelta.Score <= 0 &&
                        rightSum.SelfDelta.GoldVoucher <= 0 &&
                        rightSum.SelfDelta.BuildFacilityCount <= 0)
                    {
                        continue;
                    }

                    double deliverable = EvaluatePositiveDeliverable(rightSum, staticVp, view, playerId, round, overflowVal) - actionCostDiscount;
                    if (deliverable > 0.5)
                    {
                        AddOutletsFromLeftSpecsAndDelta(sourceId, leftSpecs, leftSum.SelfDelta, deliverable, isCleanupOrQuick, discountMultiplier, staticVp, round, output, structuredOutput, rightSum.SelfDelta);
                    }
                }

                if (sp.Children != null && sp.Children.Count > 0)
                {
                    ExtractConditionOutletsFromSpecs(sp.Children, sourceId, isCleanupOrQuick, influenceSupply, view, playerId, round,
                        staticVp, specAnalyzer, effectRegistry, previewState, overflowVal, actionCostDiscount, discountMultiplier, output, structuredOutput);
                }
            }
        }

        private static double EvaluatePositiveDeliverable(
            CandidateEffectSummary sum,
            ValueProfileService staticVp,
            GameStateView view,
            int playerId,
            int round,
            double overflowVal)
        {
            if (sum == null) return 0.0;
            return EffectSpecValuationAnalyzer.EvaluateSummaryCore(
                sum, staticVp, view, playerId, round, overflowActionValue: overflowVal, useEndgameRounding: false, useConversionCurve: true).TotalValue;
        }

        private static void AddOutletsFromLeftSpecsAndDelta(
            string sourceId,
            IList<EffectSpec> leftSpecs,
            AssetDelta costDelta,
            double deliverableVal,
            bool isCleanupOrQuick,
            double discountMultiplier,
            ValueProfileService staticVp,
            int round,
            List<DynamicResourceOutletSpec> output,
            List<StructuredOutletSpec> structuredOutput = null,
            AssetDelta rightOutputDelta = null)
        {
            // 检查是否含复合动力系统类 flexible total 支付（allowedResourceTypes: ['Originium', 'Iron'], amount: 3, cost: { OriginiumShard: 1 }）
            if (leftSpecs != null)
            {
                for (int i = 0; i < leftSpecs.Count; i++)
                {
                    var ls = leftSpecs[i];
                    if (ls?.NormalizedArguments == null) continue;
                    string rType = ItemTransferEffectExecutor.Text(ls.NormalizedArguments, "resourceType");
                    int flexAmt = ItemTransferEffectExecutor.Number(ls.NormalizedArguments, "amount", 0);
                    var allowedArr = ItemTransferEffectExecutor.Value(ls.NormalizedArguments, "allowedResourceTypes");
                    if (string.Equals(rType, "total", StringComparison.OrdinalIgnoreCase) && flexAmt > 0 && allowedArr?.Items != null && allowedArr.Items.Count > 0)
                    {
                        var allowedKinds = new List<AssetValueKind>();
                        foreach (var a in allowedArr.Items)
                        {
                            if (a?.Kind == NormalizedValueKind.String && TryMapResourceName(a.StringValue, out var ak))
                                allowedKinds.Add(ak);
                        }
                        int fixedShard = Math.Max(0, -costDelta.OriginiumShard);
                        int fixedOrig = Math.Max(0, -costDelta.Originium);
                        int fixedIron = Math.Max(0, -costDelta.Iron);
                        int fixedGold = Math.Max(0, -costDelta.GoldVoucher);
                        int totalUnits = flexAmt + fixedShard + fixedOrig + fixedIron + fixedGold;
                        if (totalUnits > 0 && allowedKinds.Count > 0)
                        {
                            structuredOutput?.Add(new StructuredOutletSpec
                            {
                                SourceId = sourceId ?? string.Empty,
                                FixedCost = new AssetDelta
                                {
                                    Originium = fixedOrig,
                                    OriginiumShard = fixedShard,
                                    Iron = fixedIron,
                                    GoldVoucher = fixedGold
                                },
                                FlexibleTotalAmount = flexAmt,
                                FlexibleAllowedKinds = new List<AssetValueKind>(allowedKinds),
                                MaxUses = 1,
                                OutputDelta = rightOutputDelta ?? new AssetDelta(),
                                DeliverableGrossValue = deliverableVal * discountMultiplier,
                                IsCleanupOrQuick = isCleanupOrQuick
                            });

                            // 仅在非清算曲线参考中保留完整 flexAmt 单色上限（实际合计争用由 StructuredOutlets + ResourceConstraintSolver 精确求解）
                            var ftOut = staticVp.Profile?.FormulaTuning;
                            double ptRatio = ftOut?.FuelOutletFloorPassThroughRatio ?? 0.76;
                            double fixPrem = ftOut?.FuelOutletFixedPartPremium ?? 1.15;
                            double unitShare = (deliverableVal / totalUnits) * ptRatio * discountMultiplier;
                            if (fixedShard > 0)
                                EmitOutlet(sourceId, AssetValueKind.OriginiumShard, fixedShard, deliverableVal, unitShare * fixPrem, isCleanupOrQuick, staticVp, round, output);
                            if (fixedOrig > 0)
                                EmitOutlet(sourceId, AssetValueKind.Originium, fixedOrig, deliverableVal, unitShare * fixPrem, isCleanupOrQuick, staticVp, round, output);
                            if (fixedIron > 0)
                                EmitOutlet(sourceId, AssetValueKind.Iron, fixedIron, deliverableVal, unitShare * fixPrem, isCleanupOrQuick, staticVp, round, output);
                            foreach (var ak in allowedKinds)
                                EmitOutlet(sourceId, ak, flexAmt, deliverableVal, unitShare, isCleanupOrQuick, staticVp, round, output);
                            return;
                        }
                    }
                }
            }

            AddOutletsFromCostDelta(sourceId, costDelta, deliverableVal, isCleanupOrQuick, discountMultiplier, staticVp, round, output, structuredOutput, rightOutputDelta);
        }

        private static void AddOutletsFromCostDelta(
            string sourceId,
            AssetDelta costDelta,
            double deliverableVal,
            bool isCleanupOrQuick,
            double discountMultiplier,
            ValueProfileService staticVp,
            int round,
            List<DynamicResourceOutletSpec> output,
            List<StructuredOutletSpec> structuredOutput = null,
            AssetDelta rightOutputDelta = null)
        {
            if (costDelta == null || deliverableVal <= 0.5) return;
            int cO = Math.Max(0, -costDelta.Originium);
            int cS = Math.Max(0, -costDelta.OriginiumShard);
            int cI = Math.Max(0, -costDelta.Iron);
            int cG = Math.Max(0, -costDelta.GoldVoucher);
            int totalBasic = cO + cS + cI;

            if (totalBasic > 0 || cG > 0)
            {
                structuredOutput?.Add(new StructuredOutletSpec
                {
                    SourceId = sourceId ?? string.Empty,
                    FixedCost = new AssetDelta { Originium = cO, OriginiumShard = cS, Iron = cI, GoldVoucher = cG },
                    FlexibleTotalAmount = 0,
                    MaxUses = 1,
                    OutputDelta = rightOutputDelta ?? new AssetDelta(),
                    DeliverableGrossValue = deliverableVal * discountMultiplier,
                    IsCleanupOrQuick = isCleanupOrQuick
                });
            }

            double ptCost = staticVp.Profile?.FormulaTuning?.FuelOutletFloorPassThroughRatio ?? 0.76;
            if (totalBasic > 0 && cG == 0)
            {
                double unitFloor = (deliverableVal / totalBasic) * ptCost * discountMultiplier;
                if (cO > 0) EmitOutlet(sourceId, AssetValueKind.Originium, cO, deliverableVal, unitFloor, isCleanupOrQuick, staticVp, round, output);
                if (cS > 0) EmitOutlet(sourceId, AssetValueKind.OriginiumShard, cS, deliverableVal, unitFloor, isCleanupOrQuick, staticVp, round, output);
                if (cI > 0) EmitOutlet(sourceId, AssetValueKind.Iron, cI, deliverableVal, unitFloor, isCleanupOrQuick, staticVp, round, output);
            }
            else if (cG > 0 && totalBasic == 0)
            {
                double unitFloor = (deliverableVal / cG) * ptCost * discountMultiplier;
                EmitOutlet(sourceId, AssetValueKind.GoldVoucher, cG, deliverableVal, unitFloor, isCleanupOrQuick, staticVp, round, output);
            }
        }

        private static void EmitOutlet(
            string sourceId,
            AssetValueKind kind,
            int cap,
            double deliverableVal,
            double rawFloor,
            bool isCleanupOrQuick,
            ValueProfileService staticVp,
            int round,
            List<DynamicResourceOutletSpec> output)
        {
            if (cap <= 0 || rawFloor <= 0.05) return;
            double basePrice = staticVp.GetBaseUnitPrice(kind);
            var ftCap = staticVp.Profile?.FormulaTuning;
            double maxCap = kind == AssetValueKind.GoldVoucher
                ? basePrice * (ftCap?.FuelOutletGoldFloorCapMult ?? 2.20)
                : basePrice * (ftCap?.FuelOutletBasicFloorCapMult ?? 2.60);
            double clampedFloor = Math.Min(maxCap, rawFloor);

            output.Add(new DynamicResourceOutletSpec
            {
                SourceId = sourceId ?? string.Empty,
                ResourceKind = kind,
                CapacityUnits = cap,
                DeliverableGrossValue = deliverableVal,
                ReservationUnitFloor = clampedFloor,
                IsCleanupOrQuickOutlet = isCleanupOrQuick
            });
        }

        private static bool TryMapResourceName(string raw, out AssetValueKind kind)
        {
            kind = AssetValueKind.Originium;
            if (string.IsNullOrEmpty(raw)) return false;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "originium":
                    kind = AssetValueKind.Originium;
                    return true;
                case "originiumshard":
                case "originium_shard":
                    kind = AssetValueKind.OriginiumShard;
                    return true;
                case "iron":
                    kind = AssetValueKind.Iron;
                    return true;
                case "goldvoucher":
                case "gold_voucher":
                    kind = AssetValueKind.GoldVoucher;
                    return true;
                case "pureoriginium":
                case "pure_originium":
                    kind = AssetValueKind.PureOriginium;
                    return true;
                default:
                    return false;
            }
        }
    }
}
