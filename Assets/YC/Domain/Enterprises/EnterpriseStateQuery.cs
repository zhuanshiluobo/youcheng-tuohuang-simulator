using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.Domain.Items;
using YC.Domain.State;

namespace YC.Domain.Enterprises
{
    public sealed class EnterpriseStateQuery
    {
        public const string ActiveDepartmentRelation = "enterprise.active_department";
        public const int MissingCooperationLevel = -1;
        private readonly EnterpriseDefinitions definitions;
        public EnterpriseStateQuery(EnterpriseDefinitions definitions = null) { this.definitions = definitions ?? new EnterpriseDefinitions(); }

        public int GetLevel(GameState state, int playerId, string enterpriseItemId)
        {
            var marker = GetCooperationMarker(state, playerId, enterpriseItemId);
            if (marker == null) return MissingCooperationLevel;
            if (!marker.SlotId.StartsWith("level_", StringComparison.Ordinal) || !int.TryParse(marker.SlotId.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out var level) ||
                level < 0 || level > 5 || marker.SlotId != "level_" + level) throw new InvalidOperationException("enterprise_level_slot_invalid");
            return level;
        }
        internal bool CanUpgrade(GameState state, int playerId, string enterpriseItemId)
        {
            int level = GetLevel(state, playerId, enterpriseItemId);
            return level != MissingCooperationLevel && level < 5;
        }
        internal ItemInstanceState GetCooperationMarker(GameState state, int playerId, string enterpriseItemId)
        {
            if (state?.FindPlayer(playerId) == null) throw new InvalidOperationException("invalid_player");
            var enterprise = state.ItemZones.Items.SingleOrDefault(item => item.ItemId == enterpriseItemId);
            if (enterprise == null || enterprise.TypeId != "core.board_card" || state.ItemZones.Zones.SingleOrDefault(zone => zone.ZoneId == enterprise.ZoneId)?.TemplateId != "core.zone.enterprise_display")
                throw new InvalidOperationException("enterprise_not_active");
            var tracks = state.ItemZones.Zones.Where(zone => zone.ParentKind == ZoneParentKind.Item && zone.ParentId == enterpriseItemId &&
                zone.TemplateId == "core.zone.board_marker_track" && zone.LocalZoneId == "cooperation_" + playerId && zone.OwnerPlayerId == playerId).ToList();
            if (tracks.Count != 1) throw new InvalidOperationException("enterprise_cooperation_track_missing");
            var markers = state.ItemZones.Items.Where(item => item.ZoneId == tracks[0].ZoneId).ToList();
            if (markers.Count == 0) return null;
            if (markers.Count != 1 || markers[0].OwnerSubject.Kind != ItemSubjectKind.Player || markers[0].OwnerSubject.PlayerId != playerId || markers[0].TypeId != "core.player_marker")
                throw new InvalidOperationException("enterprise_cooperation_marker_invalid");
            return markers[0];
        }

        public IReadOnlyList<EnterpriseSpecialCandidate> GetSpecialCandidates(GameState state, int executingPlayerId, int unlockedByPlayerId, int levelDelta, IReadOnlyList<string> enterpriseItemIds)
        {
            if (state?.FindPlayer(executingPlayerId) == null || state.FindPlayer(unlockedByPlayerId) == null) throw new InvalidOperationException("invalid_player");
            if (levelDelta < 0) throw new InvalidOperationException("enterprise_candidate_delta_invalid");
            var result = new List<EnterpriseSpecialCandidate>();
            // 入口已解析并验证本次完整活动集合。同步循环内没有写入/回调，
            // 无需为每家企业重新扫描所有物品与区域；仍逐个核验实例唯一性和定义。
            foreach (string enterpriseItemId in GetEnterpriseItemIds(state, enterpriseItemIds))
            {
                var item = state.ItemZones.Items.SingleOrDefault(value => value.ItemId == enterpriseItemId);
                var definition = definitions.FindEnterprise(item?.DefinitionId);
                if (definition == null) throw new InvalidOperationException("enterprise_definition_missing");
                int currentLevel = GetLevel(state, unlockedByPlayerId, enterpriseItemId);
                if (currentLevel == MissingCooperationLevel) continue;
                int effectiveLevelCeiling = (int)Math.Min(5L, (long)currentLevel + levelDelta);
                foreach (var level in definition.Levels.Where(level => level.Kind == "special" && level.Level <= effectiveLevelCeiling).OrderBy(level => level.Level))
                    result.Add(new EnterpriseSpecialCandidate { CandidateId = StableIdFactory.Create("candidate", enterpriseItemId, level.AbilityId), EnterpriseItemId = enterpriseItemId,
                        SpecialId = level.AbilityId, CurrentLevel = currentLevel, EffectiveLevelCeiling = effectiveLevelCeiling, DisplayNameKey = level.AbilityId });
            }
            return result.OrderBy(candidate => candidate.CandidateId, StringComparer.Ordinal).ToList().AsReadOnly();
        }

        public IReadOnlyList<string> GetEnterpriseItemIds(GameState state, IReadOnlyList<string> requested = null)
        {
            // 只缓存本次同步遍历中已经查询过的区域，保留原Find的首匹配及异常语义。
            var templates = new Dictionary<string,string>(StringComparer.Ordinal);
            string Template(string zoneId)
            {
                if (zoneId == null) return state.ItemZones.Zones.Find(zone => zone.ZoneId == zoneId)?.TemplateId;
                if (!templates.TryGetValue(zoneId,out string value))
                {
                    value=state.ItemZones.Zones.Find(zone => zone.ZoneId == zoneId)?.TemplateId;
                    templates.Add(zoneId,value);
                }
                return value;
            }
            if (state.ItemZones.Items.Any(item => Template(item.ZoneId) == "core.zone.enterprise_display" &&
                state.ItemZones.Zones.Any(zone => zone.ParentKind == ZoneParentKind.Item && zone.ParentId == item.ItemId && zone.LocalZoneId.StartsWith("cooperation_", StringComparison.Ordinal)) &&
                !definitions.HasEnterprise(item.DefinitionId))) throw new InvalidOperationException("enterprise_definition_missing");
            var ids = state.ItemZones.Items.Where(item => definitions.HasEnterprise(item.DefinitionId) && Template(item.ZoneId) == "core.zone.enterprise_display")
                .Select(item => item.ItemId).OrderBy(id => id, StringComparer.Ordinal).ToList();
            if (requested == null) return ids.AsReadOnly();
            if (requested.Distinct(StringComparer.Ordinal).Count() != requested.Count || requested.Any(id => !ids.Contains(id))) throw new InvalidOperationException("enterprise_not_active");
            return ids.Where(requested.Contains).ToList().AsReadOnly();
        }
        internal EnterpriseDefinition RequireDefinition(GameState state, string enterpriseItemId)
        {
            var item = state.ItemZones.Items.SingleOrDefault(value => value.ItemId == enterpriseItemId);
            var definition = definitions.FindEnterprise(item?.DefinitionId);
            if (definition == null || !GetEnterpriseItemIds(state).Contains(enterpriseItemId)) throw new InvalidOperationException("enterprise_definition_missing");
            return definition;
        }
        public const string DepartmentSlotTemplate = "core.zone.active_department";

        internal static ZoneInstanceState DepartmentSlot(GameState state, string enterpriseId) =>
            state.ItemZones.Zones.Find(z => z.ParentId == enterpriseId && z.TemplateId == DepartmentSlotTemplate && z.LocalZoneId == "active_department");

        public string GetActiveDepartmentItemId(GameState state, string enterpriseItemId)
        {
            var slot = DepartmentSlot(state, enterpriseItemId);
            if (slot != null)
                return state.ItemZones.Items.Find(i => i.ZoneId == slot.ZoneId)?.ItemId ?? "";
            // 旧存档尚无科室槽，首次切换时迁入实体区域。
            string old = state.ItemZones.Relations.Find(r => r.RelationTypeId == ActiveDepartmentRelation && r.SourceItemId == enterpriseItemId)?.TargetItemId;
            var item = state.ItemZones.Items.Find(i => i.ItemId == old);
            return item != null && state.ItemZones.Zones.Any(z => z.ZoneId == item.ZoneId && z.TemplateId == "core.zone.department_display") ? old : "";
        }

        internal static string EnsureCooperationTrack(GameState state, string id, int player)
        {
            var track = state.ItemZones.Zones.Find(z => z.ParentId == id && z.TemplateId == "core.zone.board_marker_track" && z.LocalZoneId == "cooperation_" + player);
            if (track != null) return track.ZoneId;
            var declaration = new CardZoneDefinition { LocalZoneId = "cooperation_" + player, ZoneTemplateId = "core.zone.board_marker_track",
                AcceptedItemKinds = new List<ItemPhysicalKind> { ItemPhysicalKind.Cube }, AcceptedTypeIds = new List<string> { "core.player_marker" }, CapacityPolicy = "unbounded",
                OrderingKind = ZoneOrderingKind.Track, VisibilityPolicyId = ItemZoneVisibility.Public, EntryPolicyId = "core.explicit_transfer",
                ExitPolicyId = "core.explicit_transfer", CarrierExitPolicyId = "core.preserve_contents" };
            if (!new ItemZoneStateFactory().TryCreateCardZone(state, id, declaration, out string zone, out string reason)) throw new InvalidOperationException(reason);
            return zone;
        }

        internal static ZoneInstanceState EnsureDepartmentSlot(GameState state, string enterpriseId)
        {
            var slot = DepartmentSlot(state, enterpriseId);
            if (slot == null)
            {
                var declaration = new CardZoneDefinition { LocalZoneId = "active_department", ZoneTemplateId = DepartmentSlotTemplate,
                    AcceptedItemKinds = new List<ItemPhysicalKind> { ItemPhysicalKind.Card }, AcceptedTypeIds = new List<string> { "core.board_card" },
                    CapacityPolicy = "bounded", Capacity = 1, OrderingKind = ZoneOrderingKind.Unordered,
                    EntryPolicyId = "core.explicit_transfer", ExitPolicyId = "core.explicit_transfer",
                    VisibilityPolicyId = ItemZoneVisibility.Public, CarrierExitPolicyId = "core.preserve_contents" };
                if (!new ItemZoneStateFactory().TryCreateCardZone(state, enterpriseId, declaration, out _, out var reason))
                    throw new InvalidOperationException(reason);
                slot = DepartmentSlot(state, enterpriseId);
            }
            return slot;
        }

        internal static void InstallDepartment(GameState state, string enterpriseId, string selected)
        {
            var slot = EnsureDepartmentSlot(state, enterpriseId);
            var previous = state.ItemZones.Items.Find(i => i.ZoneId == slot.ZoneId);
            if (previous != null) ItemZoneStateMigrator.SetPosition(state, previous, state.ItemZones.Zones.Single(z => z.LocalZoneId == "departments").ZoneId);
            ItemZoneStateMigrator.SetPosition(state, state.ItemZones.Items.Single(i => i.ItemId == selected), slot.ZoneId);
            state.ItemZones.Relations.RemoveAll(r => r.RelationTypeId == ActiveDepartmentRelation && r.SourceItemId == enterpriseId);
        }
        public IReadOnlyList<string> GetDepartmentCandidates(GameState state, string enterpriseItemId)
        {
            var definition = RequireDefinition(state, enterpriseItemId);
            if (definition.DepartmentRewardPolicy != "active_department") throw new InvalidOperationException("enterprise_department_policy_missing");
            string active = GetActiveDepartmentItemId(state, enterpriseItemId);
            return state.ItemZones.Items.Where(item => item.ItemId != active && definitions.FindDepartment(item.DefinitionId)?.EnterpriseRuntimeId == definition.RuntimeId &&
                state.ItemZones.Zones.Find(zone => zone.ZoneId == item.ZoneId)?.TemplateId == "core.zone.department_display").Select(item => item.ItemId).OrderBy(id => id, StringComparer.Ordinal).ToList().AsReadOnly();
        }
        internal string GetRewardAbilityId(GameState state, string enterpriseItemId, int level, out string departmentItemId)
        {
            departmentItemId = "";
            var definition = RequireDefinition(state, enterpriseItemId);
            var entry = definition.Levels.Single(value => value.Level == level);
            if (entry.Kind == "reward") return entry.AbilityId;
            if (entry.Kind != "department_reward") return "";
            string activeDepartmentItemId = GetActiveDepartmentItemId(state, enterpriseItemId);
            departmentItemId = activeDepartmentItemId;
            return definitions.FindDepartment(state.ItemZones.Items.Find(item => item.ItemId == activeDepartmentItemId)?.DefinitionId)?.Rewards.Find(value => value.Level == level)?.AbilityId ?? "";
        }
    }
}
