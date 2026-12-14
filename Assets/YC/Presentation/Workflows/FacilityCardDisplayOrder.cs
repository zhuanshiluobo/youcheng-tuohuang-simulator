using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.Application.Gameplay;
using YC.Domain.Facilities;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Presentation.Workflows
{
    /// <summary>只排序可见显示副本；不改变实体、牌堆或请求的权威顺序。</summary>
    public sealed class FacilityCardDisplayOrder
    {
        private const string SupplySlotPrefix = "facility_supply_";
        private readonly Dictionary<string, (int Rank, FacilityCardDefinition Definition)> definitions =
            new Dictionary<string, (int, FacilityCardDefinition)>(StringComparer.Ordinal);
        private readonly Dictionary<string, ZoneInstanceState> zones =
            new Dictionary<string, ZoneInstanceState>(StringComparer.Ordinal);
        private readonly Dictionary<string, ItemInstanceState> items =
            new Dictionary<string, ItemInstanceState>(StringComparer.Ordinal);
        private readonly Dictionary<string, ZoneOrderState> orders =
            new Dictionary<string, ZoneOrderState>(StringComparer.Ordinal);
        private readonly IReadOnlyList<string> legacySupply;

        public FacilityCardDisplayOrder(GameState state, ItemZoneStateView visibleItems = null)
        {
            var facilityList = state?.ContentDefinitions?.Facilities != null && state.ContentDefinitions.Facilities.Count > 0
                ? (IEnumerable<FacilityCardDefinition>)state.ContentDefinitions.Facilities
                : FacilityCardDatabase.IsInitialized ? FacilityCardDatabase.All : Array.Empty<FacilityCardDefinition>();
            var rank = 0;
            foreach (var definition in facilityList)
            {
                if (definition != null && !string.IsNullOrEmpty(definition.FacilityId) && !definitions.ContainsKey(definition.FacilityId))
                    definitions.Add(definition.FacilityId, (rank++, definition));
            }

            if (visibleItems != null)
            {
                if (visibleItems.Zones != null)
                    foreach (var projected in visibleItems.Zones)
                        if (projected?.Zone != null && !string.IsNullOrEmpty(projected.Zone.ZoneId) && !zones.ContainsKey(projected.Zone.ZoneId))
                            zones.Add(projected.Zone.ZoneId, projected.Zone);
                if (visibleItems.Items != null)
                    foreach (var item in visibleItems.Items)
                        if (item != null && !string.IsNullOrEmpty(item.ItemId) && !items.ContainsKey(item.ItemId))
                            items.Add(item.ItemId, item);
                if (visibleItems.Orders != null)
                    foreach (var order in visibleItems.Orders)
                        if (order != null && !string.IsNullOrEmpty(order.ZoneId) && !orders.ContainsKey(order.ZoneId))
                            orders.Add(order.ZoneId, order);
            }
            else if (state?.ItemZones != null)
            {
                if (state.ItemZones.Zones != null)
                    foreach (var zone in state.ItemZones.Zones)
                        if (zone != null && !string.IsNullOrEmpty(zone.ZoneId) && !zones.ContainsKey(zone.ZoneId))
                            zones.Add(zone.ZoneId, zone);
                if (state.ItemZones.Items != null)
                    foreach (var item in state.ItemZones.Items)
                        if (item != null && !string.IsNullOrEmpty(item.ItemId) && !items.ContainsKey(item.ItemId))
                            items.Add(item.ItemId, item);
                if (state.ItemZones.Orders != null)
                    foreach (var order in state.ItemZones.Orders)
                        if (order != null && !string.IsNullOrEmpty(order.ZoneId) && !orders.ContainsKey(order.ZoneId))
                            orders.Add(order.ZoneId, order);
            }

            legacySupply = zones.Count == 0 ? state?.Decks?.FacilitySupply : null;
        }

        public bool IsKnownFacilityDefinition(string definitionId) =>
            !string.IsNullOrEmpty(definitionId) && definitions.ContainsKey(definitionId);

        public List<T> Sort<T>(
            IEnumerable<T> source,
            Func<T, string> itemId,
            Func<T, string> definitionId,
            Func<T, string> sourceZoneId = null)
        {
            return source
                .Select(value => new
                {
                    Value = value,
                    Key = BuildKey(
                        itemId(value) ?? string.Empty,
                        definitionId(value) ?? string.Empty,
                        sourceZoneId == null ? string.Empty : sourceZoneId(value) ?? string.Empty)
                })
                .OrderBy(entry => entry.Key)
                .Select(entry => entry.Value)
                .ToList();
        }

        public static IReadOnlyList<BuildFacilityOptionQueryResult> SortOptions(
            GameState state,
            ItemZoneStateView visibleItems,
            IReadOnlyList<BuildFacilityOptionQueryResult> options)
        {
            if (options == null) return Array.Empty<BuildFacilityOptionQueryResult>();
            if (options.Count < 2) return options;
            var order = new FacilityCardDisplayOrder(state, visibleItems);
            return order.Sort(
                options,
                option => option?.FacilityId ?? string.Empty,
                option => option == null ? string.Empty : string.IsNullOrEmpty(option.DefinitionId) ? option.FacilityId : option.DefinitionId,
                option => option?.SourceZoneId ?? string.Empty);
        }

        public static IReadOnlyList<ItemInstanceState> SortItems(
            GameState state,
            ItemZoneStateView visibleItems,
            IReadOnlyList<ItemInstanceState> candidates)
        {
            if (candidates == null) return Array.Empty<ItemInstanceState>();
            if (candidates.Count < 2) return candidates;
            var order = new FacilityCardDisplayOrder(state, visibleItems);
            if (candidates.Any(item => item == null || !order.IsKnownFacilityDefinition(item.DefinitionId)))
                return candidates;
            return order.Sort(candidates, item => item.ItemId, item => item.DefinitionId, item => item.ZoneId);
        }

        public static InteractionRequestProjection ForDisplay(
            GameState state,
            ItemZoneStateView visibleItems,
            InteractionRequestProjection request,
            Func<string, string> resolveDefinition)
        {
            if (request == null || !request.VisibleToViewer || request.CandidateIds == null || request.CandidateIds.Count < 2)
                return request;
            if (IsExecutionChoice(request)) return request;

            var order = new FacilityCardDisplayOrder(state, visibleItems);
            var resolvedDefinitions = new Dictionary<string, string>(request.CandidateIds.Count, StringComparer.Ordinal);
            foreach (var id in request.CandidateIds)
            {
                if (string.IsNullOrEmpty(id)) return request;
                var definitionId = resolveDefinition == null ? string.Empty : resolveDefinition(id) ?? string.Empty;
                if (string.IsNullOrEmpty(definitionId) && order.items.TryGetValue(id, out var item))
                    definitionId = item.DefinitionId ?? string.Empty;
                if (string.IsNullOrEmpty(definitionId))
                    definitionId = GameContentDefinitions.ResolveDefinitionId(state, id) ?? string.Empty;
                if (!order.IsKnownFacilityDefinition(definitionId)) return request;
                if (!resolvedDefinitions.ContainsKey(id)) resolvedDefinitions.Add(id, definitionId);
            }

            var sortedIds = order.Sort(request.CandidateIds, id => id, id => resolvedDefinitions[id]);
            if (sortedIds.SequenceEqual(request.CandidateIds, StringComparer.Ordinal)) return request;

            var display = GameStateCloneService.DeepClone(request);
            display.CandidateIds = sortedIds;
            ReorderParallelPromptArray(display, "candidateDefinitionIds", request.CandidateIds, sortedIds);
            ReorderParallelPromptArray(display, "candidateFaceIds", request.CandidateIds, sortedIds);
            return display;
        }

        private static bool IsExecutionChoice(InteractionRequestProjection request) =>
            request.AnswerSchema == "candidate_id" && request.MinSelections == 1 && request.MaxSelections == 1 &&
            (request.InteractionTypeId == "effect.choice.execute" ||
             request.PromptParameters?.Properties.Find(value => value.Name == "choiceIntent")?.Value?.StringValue == "choice_execute");

        private static void ReorderParallelPromptArray(
            InteractionRequestProjection display,
            string propertyName,
            IReadOnlyList<string> originalIds,
            IReadOnlyList<string> sortedIds)
        {
            var array = display.PromptParameters?.Properties.Find(value => value.Name == propertyName)?.Value;
            if (array?.Kind != NormalizedValueKind.Array || array.Items.Count != originalIds.Count) return;
            var originalValues = array.Items.ToArray();
            var indexById = new Dictionary<string, int>(originalIds.Count, StringComparer.Ordinal);
            for (var i = 0; i < originalIds.Count; i++)
                if (!indexById.ContainsKey(originalIds[i])) indexById.Add(originalIds[i], i);
            array.Items = sortedIds.Select(id => originalValues[indexById[id]]).ToList();
        }

        private SortKey BuildKey(string itemId, string definitionId, string explicitSourceZoneId)
        {
            items.TryGetValue(itemId, out var item);
            var resolvedDefinitionId = !string.IsNullOrEmpty(definitionId) ? definitionId : item?.DefinitionId ?? string.Empty;
            var zoneId = !string.IsNullOrEmpty(explicitSourceZoneId) ? explicitSourceZoneId : item?.ZoneId ?? string.Empty;
            ZoneInstanceState zone = null;
            if (!string.IsNullOrEmpty(zoneId)) zones.TryGetValue(zoneId, out zone);

            var hasDefinition = definitions.TryGetValue(resolvedDefinitionId, out var entry);
            var colorRank = ColorRank(hasDefinition ? entry.Definition?.Color : null);
            var definitionRank = hasDefinition ? entry.Rank : int.MaxValue;

            if (zone != null && zone.TemplateId == FacilityLayerQuery.SupplyTemplate)
            {
                var slotIndex = ParseSupplySlotIndex(zone.LocalZoneId);
                var layerIndex = ResolveZoneLayerIndex(zone.ZoneId, itemId);
                return new SortKey(0, slotIndex, layerIndex, string.Empty, colorRank, definitionRank, resolvedDefinitionId, itemId);
            }

            if (zone == null && legacySupply != null)
            {
                for (var i = 0; i < legacySupply.Count; i++)
                {
                    if (string.Equals(legacySupply[i], itemId, StringComparison.Ordinal))
                        return new SortKey(0, i, 0, string.Empty, colorRank, definitionRank, resolvedDefinitionId, itemId);
                }
            }

            // 非供应区可选牌统一排在供应区后面，并按来源类型与来源载体稳定分组。
            var (sourceSubGroup, secondaryOrder, groupKey) = ResolveNonSupplySourceKey(zone, zoneId);
            return new SortKey(1, sourceSubGroup, secondaryOrder, groupKey, colorRank, definitionRank, resolvedDefinitionId, itemId);
        }

        private (int SubGroup, int SecondaryOrder, string GroupKey) ResolveNonSupplySourceKey(
            ZoneInstanceState zone,
            string fallbackZoneId)
        {
            if (zone == null)
                return (4, 0, fallbackZoneId ?? string.Empty);

            if (zone.TemplateId == "core.zone.card_facility_storage")
            {
                var carrierGroup = 2;
                var carrierDefinition = string.Empty;
                if (zone.ParentKind == ZoneParentKind.Item && !string.IsNullOrEmpty(zone.ParentId) &&
                    items.TryGetValue(zone.ParentId, out var carrier))
                {
                    carrierDefinition = carrier.DefinitionId ?? string.Empty;
                    if (!string.IsNullOrEmpty(carrier.ZoneId) && zones.TryGetValue(carrier.ZoneId, out var carrierZone))
                    {
                        if (carrierZone.TemplateId == "core.zone.character_persistent") carrierGroup = 0;
                        else if (carrierZone.TemplateId == "core.zone.entrepreneur_active") carrierGroup = 1;
                    }
                }

                var groupKey = string.Join("\0", carrierDefinition, zone.ParentId ?? string.Empty, zone.LocalZoneId ?? string.Empty, zone.ZoneId ?? string.Empty);
                return (0, carrierGroup, groupKey);
            }

            if (zone.TemplateId == "core.zone.player_supply")
                return (1, zone.OwnerPlayerId, (zone.LocalZoneId ?? string.Empty) + "\0" + (zone.ZoneId ?? string.Empty));

            if (zone.LocalZoneId == "facility_deck" || zone.TemplateId == "core.zone.card_deck")
                return (2, 0, zone.LocalZoneId ?? string.Empty);

            if (zone.TemplateId == "core.zone.box_reserve")
                return (3, 0, zone.LocalZoneId ?? string.Empty);

            return (4, 0, string.Join("\0", zone.TemplateId ?? string.Empty, zone.LocalZoneId ?? string.Empty, zone.ZoneId ?? string.Empty));
        }

        private static int ParseSupplySlotIndex(string localZoneId)
        {
            if (string.IsNullOrEmpty(localZoneId) || !localZoneId.StartsWith(SupplySlotPrefix, StringComparison.Ordinal))
                return int.MaxValue;
            return int.TryParse(localZoneId.Substring(SupplySlotPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var slotIndex)
                ? slotIndex
                : int.MaxValue;
        }

        private int ResolveZoneLayerIndex(string zoneId, string itemId)
        {
            if (string.IsNullOrEmpty(zoneId) || !orders.TryGetValue(zoneId, out var order) || order?.ItemIds == null)
                return int.MaxValue;
            var index = order.ItemIds.IndexOf(itemId);
            return index >= 0 ? index : int.MaxValue;
        }

        private static int ColorRank(string color)
        {
            switch (color)
            {
                case "red": return 0;
                case "yellow": return 1;
                case "blue": return 2;
                case "rainbow": return 3;
                default: return 4;
            }
        }

        private readonly struct SortKey : IComparable<SortKey>
        {
            private readonly int bucket;
            private readonly int primaryOrder;
            private readonly int secondaryOrder;
            private readonly string groupKey;
            private readonly int colorRank;
            private readonly int definitionRank;
            private readonly string definitionId;
            private readonly string itemId;

            public SortKey(
                int bucket,
                int primaryOrder,
                int secondaryOrder,
                string groupKey,
                int colorRank,
                int definitionRank,
                string definitionId,
                string itemId)
            {
                this.bucket = bucket;
                this.primaryOrder = primaryOrder;
                this.secondaryOrder = secondaryOrder;
                this.groupKey = groupKey ?? string.Empty;
                this.colorRank = colorRank;
                this.definitionRank = definitionRank;
                this.definitionId = definitionId ?? string.Empty;
                this.itemId = itemId ?? string.Empty;
            }

            public int CompareTo(SortKey other)
            {
                var comparison = bucket.CompareTo(other.bucket);
                if (comparison != 0) return comparison;
                comparison = primaryOrder.CompareTo(other.primaryOrder);
                if (comparison != 0) return comparison;
                comparison = secondaryOrder.CompareTo(other.secondaryOrder);
                if (comparison != 0) return comparison;
                comparison = StringComparer.Ordinal.Compare(groupKey, other.groupKey);
                if (comparison != 0) return comparison;
                comparison = colorRank.CompareTo(other.colorRank);
                if (comparison != 0) return comparison;
                comparison = definitionRank.CompareTo(other.definitionRank);
                if (comparison != 0) return comparison;
                comparison = StringComparer.Ordinal.Compare(definitionId, other.definitionId);
                if (comparison != 0) return comparison;
                return StringComparer.Ordinal.Compare(itemId, other.itemId);
            }
        }
    }
}
