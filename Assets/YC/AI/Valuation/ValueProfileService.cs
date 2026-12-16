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
        public SeatDynamicPricingSnapshot DynamicPricing { get; }

        public ValueProfileService(ValueProfile profile = null)
        {
            Profile = profile ?? ValueProfileFactory.CreateDefault();
            ValueProfileFactory.ValidateProfile(Profile);
        }

        private ValueProfileService(ValueProfile validatedProfile, SeatDynamicPricingSnapshot dynamicPricing)
        {
            Profile = validatedProfile;
            DynamicPricing = dynamicPricing;
        }

        public ValueProfileService WithDynamicPricing(SeatDynamicPricingSnapshot snapshot)
        {
            if (ReferenceEquals(DynamicPricing, snapshot)) return this;
            return new ValueProfileService(Profile, snapshot);
        }

        public ValueProfileService WithoutDynamicPricing()
        {
            if (DynamicPricing == null) return this;
            return new ValueProfileService(Profile, null);
        }

        public static int ClampRoundIndex(int round)
        {
            if (round < 0 || round > 8)
            {
                throw new ArgumentOutOfRangeException(nameof(round), round, $"回合数必须在 0..8 范围内（0 为开局准备，1..8 为正式回合），实际为 {round}。");
            }
            return round == 0 ? 0 : round - 1;
        }

        public double GetBaseUnitPrice(AssetValueKind kind)
        {
            if (Profile.ReferencePrices == null || !Profile.ReferencePrices.TryGetValue(kind, out double b))
            {
                throw new KeyNotFoundException($"ReferencePrices 中未配置资产类型 '{kind}'。");
            }
            return b;
        }

        public double GetConversionRatio(AssetValueKind kind, int round)
        {
            if (Profile.RoundConversionCurves == null ||
                !Profile.RoundConversionCurves.TryGetValue(kind, out var curve) ||
                curve == null || curve.Length != 8)
            {
                throw new InvalidOperationException($"RoundConversionCurves 中未配置 '{kind}' 或曲线长度不为 8。");
            }
            return curve[ClampRoundIndex(round)];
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
            if (string.IsNullOrWhiteSpace(effectKey) ||
                Profile.EffectReferenceValues == null ||
                !Profile.EffectReferenceValues.TryGetValue(effectKey, out var entry) ||
                entry == null)
            {
                throw new KeyNotFoundException($"EffectReferenceValues 中未注册效果键 '{effectKey}'。");
            }
            return entry.DefaultValue;
        }

        /// <summary>
        /// 第三层效果 8 回合修正比例 c_eff[effectKey, r]（无安全带夹紧；引用未注册效果键或曲线长度非 8 直接抛异常）。
        /// </summary>
        public double GetEffectConversionRatio(string effectKey, int round)
        {
            int idx = ClampRoundIndex(round);
            if (string.IsNullOrWhiteSpace(effectKey) ||
                Profile.EffectReferenceValues == null ||
                !Profile.EffectReferenceValues.ContainsKey(effectKey))
            {
                throw new KeyNotFoundException($"GetEffectConversionRatio 引用了未注册的效果键 '{effectKey}'。");
            }
            if (Profile.EffectRoundCurves != null &&
                Profile.EffectRoundCurves.TryGetValue(effectKey, out var curve))
            {
                if (curve == null || curve.Length != 8)
                {
                    throw new InvalidOperationException($"EffectRoundCurves['{effectKey}'] 为 null 或长度不为 8。");
                }
                return curve[idx];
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

        public bool TryGetSpecialMarkerValue(string markerDefinitionId, int round, out double value)
        {
            int idx = ClampRoundIndex(round);
            if (!string.IsNullOrEmpty(markerDefinitionId) &&
                Profile.SpecialMarkerValues != null &&
                Profile.SpecialMarkerValues.TryGetValue(markerDefinitionId, out var def))
            {
                if (def?.RoundValues == null || def.RoundValues.Length != 8)
                {
                    throw new InvalidOperationException($"SpecialMarkerValues['{markerDefinitionId}'] 的 RoundValues 为 null 或长度不为 8。");
                }
                value = def.RoundValues[idx];
                return true;
            }
            value = 0.0;
            return false;
        }

        public double GetSpecialMarkerValue(string markerDefinitionId, int round = 1)
        {
            if (!TryGetSpecialMarkerValue(markerDefinitionId, round, out double value))
            {
                throw new KeyNotFoundException($"SpecialMarkerValues 中未注册特殊标记 '{markerDefinitionId}'。");
            }
            return value;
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
                if (DynamicPricing != null)
                {
                    double dynTotal = DynamicPricing.EvaluateResourceDelta(kind, qty, this, round);
                    if (isExchange)
                    {
                        result.BaseNetValue += qty * b;
                        result.ConversionDelta += dynTotal - (qty * b);
                    }
                    else
                    {
                        result.BaseNetValue += dynTotal;
                    }
                    return;
                }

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

            if (DynamicPricing != null && DynamicPricing.TryEvaluateTerminalConstrainedDelta(delta, this, out double constrainedVal))
            {
                if (isExchange)
                {
                    double baseSum = delta.Originium * GetBaseUnitPrice(AssetValueKind.Originium)
                                   + delta.OriginiumShard * GetBaseUnitPrice(AssetValueKind.OriginiumShard)
                                   + delta.Iron * GetBaseUnitPrice(AssetValueKind.Iron)
                                   + delta.PureOriginium * GetBaseUnitPrice(AssetValueKind.PureOriginium)
                                   + delta.GoldVoucher * GetBaseUnitPrice(AssetValueKind.GoldVoucher)
                                   + delta.Score * GetBaseUnitPrice(AssetValueKind.Score);
                    result.BaseNetValue += baseSum;
                    result.ConversionDelta += constrainedVal - baseSum;
                }
                else
                {
                    result.BaseNetValue += constrainedVal;
                }
            }
            else
            {
                AccumulateAsset(AssetValueKind.Originium, delta.Originium);
                AccumulateAsset(AssetValueKind.OriginiumShard, delta.OriginiumShard);
                AccumulateAsset(AssetValueKind.Iron, delta.Iron);
                AccumulateAsset(AssetValueKind.PureOriginium, delta.PureOriginium);
                AccumulateAsset(AssetValueKind.GoldVoucher, delta.GoldVoucher);
                AccumulateAsset(AssetValueKind.Score, delta.Score);
            }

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
                int totalRemovedOwn = remOwnImm + remOwnDel;

                if (place > 0 && (remOwnImm > 0 || remOwnDel > 0))
                {
                    // 第二层同动作正负配对纠偏（通用物理等价，不加跨区重排溢价——move 本身即可全图自由移动）：
                    // 1) 先下子 + 收尾拔自己：等价于 1 次 move + 1 轮当回合采集/控区租期红利；
                    // 2) 拔自己 + 下子（立即）：严格等价于 1 次 move。
                    double moveRef = GetEffectValue("influence.move", round);
                    var ft = Profile.FormulaTuning ?? new TacticalFormulaParams();
                    double rentalBonus = round <= 6 ? ft.DelayedRemoveRentalBonusEarly : ft.DelayedRemoveRentalBonusLate;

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
                    result.BaseNetValue += leftoverRemOwn * ownCost;
                }

                if (totalRemovedOwn > 0 && DynamicPricing != null && DynamicPricing.RemoveOwnTriggerBonusPerUse > 0.0)
                {
                    double triggerBonus = totalRemovedOwn * DynamicPricing.RemoveOwnTriggerBonusPerUse;
                    if (isExchange)
                        result.ConversionDelta += triggerBonus;
                    else
                        result.BaseNetValue += triggerBonus;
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
        /// 统一资产与行为净值评估（已关闭 R7–R8 终局阶跃取整覆盖，全程统一走 8 回合曲线计价）。
        /// </summary>
        public AssetValuationBreakdown EvaluateDeltaWithEndgame(
            ResourceSet currentInventory,
            AssetDelta delta,
            int round,
            bool isExchange = false,
            bool includeActionBudget = false,
            bool useEndgameRounding = false)
        {
            if (delta == null || delta.IsZero()) return new AssetValuationBreakdown();
            return EvaluateDelta(delta, round, isExchange, includeActionBudget);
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
