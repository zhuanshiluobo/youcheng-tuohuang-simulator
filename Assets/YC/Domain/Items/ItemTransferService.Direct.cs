using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Domain.Items
{
    public sealed partial class ItemTransferService
    {
        private static bool ScoreSlot(string slot, out int score)
        {
            score = 0;
            return slot.StartsWith("score_", StringComparison.Ordinal) &&
                int.TryParse(slot.Substring(6), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out score) &&
                slot == "score_" + score.ToString(CultureInfo.InvariantCulture);
        }

        private static string DirectSlot(GameState state, NormalizedValue leg, string zoneId, string itemId)
        {
            if (ItemMovementV4.TransferProfile(leg) == ItemMovementV4.DirectTransferProfile && itemId != null &&
                state.ItemZones.Zones.Any(z => z.ZoneId == zoneId && z.TemplateId == "core.zone.character_covered"))
                return StableIdFactory.Create("cover_slot", zoneId, itemId);
            return Text(Value(leg, "insertion"), "slotId");
        }

        private static ItemSubjectRef DirectController(ItemInstanceState item, ZoneInstanceState zone, int player)
        {
            if (zone.TemplateId == "core.zone.box_secret_retired") return ItemSubjectRef.Player(player);
            if (zone.TemplateId.StartsWith("core.zone.character_", StringComparison.Ordinal) ||
                zone.TemplateId == FacilityLayerQuery.CellTemplate || zone.TemplateId == FacilityLayerQuery.CoveredTemplate ||
                zone.TemplateId == "core.zone.player_rewards" || zone.TemplateId == "core.zone.player_supply" ||
                zone.TemplateId == "core.zone.entrepreneur_active" || zone.TemplateId == "core.zone.entrepreneur_pending")
                return ItemSubjectRef.Player(zone.OwnerPlayerId);
            if (item.TypeId == "core.board_card") return BoardDestinationController(item, zone, player);
            return GameStateCloneService.DeepClone(item.ControllerSubject);
        }

        private bool ValidateDirectTransfer(EffectExecutionContext context, ItemTransferRequest request,
            ZoneInstanceState from, ZoneInstanceState to, out string reason)
        {
            reason = "destination_rejected";
            if (from == null || to == null) return false;
            var order = templates.Find(to.TemplateId).OrderingKind;
            string insertion = request.InsertionKind;
            bool score = to.TemplateId == "core.zone.score_track";
            if (order == ZoneOrderingKind.Deck ? insertion != "top" && insertion != "bottom" :
                order == ZoneOrderingKind.Track || order == ZoneOrderingKind.FixedSlots ?
                    insertion != "slot" || !(score ? ScoreSlot(request.DestinationSlotId, out _) : to.LegalSlotIds.Contains(request.DestinationSlotId)) :
                    insertion != "unordered") return false;
            foreach (string id in request.ItemIds)
            {
                var item = query.FindItem(context.State, id);
                if (item == null || !query.Accepts(to, item)) return false;
                // 展示区域共用同一物理板型，各面板按相应的内容定义读取。
                var definitions = context.Registry.EnterpriseDefinitions;
                if (to.TemplateId == "core.zone.enterprise_display" && !definitions.HasEnterprise(item.DefinitionId) ||
                    to.TemplateId == "core.zone.department_display" && definitions.FindDepartment(item.DefinitionId) == null ||
                    to.TemplateId == "core.zone.city_style_display" && definitions.GetBoardContentType(item.DefinitionId).Length > 0) return false;
                if (to.TemplateId == EnterpriseStateQuery.DepartmentSlotTemplate)
                {
                    var department = definitions.FindDepartment(item.DefinitionId);
                    var enterprise = definitions.FindEnterprise(query.FindItem(context.State, to.ParentId)?.DefinitionId);
                    if (department == null || department.EnterpriseRuntimeId != enterprise?.RuntimeId) return false;
                }
            }
            reason = "";
            return true;
        }

        internal static bool HasDirectArrival(GameState state, ItemInstanceState item) =>
            state.EffectRuntime.EffectNodes.Any(n => n.CommonItemMovementV4?.Transfers.Any(t =>
                t.OperationProfileId == ItemMovementV4.DirectTransferProfile && t.ItemIds.Contains(item.ItemId)) == true &&
                n.CommonItemMovementV4.Receipt?.Items.Any(f => f.ItemId == item.ItemId && f.To.ZoneId == item.ZoneId &&
                    f.ControllerAfter.PlayerId == item.ControllerSubject.PlayerId) == true);

        private static void MoveFacilityLayer(EffectExecutionContext work, string id, string zone, string insertion)
        {
            var item = work.State.ItemZones.Items.Single(i => i.ItemId == id);
            if (item.ZoneId == zone) return;
            var result = Apply(work.State, new ItemTransferRequest { ItemIds = new List<string> { id },
                ExpectedSource = new ItemPositionRef { ZoneId = item.ZoneId }, Destination = new ZoneRef { ZoneId = zone }, InsertionKind = insertion });
            work.Node.PositionChanges.AddRange(result.PositionChanges);
        }

        private static bool FinishDirectMoves(EffectExecutionContext work, List<ItemPositionChange> moves, out string reason)
        {
            var state = work.State;
            var moved = new HashSet<string>(moves.Select(m => m.ItemId), StringComparer.Ordinal);
            var cells = new HashSet<string>(StringComparer.Ordinal);
            foreach (var change in moves)
            {
                foreach (string zoneId in new[] { change.From.ZoneId, change.To.ZoneId })
                    if (FacilityLayerQuery.TryGetCityCell(state, zoneId, out var cell)) cells.Add(cell.ZoneId);
                var to = state.ItemZones.Zones.Single(z => z.ZoneId == change.To.ZoneId);
                var item = state.ItemZones.Items.Single(i => i.ItemId == change.ItemId);
                if (to.TemplateId == "core.zone.score_track")
                {
                    var owner = state.FindPlayer(item.OwnerSubject.PlayerId);
                    if (owner == null || !ScoreSlot(change.To.SlotId, out int score)) { reason = "score_owner_invalid"; return false; }
                    owner.Score = score;
                }
                if (to.TemplateId == "core.zone.character_covered")
                {
                    var slot = state.CharacterCoverSlots.Find(s => s.SlotId == change.To.SlotId);
                    if (slot == null)
                    {
                        slot = new CoverSlotState { SlotId = change.To.SlotId, PlayerId = to.OwnerPlayerId, SourceEffectId = work.Node.EffectId };
                        state.CharacterCoverSlots.Add(slot);
                        to.LegalSlotIds.Add(slot.SlotId);
                    }
                    slot.CardInstanceId = change.ItemId;
                }
            }

            foreach (string cell in cells.OrderBy(id => id, StringComparer.Ordinal))
            {
                var lower = state.ItemZones.Zones.Find(z => z.ParentId == cell && z.TemplateId == FacilityLayerQuery.CoveredTemplate);
                if (lower == null) continue;
                var tops = state.ItemZones.Items.Where(i => i.ZoneId == cell).ToList();
                if (tops.Count > 1)
                {
                    var previous = tops.Find(i => !moved.Contains(i.ItemId));
                    if (tops.Count != 2 || previous == null) { reason = "destination_rejected"; return false; }
                    MoveFacilityLayer(work, previous.ItemId, lower.ZoneId, "top");
                }
                else if (tops.Count == 0)
                {
                    string next = FacilityLayerQuery.Ordered(state, lower.ZoneId).FirstOrDefault();
                    if (next == null) continue;
                    if (moved.Contains(next)) { reason = "facility_covered_without_top"; return false; }
                    MoveFacilityLayer(work, next, cell, "unordered");
                }
            }

            if (moves.Any(m => state.ItemZones.Zones.Any(z => z.ZoneId == m.To.ZoneId && z.TemplateId == "core.zone.score_track")))
                ItemZoneStateFactory.BindDerivedScoreMarkers(state);
            reason = "";
            return true;
        }

        private static bool IsFacilityLayerChange(TransferReceiptV4 receipt, ZoneInstanceState from, ZoneInstanceState to)
        {
            if (from.TemplateId == FacilityLayerQuery.CellTemplate && to.TemplateId == FacilityLayerQuery.CoveredTemplate)
                return to.ParentId == from.ZoneId && receipt.Items.Any(f => f.To.ZoneId == from.ZoneId);
            return from.TemplateId == FacilityLayerQuery.CoveredTemplate && to.TemplateId == FacilityLayerQuery.CellTemplate &&
                from.ParentId == to.ZoneId && receipt.Items.Any(f => f.From.ZoneId == to.ZoneId || f.From.ZoneId == from.ZoneId);
        }
    }
}
