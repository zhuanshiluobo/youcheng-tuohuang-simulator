using System;
using System.Linq;
using YC.Domain.Effects;
using YC.Domain.Items;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Infrastructure.Lua
{
    public static class AbilityEventLuaFacts
    {
        public const string Version = "ability_events.v2.1.0.4";
        public static bool MatchesCompletion(GameState state, RuleEvent ruleEvent, AbilitySourceDeclaration declaration)
            => AbilityCompletionSourceCatalog.MatchesCompletion(state, ruleEvent, declaration);

        public static NormalizedValue Enrich(GameState state, RuleEvent ruleEvent, NormalizedValue original, int? observingPlayerId = null)
        {
            var payload = FacilityLayerLuaCatalog.EnrichEventPayload(state, ruleEvent, original);
            if (ruleEvent.EventType != "EffectCompleted") return payload;
            var completedNode = state.EffectRuntime.EffectNodes.Find(n => n.EffectId == ruleEvent.SourceEffectId &&
                n.CompletedEventId == ruleEvent.EventId);
            if (completedNode?.EffectTypeId == TypeId && Text(payload, "outcome") == "completed")
                return WithMovementOrigins(state, completedNode, ruleEvent, payload, observingPlayerId ?? ruleEvent.PlayerId);
            if (completedNode?.EffectTypeId != LuaDomainEffectTypeIds.Choice) return payload;
            var choice = completedNode;
            var requests = state.EffectRuntime.InteractionRequests.Where(r => r.OwnerEffectId == choice.EffectId).ToList();
            // 空候选可正常完成；没有实际回答就不补造interactionId。
            if (requests.Count == 0) return payload;
            // 数量范围按真实库存刷新时，旧回答仍是历史。与执行器消费答案的顺序一致，
            // 只将最后一条实际完成请求作为续接身份，不把过期回答冒充本次完成。
            var completed = requests.Last();
            if (completed.Status != "answered" ||
                requests.Where(r => r.Status == "answered").Any(r => r.AnsweredAtRevision < 1 || r.AnsweredAtRevision > state.EffectRuntime.StateRevision))
                throw new InvalidOperationException("choice_completed_interaction_invalid");
            string id = completed.GetStableInteractionId();
            var result = payload?.Kind == NormalizedValueKind.Object ? payload.Clone() : Object("result", payload?.Clone() ?? NormalizedValue.CreateNull());
            var existing = Value(result, "interactionId");
            if (existing != null)
            {
                if (existing.Kind != NormalizedValueKind.String || existing.StringValue != id)
                    throw new InvalidOperationException("choice_completed_interaction_conflict");
                return result;
            }
            result.Properties.Add(new NormalizedValueEntry { Name = "interactionId", Value = NormalizedValue.CreateString(id) });
            result.Properties.Sort((a,b) => StringComparer.Ordinal.Compare(a.Name,b.Name));
            return result;
        }

        private static NormalizedValue WithMovementOrigins(GameState state, EffectNodeRuntimeState node, RuleEvent completion,
            NormalizedValue payload, int playerId)
        {
            var receipt = node.ItemMovementV4?.Receipt ?? node.CommonItemMovementV4?.Receipt ?? node.CharacterCoverMovementV4?.Receipt;
            var viewer = GameStateViewer.Player(playerId);
            if (receipt == null || !GameStateVisibilityPolicy.IsVisible(completion.Visibility, completion.PlayerId, viewer)) return payload;

            var changes = receipt.Result.PositionChanges;
            var origins = NormalizedValue.CreateArray(null);
            if (changes.Count > 0)
            {
                var visibleZones = new ItemZoneQuery().Project(state, viewer).Zones.Where(z => z.IdentitiesVisible)
                    .Select(z => z.Zone.ZoneId).ToHashSet(StringComparer.Ordinal);
                foreach (var change in changes)
                    if (visibleZones.Contains(change.From.ZoneId))
                        origins.Items.Add(Object("itemId", NormalizedValue.CreateString(change.ItemId),
                            "fromZoneId", NormalizedValue.CreateString(change.From.ZoneId)));
            }
            var result = payload.Clone();
            result.Properties.Add(new NormalizedValueEntry { Name = "movedItemOrigins", Value = origins });
            result.Properties.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            return result;
        }
    }
}
