using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Contracts;
using YC.AI.Valuation;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Tactical
{
    public sealed class ConditionPairEvaluation
    {
        public bool IsConditionEntry;
        public bool RightSideEmptyOrUnachievable;
        public double LeftCostValue;
        public double RightRewardValue;
        public double NetPairedValue => RightSideEmptyOrUnachievable ? -Math.Abs(LeftCostValue) - 10.0 : RightRewardValue - LeftCostValue;
    }

    /// <summary>
    /// 纯只读条件式（Effect.Condition）成对打包评估：
    /// 把左式完整成本与右式在当前盘面的可达收益（含右式候选集是否为空）成对评估，避免盲目付费后右式空转。
    /// </summary>
    public static class ConditionPairEvaluator
    {
        public static ConditionPairEvaluation Evaluate(
            BotObservation observation,
            BotCandidate candidate,
            ValueProfileService valueProfile)
        {
            var result = new ConditionPairEvaluation();
            if (observation?.View == null || candidate == null || valueProfile == null)
                return result;

            if (candidate.EffectSummary?.IsDeclineOrEnd == true)
            {
                return result;
            }

            if (candidate.RequestKind != "effect.condition.confirm" &&
                candidate.RequestKind != "effect.resource.payment_confirmation" &&
                candidate.RequestKind != "action.decline_effect")
            {
                return result;
            }

            var view = observation.View;
            var request = observation.OpenRequests.FirstOrDefault(r => r.InteractionId == candidate.RequestId);
            if (request == null) return result;

            var ownerNode = view.Effects?.FirstOrDefault(e => e.EffectId == request.OwnerEffectId);

            // 检查 PromptParameters 中是否显式标注 canPay == false
            var canPayVal = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "canPay")?.Value;
            if (canPayVal?.Kind == NormalizedValueKind.Boolean && !canPayVal.BooleanValue)
            {
                result.IsConditionEntry = true;
                result.RightSideEmptyOrUnachievable = true;
                return result;
            }

            // 若 BotCandidateAdapter 已通过公开文本目录精确解析了条件式的左右资产变化（Full 覆盖且有净变化），
            // 直接交由 TacticalDecisionService 的统一 AssetDelta / 终局取整公式计价，不再用粗略先验覆盖！
            if (candidate.EffectSummary != null &&
                candidate.EffectSummary.CoverageLevel == ValuationCoverageLevel.Full &&
                (!candidate.EffectSummary.SelfDelta.IsZero() || Math.Abs(candidate.EffectSummary.MechanismScoreBonus) > 1e-6))
            {
                return result;
            }

            string sourceKind = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "sourceKind")?.Value?.StringValue ?? string.Empty;
            string authKind = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "authorizationKind")?.Value?.StringValue ?? string.Empty;
            string ruleCondOwnerId = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "ruleConditionOwnerEffectId")?.Value?.StringValue ?? string.Empty;

            EffectNodeView conditionNode = null;
            if (!string.IsNullOrEmpty(ruleCondOwnerId))
            {
                conditionNode = view.Effects?.FirstOrDefault(e => e.EffectId == ruleCondOwnerId);
            }
            if (conditionNode == null && ownerNode != null)
            {
                conditionNode = ownerNode.EffectTypeId == EffectTypeIds.Condition
                    ? ownerNode
                    : view.Effects?.FirstOrDefault(e => e.EffectId == ownerNode.ParentEffectId && e.EffectTypeId == EffectTypeIds.Condition);
            }

            bool isDeclineGate = candidate.RequestKind == "action.decline_effect";
            if (conditionNode == null && !isDeclineGate && ownerNode == null)
            {
                return result;
            }

            result.IsConditionEntry = true;
            int round = Math.Max(1, observation.Round);

            // 1. 提取左式/当前支付成本：优先读 PromptParameters.remainingCost / cost，再回退 ownerNode 参数
            AssetDelta leftCost = ExtractCostFromPromptParams(request.PromptParameters);
            if (leftCost.IsZero() && ownerNode != null)
            {
                leftCost = ExtractNodeAssetDelta(ownerNode);
            }

            if (round >= 7 && !leftCost.IsZero())
            {
                var negCost = new AssetDelta
                {
                    Originium = -leftCost.Originium,
                    OriginiumShard = -leftCost.OriginiumShard,
                    Iron = -leftCost.Iron,
                    PureOriginium = -leftCost.PureOriginium,
                    GoldVoucher = -leftCost.GoldVoucher,
                    Score = -leftCost.Score,
                    PlaceInfluenceCount = -leftCost.PlaceInfluenceCount,
                    RemoveInfluenceCount = -leftCost.RemoveInfluenceCount,
                    RemoveOwnInfluenceCount = -leftCost.RemoveOwnInfluenceCount,
                    DelayedRemoveOwnInfluenceCount = -leftCost.DelayedRemoveOwnInfluenceCount,
                    ReplaceInfluenceCount = -leftCost.ReplaceInfluenceCount,
                    MoveInfluenceCount = -leftCost.MoveInfluenceCount,
                    MainActionCount = -leftCost.MainActionCount,
                    EnterpriseUpgradeCount = -leftCost.EnterpriseUpgradeCount,
                    EnterpriseSpecialCount = -leftCost.EnterpriseSpecialCount,
                    CoverCharacterCount = -leftCost.CoverCharacterCount,
                    BuildFacilityCount = -leftCost.BuildFacilityCount
                };
                result.LeftCostValue = Math.Abs(valueProfile.EvaluateDeltaWithEndgame(
                    observation.Self?.Resources, negCost, round, isExchange: false, includeActionBudget: false, useEndgameRounding: true).TotalValue);
            }
            else
            {
                result.LeftCostValue = Math.Abs(valueProfile.EvaluateDeltaWithEndgame(
                    observation.Self?.Resources, leftCost, round, isExchange: false, includeActionBudget: false, useEndgameRounding: false).TotalValue);
            }

            // 2. 若是玩家已主动选择的主行动/建设支付确认且可支付，不应在支付门口自我反悔
            if ((string.Equals(sourceKind, "main_action", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(authKind, "main_action", StringComparison.OrdinalIgnoreCase)) &&
                conditionNode == null)
            {
                result.RightRewardValue = result.LeftCostValue + 8.0;
                return result;
            }

            // 3. 估算右式/可选效果收益
            var rightHint = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "rightEffectSummary")?.Value;
            if (rightHint != null && rightHint.Kind == NormalizedValueKind.Object)
            {
                var rightDelta = ExtractDeltaFromObject(rightHint);
                result.RightRewardValue = valueProfile.EvaluateDelta(rightDelta, round, isExchange: false).TotalValue;
            }
            else
            {
                string rightType = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "rightEffectType")?.Value?.StringValue ?? string.Empty;
                if (rightType.Contains("remove", StringComparison.OrdinalIgnoreCase))
                {
                    bool anyOpponentInfluence = view.Map?.Influences?.Any(i => i.PlayerId != observation.SeatPlayerId) == true;
                    if (!anyOpponentInfluence)
                    {
                        result.RightSideEmptyOrUnachievable = true;
                        return result;
                    }
                    result.RightRewardValue = valueProfile.GetEffectReferenceValue("influence.remove");
                }
                else if (rightType.Contains("place", StringComparison.OrdinalIgnoreCase))
                {
                    if (observation.Self.InfluenceSupply <= 0)
                    {
                        result.RightSideEmptyOrUnachievable = true;
                        return result;
                    }
                    result.RightRewardValue = valueProfile.GetEffectReferenceValue("influence.place");
                }
                else if (conditionNode != null ||
                         string.Equals(sourceKind, "condition", StringComparison.OrdinalIgnoreCase) ||
                         (isDeclineGate && !leftCost.IsZero()))
                {
                    // 优先复用 SpecAnalyzer 已对候选总结出的右式结构化净值，严禁无视左式成本盲目假定 * 1.15 稳赚
                    var sum = candidate.EffectSummary;
                    if (sum != null && sum.CoverageLevel == ValuationCoverageLevel.Full &&
                        (!sum.SelfDelta.IsZero() || Math.Abs(sum.MechanismScoreBonus) > 1e-6))
                    {
                        double fullNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(sum, valueProfile, view, observation.SeatPlayerId, round);
                        result.RightRewardValue = fullNet + result.LeftCostValue;
                    }
                    else if (leftCost.PureOriginium > 0 || leftCost.Score > 0)
                    {
                        result.RightRewardValue = 10.0;
                    }
                    else
                    {
                        double prior = valueProfile.GetCategoryPrior(sum?.SourceCategory);
                        result.RightRewardValue = prior > 0.0 ? prior : 12.0;
                    }
                }
                else
                {
                    // 无成本的通用可选效果（如可选额外操作/奖励）：积极执行
                    double prior = valueProfile.GetCategoryPrior(candidate.EffectSummary?.SourceCategory);
                    result.RightRewardValue = Math.Max(prior, 8.0);
                }
            }

            return result;
        }

        private static AssetDelta ExtractCostFromPromptParams(NormalizedValue promptParams)
        {
            var delta = new AssetDelta();
            if (promptParams?.Kind != NormalizedValueKind.Object) return delta;
            var rem = promptParams.Properties.FirstOrDefault(p => p.Name == "remainingCost")?.Value;
            if (rem?.Kind == NormalizedValueKind.Object)
            {
                var d = ExtractDeltaFromObject(rem);
                if (!d.IsZero()) return d;
            }
            var cost = promptParams.Properties.FirstOrDefault(p => p.Name == "cost")?.Value;
            if (cost?.Kind == NormalizedValueKind.Object)
            {
                var d = ExtractDeltaFromObject(cost);
                if (!d.IsZero()) return d;
            }
            return delta;
        }

        private static AssetDelta ExtractNodeAssetDelta(EffectNodeView node)
        {
            if (node?.NormalizedArguments?.Kind != NormalizedValueKind.Object) return new AssetDelta();
            return ExtractDeltaFromObject(node.NormalizedArguments);
        }

        private static AssetDelta ExtractDeltaFromObject(NormalizedValue obj)
        {
            var delta = new AssetDelta();
            if (obj?.Kind != NormalizedValueKind.Object) return delta;

            foreach (var prop in obj.Properties)
            {
                if (prop.Value?.Kind == NormalizedValueKind.Integer &&
                    Enum.TryParse(prop.Name, true, out ResourceType rt))
                {
                    delta.AddResource(rt, (int)prop.Value.IntegerValue);
                }
                else if (prop.Name == "cost" && prop.Value?.Kind == NormalizedValueKind.Object)
                {
                    foreach (var c in prop.Value.Properties)
                    {
                        if (c.Value?.Kind == NormalizedValueKind.Integer &&
                            Enum.TryParse(c.Name, true, out ResourceType crt))
                        {
                            delta.AddResource(crt, (int)c.Value.IntegerValue);
                        }
                    }
                }
            }
            return delta;
        }
    }
}
