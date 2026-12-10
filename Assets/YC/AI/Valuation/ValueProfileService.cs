using System;
using System.Collections.Generic;
using YC.AI.Contracts;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Valuation
{
    public sealed class AssetValuationBreakdown
    {
        public double BaseNetValue;
        public double ConversionDelta;
        public double TotalValue => BaseNetValue + ConversionDelta;
    }

    public sealed class TentativeValueEstimate
    {
        public double MinValue;
        public double MaxValue;
        public double PointValue;
        public bool IsApproximate;
        public bool IsCalibrated;
    }

    /// <summary>
    /// P1 公共数值服务：实现统一资产计价（B + C == Δv 恒等）、T6 取整阶跃与难估效果倒推。
    /// </summary>
    public sealed class ValueProfileService
    {
        public ValueProfile Profile { get; }

        public ValueProfileService(ValueProfile profile = null)
        {
            Profile = profile ?? ValueProfileFactory.CreateDefault();
            ValueProfileFactory.ValidateProfile(Profile);
        }

        public static int ClampRoundIndex(int round)
        {
            if (round <= 1) return 0;
            if (round >= 8) return 7;
            return round - 1;
        }

        public double GetBaseUnitPrice(AssetValueKind kind)
        {
            return Profile.ReferencePrices.TryGetValue(kind, out double b) ? b : 0.0;
        }

        public double GetConversionRatio(AssetValueKind kind, int round)
        {
            if (Profile.RoundConversionCurves.TryGetValue(kind, out var curve) && curve != null && curve.Length == 8)
            {
                return curve[ClampRoundIndex(round)];
            }
            return 0.0;
        }

        public double GetUnitConversionValue(AssetValueKind kind, int round)
        {
            return GetBaseUnitPrice(kind) * GetConversionRatio(kind, round);
        }

        public double GetEffectiveUnitPrice(AssetValueKind kind, int round)
        {
            return GetBaseUnitPrice(kind) + GetUnitConversionValue(kind, round);
        }

        public double GetEffectReferenceValue(string effectKey)
        {
            if (!string.IsNullOrEmpty(effectKey) &&
                Profile.EffectReferenceValues.TryGetValue(effectKey, out var entry))
            {
                return entry.DefaultValue;
            }
            return 0.0;
        }

        /// <summary>
        /// 第三层效果回合修正比例 c_eff[effectKey, r]（默认 0.0，保持与第一层静态基准恒等）。
        /// </summary>
        public double GetEffectConversionRatio(string effectKey, int round)
        {
            if (!string.IsNullOrEmpty(effectKey) &&
                Profile.EffectRoundCurves != null &&
                Profile.EffectRoundCurves.TryGetValue(effectKey, out var curve) &&
                curve != null && curve.Length == 8)
            {
                return Math.Max(-0.80, Math.Min(1.00, curve[ClampRoundIndex(round)]));
            }
            return 0.0;
        }

        /// <summary>
        /// 第三层生效的效果价值 = 第一层静态基准 * (1 + 第三层回合修正比例)。
        /// </summary>
        public double GetEffectValue(string effectKey, int round)
        {
            return GetEffectReferenceValue(effectKey) * (1.0 + GetEffectConversionRatio(effectKey, round));
        }

        public double GetSpecialMarkerValue(string markerDefinitionId, int round = 1)
        {
            if (string.IsNullOrEmpty(markerDefinitionId) || Profile.SpecialMarkerValues == null)
                return 0.0;
            if (Profile.SpecialMarkerValues.TryGetValue(markerDefinitionId, out var def) &&
                def?.RoundValues != null && def.RoundValues.Length == 8)
            {
                return def.RoundValues[ClampRoundIndex(round)];
            }
            return 0.0;
        }

        public double GetCategoryPrior(string sourceCategory)
        {
            if (!string.IsNullOrEmpty(sourceCategory))
            {
                if (Profile.CategoryFallbackPriors.TryGetValue(sourceCategory, out double exact))
                    return exact;
                int colon = sourceCategory.IndexOf(':');
                if (colon > 0 && Profile.CategoryFallbackPriors.TryGetValue(sourceCategory.Substring(0, colon), out double prefix))
                    return prefix;
            }
            return Profile.CategoryFallbackPriors.TryGetValue("unknown", out double fallback) ? fallback : 0.0;
        }

        /// <summary>
        /// 评价一组资产与基础效果的变化。
        /// 纯增减直接用有效单价 v（ConversionDelta=0）；兑换操作才拆分为 B + C（两者严格满足 B + C == Δv）。
        /// </summary>
        public AssetValuationBreakdown EvaluateDelta(AssetDelta delta, int round, bool isExchange, bool includeActionBudget = false)
        {
            var result = new AssetValuationBreakdown();
            if (delta == null) return result;

            void AccumulateAsset(AssetValueKind kind, int qty)
            {
                if (qty == 0) return;
                double b = GetBaseUnitPrice(kind);
                double u = GetUnitConversionValue(kind, round);
                if (isExchange)
                {
                    result.BaseNetValue += qty * b;
                    result.ConversionDelta += qty * u;
                }
                else
                {
                    result.BaseNetValue += qty * (b + u);
                }
            }

            AccumulateAsset(AssetValueKind.Originium, delta.Originium);
            AccumulateAsset(AssetValueKind.OriginiumShard, delta.OriginiumShard);
            AccumulateAsset(AssetValueKind.Iron, delta.Iron);
            AccumulateAsset(AssetValueKind.PureOriginium, delta.PureOriginium);
            AccumulateAsset(AssetValueKind.GoldVoucher, delta.GoldVoucher);
            AccumulateAsset(AssetValueKind.Score, delta.Score);

            // 基础影响力与整体行动参考值（与子效果严格二选一；受第三层 EffectRoundCurves 回合调节，默认曲线为 0 时严格等于一层静态价）
            if (delta.ReplaceInfluenceCount != 0)
            {
                result.BaseNetValue += delta.ReplaceInfluenceCount * GetEffectValue("influence.replace", round);
            }
            else
            {
                int place = delta.PlaceInfluenceCount;
                int remOwnImm = Math.Max(0, delta.RemoveOwnInfluenceCount);
                int remOwnDel = Math.Max(0, delta.DelayedRemoveOwnInfluenceCount);

                if (place > 0 && (remOwnImm > 0 || remOwnDel > 0))
                {
                    // 第二层同动作正负配对纠偏（通用物理等价，不加跨区重排溢价——move 本身即可全图自由移动）：
                    // 1) 先下子 + 收尾拔自己：等价于 1 次 move + 1 轮当回合采集/控区租期红利；
                    // 2) 拔自己 + 下子（立即）：严格等价于 1 次 move。
                    double moveRef = GetEffectValue("influence.move", round);
                    double rentalBonus = round <= 6 ? 3.0 : 2.0;

                    int pairDel = Math.Min(place, remOwnDel);
                    if (pairDel > 0)
                    {
                        result.BaseNetValue += pairDel * (moveRef + rentalBonus);
                        place -= pairDel;
                        remOwnDel -= pairDel;
                    }

                    int pairImm = Math.Min(place, remOwnImm);
                    if (pairImm > 0)
                    {
                        result.BaseNetValue += pairImm * moveRef;
                        place -= pairImm;
                        remOwnImm -= pairImm;
                    }
                }

                if (place != 0)
                    result.BaseNetValue += place * GetEffectValue("influence.place", round);
                if (delta.RemoveInfluenceCount != 0)
                    result.BaseNetValue += delta.RemoveInfluenceCount * GetEffectValue("influence.remove", round);

                int leftoverRemOwn = remOwnImm + remOwnDel;
                if (leftoverRemOwn > 0)
                {
                    double ownCost = GetEffectValue("influence.remove_own", round);
                    result.BaseNetValue += leftoverRemOwn * (ownCost < 0.0 ? ownCost : -10.0);
                }
            }

            if (delta.MoveInfluenceCount != 0)
                result.BaseNetValue += delta.MoveInfluenceCount * GetEffectValue("influence.move", round);
            if (delta.EnterpriseUpgradeCount != 0)
                result.BaseNetValue += delta.EnterpriseUpgradeCount * GetEffectValue("enterprise.upgrade", round);
            if (delta.EnterpriseSpecialCount != 0)
                result.BaseNetValue += delta.EnterpriseSpecialCount * GetEffectValue("enterprise.special", round);
            if (delta.CoverCharacterCount != 0)
                result.BaseNetValue += delta.CoverCharacterCount * GetEffectValue("character.cover", round);

            if (includeActionBudget)
            {
                if (delta.MainActionCount != 0)
                    result.BaseNetValue += delta.MainActionCount * GetEffectValue("action.main", round);
                if (delta.BuildFacilityCount != 0)
                    result.BaseNetValue += delta.BuildFacilityCount * GetEffectValue("facility.build", round);
            }

            return result;
        }

        /// <summary>
        /// T6 终局转化后的固定取整阶跃估值（不改规则，只读当前可见库存）。
        /// </summary>
        public AssetValuationBreakdown EvaluateEndgameRoundingDelta(ResourceSet currentInventory, AssetDelta delta)
        {
            var result = new AssetValuationBreakdown();
            if (delta == null) return result;
            var cfg = Profile.ScoringConfig ?? new EndgameScoringConfig();
            double scorePrice = GetBaseUnitPrice(AssetValueKind.Score);

            double StepValue(int currentCount, int change, int unitPerScore)
            {
                if (change == 0 || unitPerScore <= 0) return 0.0;
                int before = Math.Max(0, currentCount);
                int after = Math.Max(0, before + change);
                int stepScore = (after / unitPerScore) - (before / unitPerScore);
                double remBefore = (before % unitPerScore) / (double)unitPerScore;
                double remAfter = (after % unitPerScore) / (double)unitPerScore;
                double tailDelta = (remAfter - remBefore) * cfg.TailFractionDiscount;
                return (stepScore + tailDelta) * scorePrice;
            }

            int curOriginium = currentInventory?.Originium ?? 0;
            int curShard = currentInventory?.OriginiumShard ?? 0;
            int curIron = currentInventory?.Iron ?? 0;

            double val = 0.0;
            val += StepValue(curIron, delta.Iron, cfg.IronUnitsPerScore);
            val += StepValue(curShard, delta.OriginiumShard, cfg.OriginiumShardUnitsPerScore);
            val += StepValue(curOriginium, delta.Originium, cfg.OriginiumUnitsPerScore);
            val += delta.PureOriginium * cfg.PureOriginiumScorePerUnit * scorePrice;
            val += delta.Score * scorePrice;
            val += delta.GoldVoucher * cfg.GoldVoucherTiebreakWeight;

            result.BaseNetValue = val;
            return result;
        }

        /// <summary>
        /// 统一资产与行为净值评估（含 R7–R8 终局资源阶跃取整与非资源行动项保留）。
        /// </summary>
        public AssetValuationBreakdown EvaluateDeltaWithEndgame(
            ResourceSet currentInventory,
            AssetDelta delta,
            int round,
            bool isExchange = false,
            bool includeActionBudget = false,
            bool useEndgameRounding = true)
        {
            if (delta == null || delta.IsZero()) return new AssetValuationBreakdown();
            int r = Math.Max(1, round);
            if (useEndgameRounding && r >= 7)
            {
                var rounding = EvaluateEndgameRoundingDelta(currentInventory, delta);
                var nonResourceDelta = new AssetDelta
                {
                    PlaceInfluenceCount = delta.PlaceInfluenceCount,
                    RemoveInfluenceCount = delta.RemoveInfluenceCount,
                    RemoveOwnInfluenceCount = delta.RemoveOwnInfluenceCount,
                    DelayedRemoveOwnInfluenceCount = delta.DelayedRemoveOwnInfluenceCount,
                    ReplaceInfluenceCount = delta.ReplaceInfluenceCount,
                    MoveInfluenceCount = delta.MoveInfluenceCount,
                    MainActionCount = delta.MainActionCount,
                    EnterpriseUpgradeCount = delta.EnterpriseUpgradeCount,
                    EnterpriseSpecialCount = delta.EnterpriseSpecialCount,
                    CoverCharacterCount = delta.CoverCharacterCount,
                    BuildFacilityCount = delta.BuildFacilityCount
                };
                var effVal = nonResourceDelta.IsZero()
                    ? new AssetValuationBreakdown()
                    : EvaluateDelta(nonResourceDelta, r, isExchange: false, includeActionBudget: includeActionBudget);
                return new AssetValuationBreakdown
                {
                    BaseNetValue = rounding.BaseNetValue + effVal.BaseNetValue,
                    ConversionDelta = effVal.ConversionDelta
                };
            }

            return EvaluateDelta(delta, r, isExchange, includeActionBudget);
        }

        /// <summary>
        /// 难估效果离线倒推：特殊效果暂定价值 ≈ 整体参考预算 - 已知效果的净价值（未含转化修正口径）。
        /// </summary>
        public TentativeValueEstimate DeriveTentativeEffectValue(string overallBudgetKey, AssetDelta knownEffectsDelta)
        {
            if (!Profile.EffectReferenceValues.TryGetValue(overallBudgetKey ?? string.Empty, out var budget))
            {
                return new TentativeValueEstimate { IsApproximate = true, IsCalibrated = false };
            }

            double knownBaseNet = 0.0;
            if (knownEffectsDelta != null)
            {
                knownBaseNet += knownEffectsDelta.Originium * GetBaseUnitPrice(AssetValueKind.Originium);
                knownBaseNet += knownEffectsDelta.OriginiumShard * GetBaseUnitPrice(AssetValueKind.OriginiumShard);
                knownBaseNet += knownEffectsDelta.Iron * GetBaseUnitPrice(AssetValueKind.Iron);
                knownBaseNet += knownEffectsDelta.PureOriginium * GetBaseUnitPrice(AssetValueKind.PureOriginium);
                knownBaseNet += knownEffectsDelta.GoldVoucher * GetBaseUnitPrice(AssetValueKind.GoldVoucher);
                knownBaseNet += knownEffectsDelta.Score * GetBaseUnitPrice(AssetValueKind.Score);
                knownBaseNet += knownEffectsDelta.PlaceInfluenceCount * GetEffectReferenceValue("influence.place");
                knownBaseNet += knownEffectsDelta.RemoveInfluenceCount * GetEffectReferenceValue("influence.remove");
                knownBaseNet += knownEffectsDelta.ReplaceInfluenceCount * GetEffectReferenceValue("influence.replace");
                knownBaseNet += knownEffectsDelta.MoveInfluenceCount * GetEffectReferenceValue("influence.move");
            }

            return new TentativeValueEstimate
            {
                MinValue = budget.MinValue - knownBaseNet,
                MaxValue = budget.MaxValue - knownBaseNet,
                PointValue = budget.DefaultValue - knownBaseNet,
                IsApproximate = true,
                IsCalibrated = false
            };
        }
    }
}
