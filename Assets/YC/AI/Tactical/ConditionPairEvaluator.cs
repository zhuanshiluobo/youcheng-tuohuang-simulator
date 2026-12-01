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

            if (candidate.RequestKind != "effect.condition.confirm" &&
                candidate.RequestKind != "effect.resource.payment_confirmation")
            {
                return result;
            }

            var view = observation.View;
            var request = observation.OpenRequests.FirstOrDefault(r => r.InteractionId == candidate.RequestId);
            if (request == null) return result;

            var ownerNode = view.Effects?.FirstOrDefault(e => e.EffectId == request.OwnerEffectId);
            if (ownerNode == null) return result;

            result.IsConditionEntry = true;
            int round = Math.Max(1, observation.Round);

            // 检查是否属于 Condition 节点或有 Condition 父节点
            EffectNodeView conditionNode = ownerNode.EffectTypeId == EffectTypeIds.Condition
                ? ownerNode
                : view.Effects.FirstOrDefault(e => e.EffectId == ownerNode.ParentEffectId && e.EffectTypeId == EffectTypeIds.Condition);

            if (conditionNode != null)
            {
                // 从当前可见请求或节点参数读取左式成本与右式类型/数量
                AssetDelta leftCost = ExtractNodeAssetDelta(ownerNode);
                result.LeftCostValue = Math.Abs(valueProfile.EvaluateDelta(leftCost, round, isExchange: false).TotalValue);

                // 查找是否同源兄弟或条件参数提示右式目标
                var rightHint = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "rightEffectSummary")?.Value;
                if (rightHint != null && rightHint.Kind == NormalizedValueKind.Object)
                {
                    var rightDelta = ExtractDeltaFromObject(rightHint);
                    result.RightRewardValue = valueProfile.EvaluateDelta(rightDelta, round, isExchange: false).TotalValue;
                }
                else
                {
                    // 根据当前可见盘面检查右式常见目标是否为空（例如移除他人影响力但场上无对手影响力）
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
                    else
                    {
                        result.RightRewardValue = valueProfile.GetCategoryPrior(candidate.EffectSummary?.SourceCategory);
                    }
                }
            }

            return result;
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
