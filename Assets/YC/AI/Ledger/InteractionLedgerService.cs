using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Contracts;
using YC.AI.Valuation;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Ledger
{
    /// <summary>
    /// P4 玩家交互账本服务：
    /// - 直接记账（不溯源父建设或效果树），仅累计本人实际可见且已实际结算的净影响。
    /// - 使用交互发生回合的公共有效单价 v 定价，不受当前关系数值或后续回合变化影响。
    /// - 基于 GameId + ObserverPlayerId + SettledUpdateId 最小去重，随存档恢复不重复累计。
    /// </summary>
    public sealed class InteractionLedgerService
    {
        public bool ApplySettledUpdate(InteractionLedger ledger, InteractionValueUpdate update)
        {
            if (ledger == null) throw new ArgumentNullException(nameof(ledger));
            if (update == null) throw new ArgumentNullException(nameof(update));

            if (update.AffectedPlayerId != ledger.ObserverPlayerId) return false;
            if (update.CounterpartyPlayerId <= 0 || update.CounterpartyPlayerId == ledger.ObserverPlayerId) return false;
            if (string.IsNullOrEmpty(update.SettledUpdateId)) return false;

            string dedupKey = $"{ledger.GameId}|{ledger.ObserverPlayerId}|{update.SettledUpdateId}";
            if (!ledger.ProcessedSettledUpdateIds.Add(dedupKey))
            {
                return false;
            }

            if (Math.Abs(update.ImmediateNetValue) > 1e-9)
            {
                double current = ledger.GetRelation(update.CounterpartyPlayerId);
                ledger.Relations[update.CounterpartyPlayerId] = current + update.ImmediateNetValue;
            }
            ledger.UpdateCount++;
            return true;
        }

        /// <summary>
        /// 从本人可见 GameStateView 中增量同步尚未记账的已结算交互（如他人对我方影响力的移除/放置、他人给予我方资源/分数的已完成效果节点）。
        /// </summary>
        public int SyncFromView(InteractionLedger ledger, GameStateView view, ValueProfileService valueProfile)
        {
            if (ledger == null) throw new ArgumentNullException(nameof(ledger));
            if (view == null || valueProfile == null) return 0;

            if (!string.IsNullOrEmpty(view.GameId))
            {
                if (string.IsNullOrEmpty(ledger.GameId)) ledger.GameId = view.GameId;
                else if (!string.Equals(ledger.GameId, view.GameId, StringComparison.Ordinal)) return 0;
            }

            int appliedCount = 0;
            int round = Math.Max(1, view.Round);

            // 1. 扫描本人可见且已 Completed 的跨玩家交互节点
            if (view.Effects != null)
            {
                foreach (var node in view.Effects)
                {
                    if (node == null || node.Status != EffectNodeStatus.Completed) continue;
                    var update = TryExtractNodeUpdate(node, ledger.ObserverPlayerId, round, valueProfile);
                    if (update != null && ApplySettledUpdate(ledger, update))
                    {
                        appliedCount++;
                    }
                }
            }

            // 2. 扫描已公布的跨玩家事件（如过路费支付、其他玩家直接交互）
            if (view.Events != null)
            {
                foreach (var ev in view.Events)
                {
                    if (ev == null || ev.Sequence <= ledger.LastProcessedEventSequence) continue;
                    ledger.LastProcessedEventSequence = Math.Max(ledger.LastProcessedEventSequence, ev.Sequence);
                    var update = TryExtractEventUpdate(ev, ledger.ObserverPlayerId, round, valueProfile);
                    if (update != null && ApplySettledUpdate(ledger, update))
                    {
                        appliedCount++;
                    }
                }
            }

            return appliedCount;
        }

        private static InteractionValueUpdate TryExtractNodeUpdate(
            EffectNodeView node,
            int observerPlayerId,
            int round,
            ValueProfileService valueProfile)
        {
            if (node.NormalizedArguments?.Kind != NormalizedValueKind.Object) return null;

            int actorPlayerId = ReadPlayerArg(node.NormalizedArguments, "executingPlayer", node.PlayerId);
            if (actorPlayerId <= 0 || actorPlayerId == observerPlayerId) return null;

            var delta = new AssetDelta();
            bool matched = false;

            if (node.EffectTypeId == ResourceEffectTypeIds.Gain ||
                node.EffectTypeId == ResourceEffectTypeIds.GainOpponents)
            {
                int targetPid = ReadPlayerArg(node.NormalizedArguments, "targetPlayerId", node.PlayerId);
                if (targetPid == observerPlayerId)
                {
                    ReadResourcesFromArgs(node.NormalizedArguments, delta, sign: 1);
                    matched = true;
                }
            }
            else if (node.EffectTypeId == ResourceEffectTypeIds.Pay)
            {
                int targetPid = ReadPlayerArg(node.NormalizedArguments, "targetPlayerId", node.PlayerId);
                if (targetPid == observerPlayerId)
                {
                    ReadResourcesFromArgs(node.NormalizedArguments, delta, sign: -1);
                    matched = true;
                }
            }
            else if (node.EffectTypeId == ResourceEffectTypeIds.GainScore)
            {
                int targetPid = ReadPlayerArg(node.NormalizedArguments, "targetPlayerId", node.PlayerId);
                if (targetPid == observerPlayerId)
                {
                    int amount = ReadIntArg(node.NormalizedArguments, "amount", 0);
                    delta.Score += amount;
                    matched = true;
                }
            }
            else if (node.EffectTypeId == InfluenceEffectTypeIds.PlaceInfluence)
            {
                if (HasNonEmptyArg(node.NormalizedArguments, "replaceEffectId")) return null;
                int ownerPid = ReadPlayerArg(node.NormalizedArguments, "ownerPlayerId", node.PlayerId);
                if (ownerPid == observerPlayerId)
                {
                    int count = ReadCompletedCount(node.NormalizedResult, 1);
                    delta.PlaceInfluenceCount += count;
                    matched = true;
                }
            }
            else if (node.EffectTypeId == InfluenceEffectTypeIds.RemoveInfluence)
            {
                if (HasNonEmptyArg(node.NormalizedArguments, "replaceEffectId")) return null;
                int ownerPid = ReadPlayerArg(node.NormalizedArguments, "affectedPlayerId", -1);
                if (ownerPid <= 0) ownerPid = ReadTargetOwnerFromResult(node.NormalizedResult);
                if (ownerPid == observerPlayerId)
                {
                    int count = ReadCompletedCount(node.NormalizedResult, 1);
                    delta.RemoveInfluenceCount -= count;
                    matched = true;
                }
            }
            else if (node.EffectTypeId == InfluenceEffectTypeIds.ReplaceInfluence)
            {
                int affectedPid = ReadPlayerArg(node.NormalizedArguments, "affectedPlayerId", -1);
                if (affectedPid <= 0) affectedPid = ReadTargetOwnerFromResult(node.NormalizedResult);
                int repOwnerPid = ReadPlayerArg(node.NormalizedArguments, "replacementOwner", actorPlayerId);
                int count = ReadCompletedCount(node.NormalizedResult, 1);
                if (affectedPid == observerPlayerId && repOwnerPid != observerPlayerId)
                {
                    delta.ReplaceInfluenceCount -= count;
                    matched = true;
                }
                else if (repOwnerPid == observerPlayerId && affectedPid != observerPlayerId)
                {
                    delta.PlaceInfluenceCount += count;
                    matched = true;
                }
            }
            else if (node.EffectTypeId == InfluenceEffectTypeIds.MoveInfluence)
            {
                int affectedPid = ReadPlayerArg(node.NormalizedArguments, "affectedPlayerId", -1);
                if (affectedPid <= 0) affectedPid = ReadTargetOwnerFromResult(node.NormalizedResult);
                if (affectedPid == observerPlayerId)
                {
                    int count = ReadCompletedCount(node.NormalizedResult, 1);
                    delta.MoveInfluenceCount -= count;
                    matched = true;
                }
            }
            else if (node.EffectTypeId == LuaDomainEffectTypeIds.LoseScore)
            {
                int targetPid = ReadPlayerArg(node.NormalizedArguments, "targetPlayerId", -1);
                if (targetPid <= 0) targetPid = ReadPlayerArg(node.NormalizedArguments, "player", -1);
                if (targetPid <= 0) targetPid = ReadPlayerArg(node.NormalizedResult, "playerId", node.PlayerId);
                if (targetPid == observerPlayerId)
                {
                    int lost = ReadIntArg(node.NormalizedArguments, "amount", ReadIntArg(node.NormalizedResult, "amount", 0));
                    if (TryReadIntProperty(node.NormalizedResult, "previousScore", out int prevScore) &&
                        TryReadIntProperty(node.NormalizedResult, "nextScore", out int nextScore))
                    {
                        lost = Math.Max(0, prevScore - nextScore);
                    }
                    if (lost > 0)
                    {
                        delta.Score -= lost;
                        matched = true;
                    }
                }
            }

            if (!matched || delta.IsZero()) return null;

            double net = valueProfile.EvaluateDelta(delta, round, isExchange: false).TotalValue;
            return new InteractionValueUpdate
            {
                CounterpartyPlayerId = actorPlayerId,
                AffectedPlayerId = observerPlayerId,
                ImmediateNetValue = net,
                Round = round,
                SettledUpdateId = "node:" + node.EffectId
            };
        }

        private static InteractionValueUpdate TryExtractEventUpdate(
            RuleEventView ev,
            int observerPlayerId,
            int round,
            ValueProfileService valueProfile)
        {
            if (ev.Payload?.Kind != NormalizedValueKind.Object) return null;
            int actor = ReadPlayerArg(ev.Payload, "executingPlayerId", ev.PlayerId);
            if (actor <= 0 || actor == observerPlayerId) return null;

            // 仅处理明确标注了受影响玩家为 observerPlayerId 的可见直接交互事件
            int affected = ReadPlayerArg(ev.Payload, "affectedPlayerId", -1);
            if (affected != observerPlayerId) return null;

            var delta = new AssetDelta();
            ReadResourcesFromArgs(ev.Payload, delta, sign: 1);
            int scoreDelta = ReadIntArg(ev.Payload, "scoreDelta", 0);
            delta.Score += scoreDelta;

            if (delta.IsZero()) return null;
            double net = valueProfile.EvaluateDelta(delta, round, isExchange: false).TotalValue;
            return new InteractionValueUpdate
            {
                CounterpartyPlayerId = actor,
                AffectedPlayerId = observerPlayerId,
                ImmediateNetValue = net,
                Round = round,
                SettledUpdateId = "event:" + (string.IsNullOrEmpty(ev.EventId) ? ev.Sequence.ToString() : ev.EventId)
            };
        }

        public static double ComputeRelationBonus(
            InteractionLedger ledger,
            int selfPlayerId,
            IReadOnlyList<DirectPlayerImpact> impacts,
            ValueProfileService valueProfile,
            int round,
            double lambda,
            double halfScale,
            double clampLimit,
            GameStateView view = null)
        {
            if (ledger == null || impacts == null || impacts.Count == 0 || lambda <= 0) return 0.0;
            double h = Math.Max(1.0, halfScale);
            var mergedByTarget = new Dictionary<int, AssetDelta>();
            for (int i = 0; i < impacts.Count; i++)
            {
                var impact = impacts[i];
                if (impact == null || impact.TargetPlayerId <= 0 || impact.TargetPlayerId == selfPlayerId || impact.IsUnknownAmount || impact.TargetDelta == null)
                    continue;
                if (!mergedByTarget.TryGetValue(impact.TargetPlayerId, out var acc))
                {
                    acc = new AssetDelta();
                    mergedByTarget[impact.TargetPlayerId] = acc;
                }
                acc.Originium += impact.TargetDelta.Originium;
                acc.OriginiumShard += impact.TargetDelta.OriginiumShard;
                acc.Iron += impact.TargetDelta.Iron;
                acc.PureOriginium += impact.TargetDelta.PureOriginium;
                acc.GoldVoucher += impact.TargetDelta.GoldVoucher;
                acc.Score += impact.TargetDelta.Score;
                acc.PlaceInfluenceCount += impact.TargetDelta.PlaceInfluenceCount;
                acc.RemoveInfluenceCount += impact.TargetDelta.RemoveInfluenceCount;
                acc.RemoveOwnInfluenceCount += impact.TargetDelta.RemoveOwnInfluenceCount;
                acc.DelayedRemoveOwnInfluenceCount += impact.TargetDelta.DelayedRemoveOwnInfluenceCount;
                acc.ReplaceInfluenceCount += impact.TargetDelta.ReplaceInfluenceCount;
                acc.MoveInfluenceCount += impact.TargetDelta.MoveInfluenceCount;
                acc.MainActionCount += impact.TargetDelta.MainActionCount;
                acc.EnterpriseUpgradeCount += impact.TargetDelta.EnterpriseUpgradeCount;
                acc.EnterpriseSpecialCount += impact.TargetDelta.EnterpriseSpecialCount;
                acc.CoverCharacterCount += impact.TargetDelta.CoverCharacterCount;
                acc.BuildFacilityCount += impact.TargetDelta.BuildFacilityCount;
            }

            double sum = 0.0;
            foreach (var kv in mergedByTarget.OrderBy(x => x.Key))
            {
                int targetPid = kv.Key;
                var targetProfile = DynamicMarginalPricingService.ForTarget(valueProfile, view, targetPid);
                double targetNet = targetProfile.EvaluateDelta(kv.Value, round, isExchange: false).TotalValue;
                int sign = targetNet > 1e-6 ? 1 : targetNet < -1e-6 ? -1 : 0;
                if (sign == 0) continue;

                double r = ledger.GetRelation(targetPid);
                double f = r / (h + Math.Abs(r));
                double w = Math.Min(1.0, Math.Abs(targetNet) / 10.0);
                sum += f * sign * w;
            }
            double limit = Math.Max(0.0, clampLimit);
            return Math.Max(-limit, Math.Min(limit, lambda * sum));
        }

        private static bool HasNonEmptyArg(NormalizedValue obj, string key)
        {
            var val = obj?.Properties?.FirstOrDefault(p => p.Name == key)?.Value;
            if (val == null || val.Kind == NormalizedValueKind.Null) return false;
            if (val.Kind == NormalizedValueKind.String) return !string.IsNullOrEmpty(val.StringValue);
            if (val.Kind == NormalizedValueKind.StableReference) return !string.IsNullOrEmpty(val.ReferenceId);
            return false;
        }

        private static bool TryReadIntProperty(NormalizedValue obj, string key, out int value)
        {
            value = 0;
            if (obj?.Kind != NormalizedValueKind.Object) return false;
            var prop = obj.Properties?.FirstOrDefault(p => p.Name == key)?.Value;
            if (prop?.Kind == NormalizedValueKind.Integer)
            {
                value = (int)prop.IntegerValue;
                return true;
            }
            return false;
        }

        private static int ReadPlayerArg(NormalizedValue obj, string key, int fallback)
        {
            var val = obj?.Properties?.FirstOrDefault(p => p.Name == key)?.Value;
            if (val == null) return fallback;
            if (val.Kind == NormalizedValueKind.Integer) return (int)val.IntegerValue;
            if (val.Kind == NormalizedValueKind.StableReference && TryParsePlayerIdText(val.ReferenceId, out int refPid))
                return refPid;
            if (val.Kind == NormalizedValueKind.String && TryParsePlayerIdText(val.StringValue, out int strPid))
                return strPid;
            if (val.Kind == NormalizedValueKind.Object)
            {
                int pid = ReadPlayerArg(val, "playerId", -1);
                if (pid > 0) return pid;
                pid = ReadPlayerArg(val, "subjectKey", -1);
                if (pid > 0) return pid;
            }
            return fallback;
        }

        private static bool TryParsePlayerIdText(string raw, out int playerId)
        {
            playerId = -1;
            if (string.IsNullOrEmpty(raw)) return false;
            string s = raw;
            if (s.StartsWith("player:", StringComparison.OrdinalIgnoreCase))
                s = s.Substring("player:".Length);
            else if (s.StartsWith("p", StringComparison.OrdinalIgnoreCase))
                s = s.Substring(1);
            return int.TryParse(s, out playerId) && playerId > 0;
        }

        private static int ReadIntArg(NormalizedValue obj, string key, int fallback)
        {
            var val = obj?.Properties?.FirstOrDefault(p => p.Name == key)?.Value;
            return val?.Kind == NormalizedValueKind.Integer ? (int)val.IntegerValue : fallback;
        }

        private static int ReadCompletedCount(NormalizedValue result, int fallback)
        {
            if (result?.Kind == NormalizedValueKind.Object)
            {
                var v = result.Properties.FirstOrDefault(p => p.Name == "completedCount")?.Value;
                if (v?.Kind == NormalizedValueKind.Integer) return (int)v.IntegerValue;
            }
            return fallback;
        }

        private static int ReadTargetOwnerFromResult(NormalizedValue result)
        {
            if (result?.Kind != NormalizedValueKind.Object) return -1;
            int direct = ReadPlayerArg(result, "affectedPlayerId", -1);
            if (direct > 0) return direct;

            var subjects = result.Properties?.FirstOrDefault(p => p.Name == "originalSubjectKeys")?.Value;
            if (subjects?.Kind == NormalizedValueKind.Array && subjects.Items != null)
            {
                foreach (var item in subjects.Items)
                {
                    if (item?.Kind == NormalizedValueKind.String &&
                        item.StringValue != null &&
                        item.StringValue.StartsWith("player:", StringComparison.OrdinalIgnoreCase) &&
                        TryParsePlayerIdText(item.StringValue, out int subPid))
                    {
                        return subPid;
                    }
                }
            }

            var removed = result.Properties?.FirstOrDefault(p => p.Name == "removed")?.Value;
            if (removed?.Kind == NormalizedValueKind.Object)
            {
                int nested = ReadTargetOwnerFromResult(removed);
                if (nested > 0) return nested;
            }
            return -1;
        }

        private static void ReadResourcesFromArgs(NormalizedValue obj, AssetDelta delta, int sign)
        {
            if (obj?.Properties == null) return;
            foreach (var p in obj.Properties)
            {
                if (p.Value?.Kind == NormalizedValueKind.Integer &&
                    Enum.TryParse(p.Name, true, out ResourceType rt))
                {
                    delta.AddResource(rt, sign * (int)p.Value.IntegerValue);
                }
            }
            var resObj = obj.Properties.FirstOrDefault(p => p.Name == "resources")?.Value;
            if (resObj?.Kind == NormalizedValueKind.Object)
            {
                ReadResourcesFromArgs(resObj, delta, sign);
            }
        }
    }
}
