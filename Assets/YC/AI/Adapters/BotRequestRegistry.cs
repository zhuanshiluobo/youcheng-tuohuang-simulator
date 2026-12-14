using System;
using System.Collections.Generic;

namespace YC.AI.Adapters
{
    public sealed class BotRequestContractEntry
    {
        public string InteractionTypeId = string.Empty;
        public string ExpectedAnswerSchema = string.Empty;
        public string VisibilityPolicy = "owner";
        public string Category = string.Empty;
        public bool SupportsDecline;
        public bool IsMandatoryByDefault = true;
    }

    /// <summary>
    /// P0 规则与接口清点矩阵：登记全部正式请求类型、公开边界、AnswerSchema 与可见性合同。
    /// 未登记或未实现的非可放弃请求将在交互枚举阶段直接显式抛出异常。
    /// </summary>
    public static class BotRequestRegistry
    {
        private static readonly Dictionary<string, BotRequestContractEntry> Entries = BuildRegistry();

        public static IReadOnlyDictionary<string, BotRequestContractEntry> All => Entries;

        public static bool TryGet(string interactionTypeId, out BotRequestContractEntry entry)
        {
            if (string.IsNullOrEmpty(interactionTypeId))
            {
                entry = null;
                return false;
            }
            return Entries.TryGetValue(interactionTypeId, out entry);
        }

        private static Dictionary<string, BotRequestContractEntry> BuildRegistry()
        {
            var map = new Dictionary<string, BotRequestContractEntry>(StringComparer.Ordinal);
            void Add(string kind, string schema, string visibility, string category, bool decline = false, bool mandatory = true)
            {
                map[kind] = new BotRequestContractEntry
                {
                    InteractionTypeId = kind,
                    ExpectedAnswerSchema = schema,
                    VisibilityPolicy = visibility,
                    Category = category,
                    SupportsDecline = decline,
                    IsMandatoryByDefault = mandatory
                };
            }

            // 开局与准备阶段
            Add("setup.enterprise.preview", "candidate_id", "owner", "setup.entrepreneur");
            Add("setup.entrepreneur.choose", "candidate_id", "owner", "setup.entrepreneur");
            Add("setup.enterprise.choose", "candidate_ids", "owner", "setup.enterprise");
            Add("entrance.location", "candidate_id", "public", "entrance");
            Add("setup.basic_character.discard", "candidate_ids", "owner", "entrance");
            Add("setup.basic_character.keep", "candidate_ids", "owner", "entrance");
            Add("setup.influence.optional", "candidate_id", "owner", "entrance", decline: true);
            Add("round.supply.retire", "candidate_id", "owner", "round.prepare");
            Add("round.entrepreneur.choose", "candidate_id", "owner", "round.prepare");

            // 事件牌与选路
            Add("event_card.option", "candidate_id", "public", "event");
            Add("event_card.influence_targets", "candidate_ids", "public", "event");
            Add("route_resource.selection", "candidate_ids", "owner", "route_selection", decline: true);

            // 角色盖放、使用与干员特派
            Add("character.cover.card", "candidate_id", "owner", "character.cover");
            Add("character.use.mode", "candidate_id", "owner", "character.use");
            Add("character.use.order", "candidate_id", "owner", "character.use");
            Add("character.use.second_mode", "candidate_id", "owner", "character.use", decline: true);
            Add("character.ability.resource", "candidate_id", "owner", "character.ability");
            Add("character.ability.choice", "candidate_id", "owner", "character.ability");
            Add("character.ability.target", "candidate_id", "owner", "character.ability");
            Add("character.cleanup.settlement", "boolean_accept", "owner", "cleanup", decline: true, mandatory: false);
            Add("operator.dispatch.choose", "candidate_id", "owner", "character.dispatch", decline: true);
            Add("operator.dispatch.return", "candidate_id", "owner", "character.dispatch");
            Add("operator.replace.choose", "candidate_id", "owner", "character.dispatch", decline: true);
            Add("operator.replace.hand", "candidate_id", "owner", "character.dispatch");
            Add("character.card.destination", "candidate_id", "owner", "character.destination");

            // 建设与设施
            Add("facility.build.normal", "candidate_id", "owner", "facility.build");
            Add("facility.build.placement", "candidate_id", "owner", "facility.build");
            Add("facility.entry.choice", "candidate_id", "owner", "facility.entry");
            Add("facility.panel.select", "candidate_id", "owner", "facility.panel");

            // 企业升级、特效与科室
            Add("enterprise.department", "candidate_id", "owner", "enterprise.department");
            Add("setup.department.choose", "candidate_id", "owner", "setup.enterprise");
            Add("enterprise.upgrade", "candidate_id", "owner", "enterprise.upgrade");
            Add("round.enterprise.upgrade", "candidate_id", "owner", "enterprise.upgrade");
            Add("enterprise.special", "candidate_id", "owner", "enterprise.special");
            Add("enterprise.special.group", "candidate_id", "owner", "enterprise.special");
            Add("enterprise.special.order", "candidate_ids", "owner", "enterprise.special");

            // 支付、资源分配与通用选择
            Add("effect.resource.payment_choice", "candidate_id", "owner", "payment", decline: true);
            Add("effect.resource.payment_confirmation", "boolean_accept", "owner", "payment", decline: true);
            Add("effect.resource.payment_substitution_allocation", "bounded_resource_allocation", "owner", "payment", decline: true);
            Add("effect.effects.allocate", "allocation_sequence_v1", "owner", "effect.allocate");
            Add("effect.quantity.choose", "bounded_amount", "owner", "effect.quantity");
            Add("effect.choice.execute", "candidate_id", "owner", "effect.choice");
            Add("effect.main_action.select_entry", "candidate_id", "owner", "main_action", decline: true);
            Add("character.card.mode", "candidate_id", "owner", "effect.choice", decline: true);
            Add("lua.choice", "candidate_id", "owner", "effect.choice");
            Add("effect.condition.confirm", "boolean_accept", "owner", "effect.condition", decline: true);

            // 影响力与移城
            Add("effect.influence.place.target", "candidate_id", "owner", "influence");
            Add("effect.influence.move.source", "candidate_id", "owner", "influence");
            Add("effect.influence.move.target", "candidate_id", "owner", "influence");
            Add("effect.influence.remove.target", "candidate_id", "owner", "influence");
            Add("effect.influence.replace.target", "candidate_id", "owner", "influence");
            Add("effect.map.location.target", "candidate_id", "owner", "map.location");
            Add("effect.city.move.target", "candidate_id", "owner", "city.move");
            Add("effect.route.choose", "candidate_id", "owner", "route");
            Add("reward.choose", "candidate_id", "owner", "reward");

            return map;
        }
    }
}
