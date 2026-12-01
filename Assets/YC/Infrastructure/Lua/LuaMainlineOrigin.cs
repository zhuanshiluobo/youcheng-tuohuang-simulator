using System;
using System.Collections.Generic;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Rules;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Infrastructure.Lua
{
    internal static partial class LuaQuerySnapshotBuilder
    {
        internal static LuaSnapshotValue MainlineOrigin(GameState state, EffectRegistry registry, string sourceId, string ownerId, int viewer)
        {
            var runtime = state.EffectRuntime;
            EffectNodeRuntimeState Find(string id) => string.IsNullOrEmpty(id) ? null :
                runtime.EffectNodes.FindLast(n => n.EffectId == id);
            var node = Find(sourceId) ?? Find(ownerId);
            if (node == null) return LuaSnapshotValue.Null;
            EffectNodeRuntimeState child = null;
            AbilityActionInvocation action = null;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (node != null && visited.Add(node.EffectId))
            {
                if (node.EffectTypeId == RoundExecutionService.MainlineEffectTypeId)
                {
                    var main = runtime.MainNodes.FindLast(m => m.ExecutionEffectId == node.EffectId);
                    if (main == null) break;
                    var first = child ?? node;
                    var details = new List<LuaSnapshotEntry> {
                        E("mainNodeId", S(main.NodeId)), E("mainNodeTypeId", S(main.NodeTypeId)),
                        E("effectId", S(first.EffectId)), E("effectTypeId", S(first.EffectTypeId))
                    };
                    var (category, actionType) = child == null ? ("mainline", main.NodeTypeId) : ("effect", first.EffectTypeId);
                    if (child != null && main.NodeTypeId == RoundMainlineNodeTypeIds.PlayerActionWindow)
                        (category, actionType) = DescribeAction(state, registry, first, action, viewer, details);
                    details.Add(E("category", S(category)));
                    details.Add(E("actionType", S(actionType)));
                    return LuaSnapshotValue.Object(details);
                }
                if (node.EffectTypeId == AbilityActionExecutor.TypeId || node.EffectTypeId == AbilityActionExecutor.DirectTypeId)
                    action = runtime.AbilityActionInvocations.FindLast(i => i.OwnerEffectId == node.EffectId);
                child = node;
                if (!string.IsNullOrEmpty(node.ParentEffectId))
                {
                    node = Find(node.ParentEffectId);
                    continue;
                }
                // 延后响应有独立效果根，原事件保留了产生它的实际节点。
                var response = runtime.DeferredResponses.FindLast(r => r.ResponseRootEffectId == node.EffectId);
                if (response == null) break;
                var trigger = runtime.RuleEvents.FindLast(e => e.EventId == response.SourceEventId);
                node = Find(trigger?.SourceEffectId) ?? Find(trigger?.OwnerNodeId);
                child = null;
                action = null;
            }
            return LuaSnapshotValue.Null;
        }

        private static (string category, string actionType) DescribeAction(GameState state, EffectRegistry registry, EffectNodeRuntimeState first,
            AbilityActionInvocation action, int viewer, List<LuaSnapshotEntry> details)
        {
            var args = first.NormalizedArguments;
            var prepared = first.Payment?.Preparation;
            if (prepared != null)
            {
                if (prepared.ActionKind == "city_move") return ("main_action", MainActionBudgetService.MoveCity);
                if (prepared.ActionKind == "build") return ("main_action", MainActionBudgetService.Build);
            }
            switch (first.EffectTypeId)
            {
                case MainActionEffectExecutor.TypeId: return ("main_action", MainActionBudgetService.Deploy);
                case InfluenceDispatchActionEffectExecutor.TypeId: return ("main_action", MainActionBudgetService.Dispatch);
                case FacilityEntryEffectTypeIds.Build when Value(args, "consumeMainAction")?.BooleanValue != false:
                    return ("main_action", MainActionBudgetService.Build);
                case ExplorationEffectTypeIds.Explore when Flag(args, "consumeMainAction"):
                    return ("main_action", MainActionBudgetService.Explore);
                case CityMoveEffectTypeIds.Move when Flag(args, "consumeMainAction"):
                    return ("main_action", MainActionBudgetService.MoveCity);
                case CityStyleSpecialActionEffectTypeIds.Activate:
                    details.Add(E("actionId", S(Text(args, "specialActionId"))));
                    return ("main_action", MainActionBudgetService.Special);
                case OrdinarySpecialActionChoice.TypeId:
                    if (action != null && viewer == first.PlayerId) details.Add(E("actionId", S(action.ActionId)));
                    return ("main_action", MainActionBudgetService.Special);
                case CityStyleDeclarationEffectExecutor.TypeId:
                    details.Add(E("cityStyleId", S(Text(args, "cityStyleId"))));
                    return ("quick_action", "declare_city_style");
                case CharacterLifecycleService.QuickActionTypeId:
                case CharacterAbilityEffectExecutor.ActivationEffectTypeId:
                case CharacterAbilityEffectExecutor.SequenceEffectTypeId:
                    var card = Value(args, "cardInstanceId");
                    if (viewer == first.PlayerId && card != null)
                        details.Add(E("cardInstanceId", S(card.Kind == NormalizedValueKind.StableReference ? card.ReferenceId : card.StringValue)));
                    return ("quick_action", "use_character_card");
                case ContentLifecycleEffectExecutor.AwardActivateTypeId: return ("quick_action", "activate_award");
                case AbilityActionExecutor.TypeId:
                case AbilityActionExecutor.DirectTypeId:
                    if (action?.SourceRef == null) break;
                    var source = action.SourceRef;
                    var ability = state.ContentDefinitions?.AbilitySources?.Find(s => s.AbilityId == source.AbilityId && s.DefinitionId == source.DefinitionId)
                        ?? registry.FindAbilitySourceDeclaration(source.AbilityId, source.DefinitionId);
                    var declaration = ability?.Actions.Find(a => a.ActionId == action.ActionId);
                    if (viewer == first.PlayerId) details.Add(E("actionId", S(action.ActionId)));
                    if (declaration?.EntryKind == "special") return ("main_action", MainActionBudgetService.Special);
                    if (declaration?.EntryKind != "quick") break;
                    if (state.ContentDefinitions?.Awards.Exists(a => a.DefinitionId == source.DefinitionId && a.Lifecycle == "held_quick_action") == true)
                        return ("quick_action", "activate_award");
                    if (declaration.BodyHandlerRef != "host.character.use") return ("quick_action", "ability_action");
                    if (viewer == first.PlayerId) details.Add(E("cardInstanceId", S(action.SourceRef.ItemId)));
                    return ("quick_action", "use_character_card");
            }
            return ("effect", first.EffectTypeId);
        }
    }
}
