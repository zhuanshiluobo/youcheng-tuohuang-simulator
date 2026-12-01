using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Effects;
using YC.Domain.State;

namespace YC.Domain.Items
{
    /// <summary>只在 Host 工作副本内提交。先整组校验，后发布唯一位置和有序成员。</summary>
    public sealed partial class ItemTransferService
    {
        private readonly ItemTypeRegistry types;
        private readonly ZoneTemplateRegistry templates;
        private readonly ItemZoneQuery query;
        public ItemTransferService(ItemTypeRegistry types = null, ZoneTemplateRegistry templates = null)
        {
            // 默认声明已冻结且没有对局引用；复用查询入口的同一份内建声明，避免每次移动重建整个区模板表。
            this.types = types ?? ItemZoneQuery.BuiltInTypes;
            this.templates = templates ?? (types == null ? ItemZoneQuery.BuiltInTemplates : ZoneTemplateRegistry.CreateBuiltIn(this.types));
            query = new ItemZoneQuery(this.types, this.templates);
        }
        public ItemTransferValidationResult Validate(GameState state, ItemTransferRequest request) =>
            ValidateCore(state, request, true, true, false);

        private ItemTransferValidationResult ValidateCore(GameState state, ItemTransferRequest request,
            bool checkCapacity, bool checkPreview, bool allowLayerMovement) =>
            ValidateCoreWithRewardAcquisition(state, request, checkCapacity, checkPreview, allowLayerMovement, false);

        private static readonly HashSet<string> ValidOperationProfiles = new HashSet<string>(new[]
        {
            "core.entrepreneur_card_transfer", "core.cube_storage", "core.player_marker_storage", "core.token_storage",
            "core.influence_cube", "core.facility_card_transfer", "core.character_card_transfer",
            ItemTypeRegistry.BoardTransferProfile, "core.department_board_transfer", "core.reward_card_transfer",
            ItemTypeRegistry.RewardTokenAcquisitionProfileId, "core.mobile_city_move", "core.adjacent_location_token_move"
        }, StringComparer.Ordinal);
        private static readonly HashSet<string> ValidTokenStorageTemplates = new HashSet<string>(new[]
        {
            "core.zone.box_reserve", "core.zone.box_retired", "core.zone.effect_staging"
        }, StringComparer.Ordinal);

        private ItemTransferValidationResult ValidateCoreWithRewardAcquisition(GameState state, ItemTransferRequest request,
            bool checkCapacity, bool checkPreview, bool allowLayerMovement, bool allowRewardTokenAcquisition)
        {
            using var diagnostic = GameStateCloneService.MeasureDiagnostic("transfer.validate");
            if (!query.TryValidate(state, out var reason)) throw new InvalidOperationException("item_state_invalid: " + reason);
            if (request == null || request.ItemIds == null || request.ExpectedSource == null || request.Destination == null || request.RequiredCount < 0)
                return Invalid("invalid_transfer_request");
            if (state.FindPlayer(request.ExecutingPlayerId) == null) return Invalid("invalid_player");
            if (request.OperationProfileId == ItemTypeRegistry.RewardTokenAcquisitionProfileId && !allowRewardTokenAcquisition) return Invalid("reward_acquisition_context_required");
            if (!ValidOperationProfiles.Contains(request.OperationProfileId)) return Invalid("operation_profile_rejected");
            if (request.CarrierPolicyId != "preserve") return Invalid("carrier_policy_rejected");
            var source = query.FindZoneReadOnly(state, request.ExpectedSource.ZoneId);
            var destination = query.FindZoneReadOnly(state, request.Destination.ZoneId);
            if (source == null) return Invalid("source_zone_changed");
            if (destination == null) return Invalid("destination_rejected");
            if (request.OperationProfileId == ItemTypeRegistry.RewardTokenAcquisitionProfileId &&
                (source.TemplateId != "core.zone.reward_pool" || source.LocalZoneId != "contracts" || destination.TemplateId != "core.zone.player_rewards" ||
                 destination.OwnerPlayerId != request.ExecutingPlayerId || request.ItemIds.Count != 1 || request.RequiredCount != 1))
                return Invalid("reward_token_acquisition_endpoint_rejected");
            // 非方块token的普通库存操作不开放地图放置、相邻移动、持约取得或轨道操作。
            // 在共同预检层约束，api1和api3都不能借新配置绕过专用生命周期。
            if (request.OperationProfileId == "core.token_storage" &&
                (!ValidTokenStorageTemplates.Contains(source.TemplateId) || !ValidTokenStorageTemplates.Contains(destination.TemplateId)))
                return Invalid("token_storage_requires_lifecycle");
            if (!allowLayerMovement && (source.TemplateId == YC.Domain.Facilities.FacilityLayerQuery.CoveredTemplate ||
                destination.TemplateId == YC.Domain.Facilities.FacilityLayerQuery.CoveredTemplate)) return Invalid("facility_layer_batch_required");
            if (source.TemplateId == YC.Domain.Facilities.FacilityLayerQuery.SupplyTemplate &&
                request.ItemIds.Any(id => !YC.Domain.Facilities.FacilityLayerQuery.IsSupplyTop(state, id))) return Invalid("facility_supply_top_required");
            if (request.ItemIds.Distinct(StringComparer.Ordinal).Count() != request.ItemIds.Count) return Invalid("duplicate_item_id");
            if (request.ItemIds.Count < request.RequiredCount) return Invalid("insufficient_items");
            var targetTemplate = templates.Find(destination.TemplateId);
            bool deck = targetTemplate.OrderingKind == ZoneOrderingKind.Deck;
            bool slotted = targetTemplate.OrderingKind == ZoneOrderingKind.FixedSlots || targetTemplate.OrderingKind == ZoneOrderingKind.Track;
            if (deck ? request.InsertionKind != "top" && request.InsertionKind != "bottom" : slotted ? request.InsertionKind != "slot" : request.InsertionKind != "unordered")
                return Invalid("insertion_rejected");
            if (slotted && (request.ItemIds.Count > 1 || !destination.LegalSlotIds.Contains(request.DestinationSlotId))) return Invalid("destination_rejected");
            if (!slotted && !string.IsNullOrEmpty(request.DestinationSlotId)) return Invalid("insertion_rejected");
            bool recipientDestination = destination.TemplateId == "core.zone.player_supply" || destination.TemplateId == "core.zone.character_hand" && request.OperationProfileId == "core.character_card_transfer";
            bool markerInventory = IsPlayerMarkerInventory(state, request);
            bool departedOwner = InfluenceDepartureProtocol.CanTransfer(state, request) || IsPendingDepartureCapture(state, source, destination, request);
            if (!markerInventory && (!departedOwner && !CanAccess(state, source, request.ExecutingPlayerId, true, request) || !recipientDestination && !CanAccess(state, destination, request.ExecutingPlayerId, false)))
                return Invalid("transfer_permission_denied");
            int destinationPlayer = AccessPlayer(state, destination);
            if (!markerInventory && destinationPlayer > 0 && destinationPlayer != request.ExecutingPlayerId && !recipientDestination) return Invalid("transfer_permission_denied");
            if (destination.TemplateId == "core.zone.influence_slots" && request.OperationProfileId != "core.influence_cube") return Invalid("operation_profile_rejected");
            if (destination.TemplateId == "core.zone.score_track") return Invalid("operation_profile_rejected");
            foreach (string id in request.ItemIds)
            {
                var item = query.FindItemReadOnly(state, id);
                if (item == null) return Invalid("unknown_item");
                if (item.ZoneId != source.ZoneId || (!string.IsNullOrEmpty(request.ExpectedSource.SlotId) && item.SlotId != request.ExpectedSource.SlotId)) return Invalid("source_zone_changed");
                if (!types.HasOperationProfile(item.TypeId, request.OperationProfileId)) return Invalid("operation_profile_rejected");
                if (request.OperationProfileId == "core.token_storage" && types.IsAssignableTo(item.TypeId, ItemTypeRegistry.ContractTokenTypeId))
                    return Invalid("reward_token_requires_acquisition_lifecycle");
                if (request.OperationProfileId == "core.token_storage" &&
                    (item.PhysicalKind != ItemPhysicalKind.Token || item.ControllerSubject.Kind == ItemSubjectKind.Player && item.ControllerSubject.PlayerId != request.ExecutingPlayerId ||
                     state.InfluenceLocks.Any(binding => binding.Active && binding.SourceItemId == id)))
                    return Invalid("token_storage_permission_denied");
                if (request.OperationProfileId == "core.deck_shuffle" || request.OperationProfileId == "core.character_card_use") return Invalid("operation_profile_rejected");
                if (!query.Accepts(destination, item)) return Invalid("destination_rejected");
                if (destination.TemplateId == "core.zone.player_supply" && (item.OwnerSubject.Kind != ItemSubjectKind.Player || item.OwnerSubject.PlayerId != destination.OwnerPlayerId)) return Invalid("destination_rejected");
                if (destination.Configuration?.EntryPolicyId == "core.owned_player_marker" && (!query.IsPlayerMarker(state, id) ||
                    (markerInventory ? destination.TemplateId == "core.zone.board_marker_track" && destination.OwnerPlayerId > 0 && item.OwnerSubject.PlayerId != destination.OwnerPlayerId :
                    item.OwnerSubject.PlayerId != request.ExecutingPlayerId))) return Invalid("transfer_permission_denied");
                if (!markerInventory && destination.Configuration?.EntryPolicyId == "core.removed_owned_influence")
                {
                    var departure = state.EffectRuntime.EffectNodes.Find(node => node.EffectId == source.OwnerEffectId);
                    bool initial = source.TemplateId == "core.zone.player_supply" && query.IsPlayerMarker(state, id) && item.OwnerSubject.PlayerId == request.ExecutingPlayerId;
                    bool pending = source.TemplateId == "core.zone.effect_staging" && item.PhysicalKind == ItemPhysicalKind.Cube &&
                        YC.Domain.Effects.ItemTransferEffectExecutor.Text(departure?.ContinuationData, "pendingItemId") == id &&
                        new[] { "remove", "replace" }.Contains(YC.Domain.Effects.ItemTransferEffectExecutor.Text(departure?.ContinuationData, "pendingDepartureKind"));
                    pending |= InfluenceDepartureProtocol.CanTransfer(state, request);
                    pending |= IsPendingDepartureCapture(state, source, destination, request);
                    if (!initial && !pending) return Invalid("transfer_permission_denied");
                }
                foreach (var attached in state.ItemZones.Zones.Where(zone => zone.ParentKind == ZoneParentKind.Item && zone.ParentId == id))
                    if (attached.Configuration?.CarrierExitPolicyId == "core.return_contents_before_exit" && state.ItemZones.Items.Any(content => content.ZoneId == attached.ZoneId) &&
                        !(request.OperationProfileId == "core.character_card_transfer" && (destination.TemplateId == "core.zone.character_covered" || destination.TemplateId == "core.zone.character_persistent") && destination.OwnerPlayerId == item.ControllerSubject.PlayerId)) return Invalid("carrier_contents_not_returned");
            }
            var outside = state.ItemZones.Items.Where(item => item.ZoneId == destination.ZoneId && !request.ItemIds.Contains(item.ItemId)).ToList();
            if (destination.TemplateId == "core.zone.player_rewards" && outside.Count(i => types.IsAssignableTo(i.TypeId, ItemTypeRegistry.ContractTokenTypeId)) + request.ItemIds.Count(id => types.IsAssignableTo(query.FindItemReadOnly(state, id).TypeId, ItemTypeRegistry.ContractTokenTypeId)) > 1) return Invalid("contract_limit_reached");
            int capacity = destination.Configuration?.CapacityPolicy == "bounded" ? destination.Configuration.Capacity.Value : targetTemplate.Capacity;
            if (checkCapacity && (capacity >= 0 && outside.Count + request.ItemIds.Count > capacity || slotted && outside.Any(item => item.SlotId == request.DestinationSlotId))) return Invalid("destination_rejected");
            if (!checkPreview) return new ItemTransferValidationResult { IsValid = true };
            // 工作预览捕获载体环等结构约束；不触碰原成员或 OrderRevision。
            var preview = state.CreateItemTransferPreview();
            var moved = Apply(preview, request);
            if (moved.MovedCount < request.RequiredCount) return Invalid("insufficient_items");
            if (!query.TryValidateReadOnlyPreview(preview, out reason)) return Invalid("destination_rejected");
            return new ItemTransferValidationResult { IsValid = true };
        }
        public ItemTransferResult AdoptDeferredReservationOnWorking(GameState work, DeferredResponseState response,
            string sourceStagingZoneId, string destinationStagingZoneId)
        {
            var runtime = work?.EffectRuntime;
            var root = runtime?.EffectNodes.Find(n => n.EffectId == response?.ResponseRootEffectId);
            var departure = runtime?.EffectNodes.Find(n => n.EffectId == response?.SourceDepartureEffectId);
            var source = work?.ItemZones.Zones.Find(z => z.ZoneId == sourceStagingZoneId);
            var destination = work?.ItemZones.Zones.Find(z => z.ZoneId == destinationStagingZoneId);
            var item = work?.ItemZones.Items.Find(i => i.ItemId == response?.ReservedItemId);
            if (response == null || response.Status != DeferredResponseStatus.Pending ||
                !runtime.DeferredResponses.Any(r => ReferenceEquals(r, response)) || root == null || departure == null ||
                !string.IsNullOrEmpty(root.ParentEffectId) || root.PlayerId != response.AnsweringPlayerId ||
                response.AnsweringPlayerId == response.MainWindowPlayerIdAtCreation || response.MainWindowPlayerIdAtCreation < 1 ||
                source?.TemplateId != "core.zone.effect_staging" || source.OwnerEffectId != departure.EffectId ||
                destination?.TemplateId != "core.zone.effect_staging" || destination.OwnerEffectId != root.EffectId ||
                response.ReservationZoneId != destination.ZoneId || item == null || item.ZoneId != source.ZoneId || item.PhysicalKind != ItemPhysicalKind.Cube ||
                root.Status == EffectNodeStatus.Completed || root.Status == EffectNodeStatus.Failed || root.Status == EffectNodeStatus.Faulted ||
                YC.Domain.Effects.ItemTransferEffectExecutor.Text(departure.ContinuationData, "pendingItemId") != item.ItemId ||
                !new[] { "remove", "replace" }.Contains(YC.Domain.Effects.ItemTransferEffectExecutor.Text(departure.ContinuationData, "pendingDepartureKind")) ||
                YC.Domain.Effects.ItemTransferEffectExecutor.Flag(departure.ContinuationData, "destinationResolved") ||
                !runtime.RuleEvents.Any(e => e.EventId == response.SourceEventId && e.SourceEffectId == departure.EffectId &&
                    new[] { "InfluenceRemoved", "InfluenceReplaced" }.Contains(e.EventType) && e.ResponseKind == RuleEventResponseKind.Effects))
                throw new InvalidOperationException("deferred_reservation_handoff_rejected");
            var request = new ItemTransferRequest { ItemIds = new List<string> { item.ItemId },
                ExpectedSource = new ItemPositionRef { ZoneId = source.ZoneId }, Destination = new ZoneRef { ZoneId = destination.ZoneId },
                ExecutingPlayerId = departure.PlayerId, InsertionKind = "unordered", OperationProfileId = "core.cube_storage", RequiredCount = 1 };
            // 这是已核验的跨玩家两暂存交接；普通Validate故意不许可跨owner暂存。
            // 在窄入口内预演结构约束，不扩大任何普通转移权限。
            if (!query.Accepts(destination, item) || work.ItemZones.Items.Any(i => i.ZoneId == destination.ZoneId))
                throw new InvalidOperationException("deferred_reservation_destination_rejected");
            var preview = StructuralPreview(work, "deferred_reservation", out var reference);
            Apply(preview, request);
            if (reference != null)
            {
                VerifyStructuralSource(work, reference);
                Apply(reference, request);
                VerifyStructuralResult(preview, reference);
            }
            bool validPreview = query.TryValidate(preview, out var reason);
            if (reference != null)
            {
                bool expectedValid = query.TryValidate(reference, out string expectedReason);
                if (expectedValid != validPreview || expectedReason != reason)
                    throw new InvalidOperationException("延后交接结构校验与原完整克隆不一致。");
            }
            if (!validPreview) throw new InvalidOperationException(reason);
            var result = Apply(work, request);
            root.PositionChanges.AddRange(GameStateCloneService.DeepClone(result.PositionChanges));
            return result;
        }

        private void ValidateExecutionGuards(EffectExecutionContext context, ItemTransferRequest request, bool requireCarrierAuthority = false, bool carrierExit = false)
        {
            if (context == null || request == null || context.Node.PlayerId != request.ExecutingPlayerId) throw new InvalidOperationException("transfer_permission_denied");
            if (request.OperationProfileId == ItemTypeRegistry.BoardTransferProfile || request.OperationProfileId == "core.department_board_transfer")
            {
                var to = query.FindZone(context.State, request.Destination.ZoneId);
                var definitions = context.Registry.EnterpriseDefinitions;
                bool departmentSlot = to?.TemplateId == Enterprises.EnterpriseStateQuery.DepartmentSlotTemplate;
                var enterprise = departmentSlot ? definitions.FindEnterprise(query.FindItem(context.State, to.ParentId)?.DefinitionId) : null;
                foreach (string id in request.ItemIds)
                {
                    var item = query.FindItem(context.State, id);
                    var department = definitions.FindDepartment(item?.DefinitionId);
                    if (department == null)
                    {
                        if (request.OperationProfileId == "core.department_board_transfer") throw new InvalidOperationException("department_choice_invalid");
                        if (!definitions.HasEnterprise(item?.DefinitionId)) throw new InvalidOperationException("operation_profile_rejected");
                        if (!Rules.PreparationFrameworkFlow.CanMoveEnterpriseBoard(context.State, id))
                            throw new InvalidOperationException("preparation_enterprise_source_invalid");
                    }
                    if (departmentSlot && (department == null || enterprise?.RuntimeId != department.EnterpriseRuntimeId))
                        throw new InvalidOperationException("department_choice_invalid");
                    if (request.OperationProfileId == ItemTypeRegistry.BoardTransferProfile &&
                        (to?.TemplateId == "core.zone.department_display" && department == null ||
                         to?.TemplateId == "core.zone.enterprise_display" && department != null || to?.TemplateId == "core.zone.city_style_display"))
                        throw new InvalidOperationException("destination_rejected");
                }
            }
            foreach (var d in context.State.EffectRuntime.InfluenceDepartures.Where(d => d.Status == "open" && request.ItemIds.Contains(d.ItemId)))
                if (!InfluenceDepartureProtocol.IsWithin(context.State, context.Node.EffectId, d.CustodyRootId)) throw new InvalidOperationException("departure_custody_permission_denied");
            bool markerInventory = !requireCarrierAuthority && IsPlayerMarkerInventory(context.State, request) &&
                (context.Node.EffectTypeId != ItemTransferEffectExecutor.TypeId || ItemMovementV4.IsV4(context.Node.EffectTypeId, context.Node.NormalizedArguments));
            if (!markerInventory && !UsageTracks.AllowsTrackTransfer(context, request)) throw new InvalidOperationException("usage_track_host_managed");
            string carrierReason = carrierExit || markerInventory ? "" : CardMarkerCarrier.ValidatePublicTransfer(context, request, requireCarrierAuthority);
            if (carrierReason.Length > 0) throw new InvalidOperationException(carrierReason);
            foreach (string zoneId in new[] { request.ExpectedSource?.ZoneId, request.Destination?.ZoneId })
            {
                var zone = query.FindZone(context.State, zoneId);
                if (zone?.TemplateId != "core.zone.effect_staging") continue;
                var node = context.Node;
                while (node != null && node.EffectId != zone.OwnerEffectId) node = context.State.EffectRuntime.EffectNodes.Find(value => value.EffectId == node.ParentEffectId);
                if (node == null) throw new InvalidOperationException("transfer_permission_denied");
            }
        }
        public ItemTransferResult RelocateItems(EffectExecutionContext context, ItemTransferRequest request)
            => RelocateItemsCore(context, request, false);

        // 角色的既有离场政策由共同生命周期调用，不是一次Lua主动存取。
        // 只认真实载体、退出政策及原始供应/设施牌堆；调用方不能选择任意返还目标。
        internal ItemTransferResult RelocateCarrierExitContent(EffectExecutionContext context, string carrierId, ItemTransferRequest request)
        {
            var carrier = query.FindItem(context.State, carrierId);
            var source = query.FindZone(context.State, request.ExpectedSource.ZoneId);
            var destination = query.FindZone(context.State, request.Destination.ZoneId);
            if (carrier?.ControllerSubject.Kind != ItemSubjectKind.Player || carrier.ControllerSubject.PlayerId != context.Node.PlayerId ||
                source?.ParentKind != ZoneParentKind.Item || source.ParentId != carrierId || source.Configuration?.CarrierExitPolicyId != "core.return_contents_before_exit" ||
                request.ItemIds.Count != 1 || request.RequiredCount != 1) throw new InvalidOperationException("carrier_exit_transfer_invalid");
            var item = query.FindItem(context.State, request.ItemIds[0]);
            bool cube = item?.PhysicalKind == ItemPhysicalKind.Cube && request.OperationProfileId == "core.cube_storage" &&
                destination?.ZoneId == item.OriginalSupplyZoneId && request.InsertionKind == "unordered";
            bool facility = item?.TypeId == "core.facility_card" && request.OperationProfileId == "core.facility_card_transfer" &&
                destination?.ZoneId == YC.Domain.Effects.ItemTransferEffectExecutor.FindZone(context.State, "facility_deck").ZoneId && request.InsertionKind == "bottom";
            if (item?.ZoneId != source.ZoneId || !cube && !facility) throw new InvalidOperationException("carrier_exit_transfer_invalid");
            return RelocateItemsCore(context, request, true);
        }

        private ItemTransferResult RelocateItemsCore(EffectExecutionContext context, ItemTransferRequest request, bool carrierExit)
        {
            ValidateExecutionGuards(context, request, carrierExit: carrierExit);
            bool rewardToken = request?.OperationProfileId == ItemTypeRegistry.RewardTokenAcquisitionProfileId;
            bool acquisition = rewardToken && context.Node.EffectTypeId == YC.Domain.Influence.RewardAcquisitionFlow.TypeId &&
                context.Node.PlayerId == request.ExecutingPlayerId && YC.Domain.Effects.ItemTransferEffectExecutor.Text(context.Node.NormalizedArguments, "poolRole") == "contracts" &&
                context.Node.FlowStage.Length == 0 && context.Node.PositionChanges.Count == 0 &&
                !YC.Domain.Effects.ItemTransferEffectExecutor.Flag(context.Node.ContinuationData, "acquisitionCompleted");
            var validation = rewardToken ? ValidateCoreWithRewardAcquisition(context.State, request, true, true, false, acquisition) : Validate(context.State, request);
            if (!validation.IsValid) throw new InvalidOperationException(validation.ReasonCode);
            // 企业入场可能同时创建多个子区，整笔提交后再发布真实位置。
            var work = context;
            if (request.OperationProfileId == ItemTypeRegistry.BoardTransferProfile &&
                query.FindZone(context.State, request.Destination.ZoneId).TemplateId == "core.zone.enterprise_display")
            {
                var preview = GameStateCloneService.DeepClone(context.State);
                work = new EffectExecutionContext(preview, preview.EffectRuntime.EffectNodes.Single(n => n.EffectId == context.Node.EffectId), context.Registry);
            }
            var result = Apply(work.State, request);
            if (work != context) PrepareTransferredBoards(work, result.PositionChanges);
            work.Node.PositionChanges.AddRange(GameStateCloneService.DeepClone(result.PositionChanges));
            if (work != context) GameStateCloneService.CopyTo(context.State, work.State);
            return result;
        }
        private static void PrepareTransferredBoards(EffectExecutionContext context, List<ItemPositionChange> moves)
        {
            var display = context.State.ItemZones.Zones.Find(z => z.TemplateId == "core.zone.enterprise_display");
            foreach (var move in moves.Where(change => change.To.ZoneId == display?.ZoneId))
            {
                string id = move.ItemId;
                var item = context.State.ItemZones.Items.Single(i => i.ItemId == id);
                if (!context.Registry.EnterpriseDefinitions.HasEnterprise(item.DefinitionId)) continue;
                foreach (var player in context.State.Players)
                    Enterprises.EnterpriseStateQuery.EnsureCooperationTrack(context.State, id, player.PlayerId);
                if (context.Registry.EnterpriseDefinitions.FindEnterprise(item.DefinitionId)?.DepartmentRewardPolicy == "active_department")
                    Enterprises.EnterpriseStateQuery.EnsureDepartmentSlot(context.State, id);
            }
        }

        internal static void RetireExpiredLockToken(EffectExecutionContext context, string itemId)
        {
            var state = context.State;
            var token = state.ItemZones.Items.Single(i => i.ItemId == itemId);
            string retired = ItemTransferEffectExecutor.FindZone(state, "retired").ZoneId;
            if (token.ZoneId == retired) return;
            var moved = Apply(state, new ItemTransferRequest {
                ExecutingPlayerId = context.Node.PlayerId, ItemIds = new List<string> { itemId },
                ExpectedSource = new ItemPositionRef { ZoneId = token.ZoneId },
                Destination = new ZoneRef { ZoneId = retired }, InsertionKind = "unordered"
            });
            context.Node.PositionChanges.AddRange(moved.PositionChanges);
        }
        private static ItemTransferResult Apply(GameState state, ItemTransferRequest request, bool updateOrders = true)
        {
            var result = new ItemTransferResult();
            var destination = state.ItemZones.Zones.Single(zone => zone.ZoneId == request.Destination.ZoneId);
            foreach (string id in request.ItemIds)
            {
                var item = state.ItemZones.Items.Single(value => value.ItemId == id);
                if (item.ZoneId == destination.ZoneId && item.SlotId == request.DestinationSlotId && request.InsertionKind == "unordered") continue;
                result.PositionChanges.Add(new ItemPositionChange { ItemId = id, From = new ItemPositionRef { ZoneId = item.ZoneId, SlotId = item.SlotId }, To = new ItemPositionRef { ZoneId = destination.ZoneId, SlotId = request.DestinationSlotId } });
                item.ZoneId = destination.ZoneId; item.SlotId = request.DestinationSlotId;
                if (request.OperationProfileId == ItemMovementV4.DirectTransferProfile)
                    item.ControllerSubject = DirectController(item, destination, request.ExecutingPlayerId);
                else if (request.OperationProfileId == ItemTypeRegistry.BoardTransferProfile)
                    item.ControllerSubject = BoardDestinationController(item, destination, request.ExecutingPlayerId);
                else if (destination.TemplateId.StartsWith("core.zone.character_", StringComparison.Ordinal) || destination.TemplateId == "core.zone.city_facility_cell" || destination.TemplateId == YC.Domain.Facilities.FacilityLayerQuery.CoveredTemplate || destination.TemplateId == "core.zone.player_rewards" || destination.TemplateId == "core.zone.entrepreneur_active" || destination.TemplateId == "core.zone.entrepreneur_pending") item.ControllerSubject = ItemSubjectRef.Player(destination.OwnerPlayerId);
                if (SourceWasPersistent(result.PositionChanges, id, state)) YC.Domain.Cards.CharacterLifecycleService.DetachExitedFacilityBindings(state, id);
                foreach (var slot in state.CharacterCoverSlots.Where(slot => slot.CardInstanceId == id && (item.ZoneId != result.PositionChanges.Last().From.ZoneId || item.SlotId != slot.SlotId))) slot.CardInstanceId = "";
                foreach (var binding in state.FacilityCharacterBindings.Where(binding => binding.Active && binding.FacilityItemId == id))
                    if (!YC.Domain.Facilities.FacilityLayerQuery.IsInCity(state, id, binding.ControllerPlayerId)) binding.Active = false;
                result.MovedItemIds.Add(id);
            }
            if (updateOrders) foreach (var order in state.ItemZones.Orders)
            {
                var removed = order.ItemIds.RemoveAll(result.MovedItemIds.Contains);
                if (order.ZoneId == destination.ZoneId && result.MovedItemIds.Count > 0)
                {
                    if (request.InsertionKind == "top") order.ItemIds.InsertRange(0, result.MovedItemIds);
                    else order.ItemIds.AddRange(result.MovedItemIds);
                    removed++;
                }
                if (removed > 0) order.OrderRevision++;
            }
            result.MovedCount = result.MovedItemIds.Count; result.Changed = result.MovedCount > 0;
            return result;
        }
        private static bool SourceWasPersistent(List<ItemPositionChange> changes, string itemId, GameState state) => changes.Any(change => change.ItemId == itemId && state.ItemZones.Zones.Any(zone => zone.ZoneId == change.From.ZoneId && zone.TemplateId == "core.zone.character_persistent"));
        internal static bool CanAccess(GameState state, ZoneInstanceState zone, int playerId, bool source, ItemTransferRequest request = null)
        {
            var visited = new HashSet<string>();
            while (zone != null && visited.Add(zone.ZoneId))
            {
                if (source && zone.VisibilityPolicyId == ItemZoneVisibility.SecretRetired && !CanRetrievePrivateBoards(state, zone, request)) return false;
                int accessPlayer = AccessPlayer(state, zone);
                if (accessPlayer > 0 && accessPlayer != playerId && (source || zone.VisibilityPolicyId == ItemZoneVisibility.Owner)) return false;
                if (zone.ParentKind == ZoneParentKind.Item)
                {
                    var carrier = state.ItemZones.Items.Single(item => item.ItemId == zone.ParentId);
                    if (carrier.ControllerSubject.Kind == ItemSubjectKind.Player && carrier.ControllerSubject.PlayerId != playerId) return false;
                    zone = state.ItemZones.Zones.Single(value => value.ZoneId == carrier.ZoneId);
                }
                else if (zone.ParentKind == ZoneParentKind.Zone) zone = state.ItemZones.Zones.Single(value => value.ZoneId == zone.ParentId);
                else return true;
            }
            return false;
        }
        private static bool CanRetrievePrivateBoards(GameState state, ZoneInstanceState zone, ItemTransferRequest request)
        {
            if (request?.ExpectedSource?.ZoneId != zone.ZoneId || (request.OperationProfileId != ItemTypeRegistry.BoardTransferProfile &&
                request.OperationProfileId != "core.department_board_transfer")) return false;
            return request.ItemIds.All(id => state.ItemZones.Items.Find(i => i.ItemId == id)?.ControllerSubject is ItemSubjectRef controller &&
                controller.Kind == ItemSubjectKind.Player && controller.PlayerId == request.ExecutingPlayerId);
        }
        private static int AccessPlayer(GameState state, ZoneInstanceState zone)
        {
            if (zone.ParentKind == ZoneParentKind.Item && (zone.TemplateId == "core.zone.card_cube_storage" || zone.TemplateId == "core.zone.card_facility_storage"))
                return state.ItemZones.Items.Single(item => item.ItemId == zone.ParentId).ControllerSubject.PlayerId;
            return zone.OwnerPlayerId;
        }
        private static bool IsPendingDepartureCapture(GameState state, ZoneInstanceState source, ZoneInstanceState destination, ItemTransferRequest request)
        {
            if (source.TemplateId != "core.zone.effect_staging" || destination.Configuration?.EntryPolicyId != "core.removed_owned_influence" || destination.ParentKind != ZoneParentKind.Item || request.OperationProfileId != "core.cube_storage" || request.ItemIds.Count != 1) return false;
            var owner = state.EffectRuntime.EffectNodes.Find(n => n.EffectId == source.OwnerEffectId);
            var card = state.ItemZones.Items.Find(i => i.ItemId == destination.ParentId);
            var cube = state.ItemZones.Items.Find(i => i.ItemId == request.ItemIds[0]);
            var response = state.EffectRuntime.DeferredResponses?.Find(r => r.Status == DeferredResponseStatus.Pending &&
                r.ResponseRootEffectId == source.OwnerEffectId && r.ReservationZoneId == source.ZoneId && r.ReservedItemId == cube?.ItemId &&
                r.SourceCardInstanceId == card?.ItemId && r.AnsweringPlayerId == request.ExecutingPlayerId);
            if (response != null)
            {
                var departure = state.EffectRuntime.EffectNodes.Find(n => n.EffectId == response.SourceDepartureEffectId);
                return card?.ControllerSubject.Kind == ItemSubjectKind.Player && card.ControllerSubject.PlayerId == request.ExecutingPlayerId &&
                    state.ItemZones.Zones.Any(z => z.ZoneId == card.ZoneId &&
                        (z.TemplateId == "core.zone.character_persistent" || z.TemplateId == "core.zone.character_covered")) &&
                    cube?.PhysicalKind == ItemPhysicalKind.Cube &&
                    (cube.OwnerSubject.Kind != ItemSubjectKind.Player || cube.OwnerSubject.PlayerId == request.ExecutingPlayerId) &&
                    YC.Domain.Effects.ItemTransferEffectExecutor.Text(departure?.ContinuationData, "pendingItemId") == cube.ItemId &&
                    YC.Domain.Effects.ItemTransferEffectExecutor.Text(departure?.ContinuationData, "destinationHandoffResponseId") == response.DeferredResponseId &&
                    !YC.Domain.Effects.ItemTransferEffectExecutor.Flag(departure.ContinuationData, "destinationResolved") &&
                    new[] { "remove", "replace" }.Contains(YC.Domain.Effects.ItemTransferEffectExecutor.Text(departure.ContinuationData, "pendingDepartureKind"));
            }
            return card?.ControllerSubject.PlayerId == request.ExecutingPlayerId && state.ItemZones.Zones.Any(z => z.ZoneId == card.ZoneId && z.TemplateId == "core.zone.character_persistent") &&
                cube?.PhysicalKind == ItemPhysicalKind.Cube && (cube.OwnerSubject.Kind != ItemSubjectKind.Player || cube.OwnerSubject.PlayerId == request.ExecutingPlayerId) &&
                YC.Domain.Effects.ItemTransferEffectExecutor.Text(owner?.ContinuationData, "pendingItemId") == cube.ItemId &&
                !YC.Domain.Effects.ItemTransferEffectExecutor.Flag(owner.ContinuationData, "destinationResolved") &&
                new[] { "remove", "replace" }.Contains(YC.Domain.Effects.ItemTransferEffectExecutor.Text(owner.ContinuationData, "pendingDepartureKind"));
        }
        private static ItemTransferValidationResult Invalid(string code) => new ItemTransferValidationResult { ReasonCode = code };
    }
}
