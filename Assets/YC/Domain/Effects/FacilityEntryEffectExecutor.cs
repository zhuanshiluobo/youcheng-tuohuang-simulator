using System;
using System.Linq;
using YC.Domain.Items;
using static YC.Domain.Effects.ItemTransferEffectExecutor;
using System.Collections.Generic;
using System.Globalization;
using YC.Domain.Cards;
using YC.Domain.Economy;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Domain.Effects
{
    public static class FacilityEntryEffectSpecFactory
    {
        public static EffectSpec Activate(
            int playerId,
            string facilityId,
            string contentInstanceId,
            int sourceSlotIndex,
            string sourceId = "facility.build")
        {
            return new EffectSpec(
                FacilityEntryEffectTypeIds.Activate,
                Object(
                    Entry("facilityId", NormalizedValue.CreateString(facilityId ?? string.Empty)),
                    Entry("facilityInstanceId", NormalizedValue.CreateStableReference("facility", contentInstanceId ?? string.Empty)),
                    Entry("sourceSlotIndex", NormalizedValue.CreateInteger(sourceSlotIndex))))
            {
                PlayerId = playerId,
                SourceId = sourceId ?? string.Empty,
                DefinitionVersion = FacilityEntryEffectExecutor.DefinitionVersion,
                Visibility = "owner"
            };
        }

        public static EffectSpec Behavior(
            int playerId,
            string operation,
            int sourceSlotIndex,
            string sourceId = "facility.entry")
        {
            return new EffectSpec(
                FacilityEntryEffectTypeIds.Behavior,
                Object(
                    Entry("operation", NormalizedValue.CreateString(operation ?? string.Empty)),
                    Entry("sourceSlotIndex", NormalizedValue.CreateInteger(sourceSlotIndex))))
            {
                PlayerId = playerId,
                SourceId = sourceId ?? string.Empty,
                DefinitionVersion = FacilityEntryEffectExecutor.DefinitionVersion,
                Visibility = "owner"
            };
        }

        private static NormalizedValue Object(params NormalizedValueEntry[] entries)
        {
            return NormalizedValue.CreateObject(new List<NormalizedValueEntry>(entries));
        }

        private static NormalizedValueEntry Entry(string name, NormalizedValue value)
        {
            return new NormalizedValueEntry { Name = name, Value = value };
        }
    }

    public static class FacilityBuildEffectSpecFactory
    {
        public static EffectSpec Build(
            int playerId,
            string facilityId,
            int cityBoardSlotIndex,
            string paymentMode,
            bool reserveForFree,
            string sourceId,
            bool consumeMainAction = true, string expectedSourceZoneId = "", string sourceKind = "supply", string sourceKey = "")
        {
            return new EffectSpec(
                FacilityEntryEffectTypeIds.Build,
                NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry { Name = "facilityId", Value = NormalizedValue.CreateString(facilityId ?? string.Empty) },
                    new NormalizedValueEntry { Name = "cityBoardSlotIndex", Value = NormalizedValue.CreateInteger(cityBoardSlotIndex) },
                    new NormalizedValueEntry { Name = "paymentMode", Value = NormalizedValue.CreateString(paymentMode ?? BuildFacilityService.PaymentModeAuto) },
                    new NormalizedValueEntry { Name = "reserveForFree", Value = NormalizedValue.CreateBoolean(reserveForFree) },
                    new NormalizedValueEntry { Name = "consumeMainAction", Value = NormalizedValue.CreateBoolean(consumeMainAction) },
                    new NormalizedValueEntry { Name = "expectedSourceZoneId", Value = NormalizedValue.CreateString(expectedSourceZoneId) },
                    new NormalizedValueEntry { Name = "sourceKind", Value = NormalizedValue.CreateString(reserveForFree ? "reserve" : sourceKind) },
                    new NormalizedValueEntry { Name = "sourceKey", Value = NormalizedValue.CreateString(sourceKey) }
                }))
            {
                PlayerId = playerId,
                SourceId = sourceId ?? string.Empty,
                DefinitionVersion = FacilityBuildEffectExecutor.DefinitionVersion,
                Visibility = "owner"
            };
        }
    }

    /// <summary>
    /// 设施入口主链：先提交建设后的入口 Event，再由内容目录的 Lua handler
    /// 返回通用 Resource/Influence/Move/Explore 或再次进入本 Effect 的行为族。
    /// </summary>
    public sealed class FacilityEntryEffectExecutor
    {
        public const string DefinitionVersion = "1.3.0";
        public const string EnterpriseDeclinePolicyVersion = "facility_entry.enterprise_decline.v1.0.0";
        private const string ActivatedStage = "activated";

        public static void Register(EffectRegistry registry)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            EffectRegistration ignored;
            if (!registry.TryGet(FacilityEntryEffectTypeIds.Activate, out ignored))
            {
                var executor = new FacilityEntryEffectExecutor();
                registry.Register(new EffectRegistration(
                    FacilityEntryEffectTypeIds.Activate,
                    executor.ExecuteActivation,
                    EffectExecutorKind.IntrinsicFlow,
                    DefinitionVersion)
                {
                    ExecutionDoesNotRetainState = true,
                    Validator = ValidateActivationSpec
                });
            }

            if (!registry.TryGet(FacilityEntryEffectTypeIds.Behavior, out ignored))
            {
                registry.Register(new EffectRegistration(
                    FacilityEntryEffectTypeIds.Behavior,
                    ExecuteBehavior,
                    EffectExecutorKind.IntrinsicFlow,
                    DefinitionVersion)
                {
                    ExecutionDoesNotRetainState = true,
                    Validator = ValidateBehaviorSpec
                });
            }

            FacilityBuildEffectExecutor.Register(registry);
        }

        private EffectStepResult ExecuteActivation(EffectExecutionContext context)
        {
            if (context.Node.PendingOutcome != EffectPendingOutcome.None)
            {
                return EffectStepResult.Completed(context.Node.NormalizedResult == null
                    ? NormalizedValue.CreateNull() : context.Node.NormalizedResult.Clone());
            }

            string facilityId = ReadString(context.Node.NormalizedArguments, "facilityId", string.Empty);
            string instanceId = ReadReference(context.Node.NormalizedArguments, "facilityInstanceId", "facility");
            int slotIndex = ReadInt(context.Node.NormalizedArguments, "sourceSlotIndex", -1);
            FacilityCardDefinition facility = FacilityCardDatabase.Get(context.State, facilityId);
            FacilityPlacement placement = FindPlacement(context.State, context.Node.PlayerId, facilityId, instanceId, slotIndex);
            if (facility == null || !facility.HasEntryEffect || placement == null)
            {
                return EffectStepResult.Failed("invalid_facility_entry");
            }

            string stage = context.Node.FlowStage ?? string.Empty;
            if (string.IsNullOrEmpty(stage))
            {
                FacilityInstanceStateService.EnsureIdentity(context.State, placement);
                FacilityInstanceRuntimeState instance = FacilityInstanceStateService.Find(context.State, placement.ContentInstanceId);
                if (instance == null) return EffectStepResult.Failed("facility_instance_limit");
                FacilityInstanceStateService.RecordActivation(context.State, placement.ContentInstanceId, context.State.Round);
                if (instance.AppliedBehaviorIds == null) instance.AppliedBehaviorIds = new List<string>();
                if (!instance.AppliedBehaviorIds.Contains(facility.EffectId)) instance.AppliedBehaviorIds.Add(facility.EffectId);

                return EffectStepResult.Continue(ActivatedStage).AddEvent(new EffectEventRequest
                {
                    EventId = StableIdFactory.Create("event", context.Node.EffectId, FacilityEntryEventTypeIds.Activated, placement.ContentInstanceId),
                    EventType = FacilityEntryEventTypeIds.Activated,
                    SourceEffectId = context.Node.EffectId,
                    OwnerNodeId = context.Node.EffectId,
                    RouteKey = facility.EffectId,
                    TargetEntityId = placement.ContentInstanceId,
                    PlayerId = context.Node.PlayerId,
                    ResponseKind = RuleEventResponseKind.Effects,
                    DefinitionVersion = DefinitionVersion,
                    Visibility = "owner",
                    SemanticKey = "activated",
                    Payload = CreateActivationPayload(context.State, facility, placement)
                });
            }

            if (stage == ActivatedStage)
            {
                if (HasNonTerminalChild(context)) return EffectStepResult.NoProgress("设施入场 Event 响应尚未结束。");
                if (HasFailedChild(context)) return EffectStepResult.Failed("facility_entry_response_failed");
                return EffectStepResult.Completed(NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry { Name = "facilityId", Value = NormalizedValue.CreateString(facilityId) },
                    new NormalizedValueEntry { Name = "contentInstanceId", Value = NormalizedValue.CreateString(placement.ContentInstanceId) },
                    new NormalizedValueEntry { Name = "behaviorFamily", Value = NormalizedValue.CreateString(FacilityBehaviorFamilyResolver.Resolve(facility)) }
                }));
            }

            return EffectStepResult.Failed("invalid_flow_stage");
        }

        private static NormalizedValue CreateActivationPayload(
            GameState state,
            FacilityCardDefinition facility,
            FacilityPlacement placement)
        {
            ResourceType rewardType;
            int rewardAmount;
            ReadReward(facility.OnBuiltReward, out rewardType, out rewardAmount);
            return NormalizedValue.CreateObject(new List<NormalizedValueEntry>
            {
                Entry("playerId", NormalizedValue.CreateInteger(placement.PlayerId)),
                Entry("facilityId", NormalizedValue.CreateString(facility.FacilityId)),
                Entry("contentInstanceId", NormalizedValue.CreateString(placement.ContentInstanceId)),
                Entry("effectId", NormalizedValue.CreateString(facility.EffectId)),
                Entry("behaviorFamily", NormalizedValue.CreateString(FacilityBehaviorFamilyResolver.Resolve(facility))),
                Entry("sourceSlotIndex", NormalizedValue.CreateInteger(placement.CityBoardSlotIndex)),
                Entry("rewardResourceType", NormalizedValue.CreateString(rewardAmount > 0 ? rewardType.ToString() : string.Empty)),
                Entry("rewardAmount", NormalizedValue.CreateInteger(rewardAmount)),
                Entry("round", NormalizedValue.CreateInteger(state.Round))
            });
        }

        private static void ReadReward(ResourceSet reward, out ResourceType type, out int amount)
        {
            type = ResourceType.Originium;
            amount = 0;
            if (reward == null) return;
            if (reward.Originium > 0) { type = ResourceType.Originium; amount = reward.Originium; return; }
            if (reward.OriginiumShard > 0) { type = ResourceType.OriginiumShard; amount = reward.OriginiumShard; return; }
            if (reward.Iron > 0) { type = ResourceType.Iron; amount = reward.Iron; return; }
            if (reward.PureOriginium > 0) { type = ResourceType.PureOriginium; amount = reward.PureOriginium; return; }
            if (reward.GoldVoucher > 0) { type = ResourceType.GoldVoucher; amount = reward.GoldVoucher; }
        }

        private static string ValidateActivationSpec(EffectSpec spec)
        {
            if (spec == null || spec.NormalizedArguments == null || spec.NormalizedArguments.Kind != NormalizedValueKind.Object)
                return "设施入口 Effect 参数必须是对象。";
            string facilityId = ReadString(spec.NormalizedArguments, "facilityId", string.Empty);
            string instanceId = ReadReference(spec.NormalizedArguments, "facilityInstanceId", "facility");
            return string.IsNullOrEmpty(facilityId) || string.IsNullOrEmpty(instanceId)
                ? "设施入口 Effect 必须提供 facilityId 和 contentInstanceId。"
                : string.Empty;
        }

        private static string ValidateBehaviorSpec(EffectSpec spec)
        {
            if (spec == null || spec.NormalizedArguments == null || spec.NormalizedArguments.Kind != NormalizedValueKind.Object)
                return "设施行为 Effect 参数必须是对象。";
            return string.IsNullOrEmpty(ReadString(spec.NormalizedArguments, "operation", string.Empty))
                ? "设施行为 Effect 必须提供 operation。"
                : string.Empty;
        }

        private static FacilityPlacement FindPlacement(
            GameState state,
            int playerId,
            string facilityId,
            string instanceId,
            int slotIndex)
        {
            if (state == null || state.Map == null || state.Map.Facilities == null) return null;
            for (int i = 0; i < state.Map.Facilities.Count; i++)
            {
                FacilityPlacement placement = state.Map.Facilities[i];
                if (placement == null || placement.PlayerId != playerId || placement.FacilityCardId != facilityId) continue;
                FacilityInstanceStateService.EnsureIdentity(state, placement);
                if ((!string.IsNullOrEmpty(instanceId) && placement.ContentInstanceId == instanceId) ||
                    (string.IsNullOrEmpty(instanceId) && placement.CityBoardSlotIndex == slotIndex)) return placement;
            }

            return null;
        }

        private static bool HasNonTerminalChild(EffectExecutionContext context)
        {
            IList<EffectNodeRuntimeState> children = context.ChildNodes;
            for (int i = 0; i < children.Count; i++)
            {
                if (!IsTerminal(children[i].Status)) return true;
            }

            return false;
        }

        private static bool HasFailedChild(EffectExecutionContext context)
        {
            IList<EffectNodeRuntimeState> children = context.ChildNodes;
            for (int i = 0; i < children.Count; i++)
            {
                // 设施已经付款建成：入场效果子链若因合法放弃条件费用或盘面无合法目标/资源不足而终止（Status == Failed），
                // 包括经由额外建设、复制相邻入场、企业特效、Flow 包装或探索/移城子链冒泡的同类良性不可执行状态，
                // 不能将已建成的设施升级为建设故障；真实规则/技术故障与 Faulted 仍原样保留报错。
                if (children[i].Status == EffectNodeStatus.Failed &&
                    IsBenignEntrySubtreeFailure(context.State, children[i]))
                    continue;
                if (children[i].Status == EffectNodeStatus.Failed || children[i].Status == EffectNodeStatus.Faulted) return true;
            }

            return false;
        }

        public static bool IsBenignEntrySubtreeFailure(GameState state, EffectNodeRuntimeState node, int depth = 0)
        {
            if (node == null || depth > 32 || node.Status == EffectNodeStatus.Faulted) return false;
            if (node.Status != EffectNodeStatus.Failed) return true;
            if (IsBenignGameplayEntryUnavailability(node.FailureReason)) return true;
            if (!IsCompositeChildFailureWrapperReason(node.FailureReason)) return false;

            var allNodes = state?.EffectRuntime?.EffectNodes;
            if (allNodes == null || node.ChildEffectIds == null || node.ChildEffectIds.Count == 0) return false;

            bool sawFailedChild = false;
            for (int i = 0; i < node.ChildEffectIds.Count; i++)
            {
                string childId = node.ChildEffectIds[i];
                EffectNodeRuntimeState child = null;
                for (int j = 0; j < allNodes.Count; j++)
                {
                    if (allNodes[j] != null && allNodes[j].EffectId == childId)
                    {
                        child = allNodes[j];
                        break;
                    }
                }
                if (child == null || child.Status == EffectNodeStatus.Faulted) return false;
                if (child.Status == EffectNodeStatus.Failed)
                {
                    sawFailedChild = true;
                    if (!IsBenignEntrySubtreeFailure(state, child, depth + 1)) return false;
                }
            }

            return sawFailedChild;
        }

        private static bool IsCompositeChildFailureWrapperReason(string failureReason)
        {
            switch (failureReason)
            {
                case "build_child_failed":
                case "additional_build_entry_failed":
                case "facility_entry_child_failed":
                case "facility_entry_response_failed":
                case "content_flow_child_failed":
                case "exploration_child_failed":
                case "before_city_move_response_failed":
                case "movement_child_failed":
                case "enterprise_upgrade_failed":
                case "enterprise_player_upgrade_failed":
                case "dispatch_child_failed":
                case "special_action_failed":
                case "special_action_child_failed":
                case "authorized_style_action_failed":
                case "reward_effect_failed":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsBenignGameplayEntryUnavailability(string failureReason)
        {
            switch (failureReason)
            {
                case "player_declined":
                case "player_cancelled":
                case "insufficient_resource":
                case "insufficient_resources":
                case "sale_insufficient_resources":
                case "insufficient_supply":
                case "insufficient_items":
                case "insufficient_influence_targets":
                case "no_candidates":
                case "lua_choice_no_candidates":
                case "lua_choice_amount_unavailable":
                case "no_legal_target":
                case "no_legal_movement_destination":
                case "city_move_no_target":
                case "city_move_route_invalid":
                case "city_move_target_invalid":
                case "city_move_target_policy_invalid":
                case "invalid_target":
                case "invalid_influence_target":
                case "invalid_placement_target":
                case "invalid_movement_destination":
                case "target_excluded":
                case "place_failed":
                case "remove_failed":
                case "event_deck_empty":
                case "source_zone_changed":
                case "payment_preparation_source_changed":
                case "invalid_build_slot":
                case "unique_facility_changed":
                case "facility_cost_above_limit":
                case "main_action_budget_unavailable":
                case "enterprise_special_not_unlocked":
                case "enterprise_special_no_longer_legal":
                case "enterprise_upgrade_target_excluded":
                case "incomplete_effect_skipped":
                case "InvalidTarget":
                case "InsufficientResources":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsTerminal(EffectNodeStatus status)
        {
            return status == EffectNodeStatus.Completed || status == EffectNodeStatus.Failed || status == EffectNodeStatus.Faulted;
        }

        internal static EffectStepResult ExecuteBehavior(EffectExecutionContext context)
        {
            throw new KernelException(EffectFaultCodes.DefinitionVersionMismatch, "设施旧行为适配已撤下，请使用外部 Lua 与通用 Effect。");
        }

        private static string ReadString(NormalizedValue value, string name, string fallback)
        {
            NormalizedValue item;
            if (!TryGet(value, name, out item) || item == null) return fallback;
            return item.Kind == NormalizedValueKind.String ? item.StringValue ?? fallback :
                item.Kind == NormalizedValueKind.StableReference ? item.ReferenceId ?? fallback : fallback;
        }

        private static string ReadString(NormalizedValue value)
        {
            return value != null && value.Kind == NormalizedValueKind.String ? value.StringValue ?? string.Empty : string.Empty;
        }

        private static string ReadReference(NormalizedValue value, string name, string referenceType)
        {
            NormalizedValue item;
            if (!TryGet(value, name, out item) || item == null) return string.Empty;
            return item.Kind == NormalizedValueKind.StableReference &&
                   (string.IsNullOrEmpty(item.ReferenceType) || item.ReferenceType == referenceType)
                ? item.ReferenceId ?? string.Empty
                : ReadString(value, name, string.Empty);
        }

        private static int ReadInt(NormalizedValue value, string name, int fallback)
        {
            NormalizedValue item;
            return TryGet(value, name, out item) && item != null && item.Kind == NormalizedValueKind.Integer
                ? (int)item.IntegerValue : fallback;
        }

        private static bool TryGet(NormalizedValue value, string name, out NormalizedValue item)
        {
            if (value != null && value.Kind == NormalizedValueKind.Object && value.Properties != null)
            {
                for (int i = 0; i < value.Properties.Count; i++)
                {
                    NormalizedValueEntry entry = value.Properties[i];
                    if (entry != null && entry.Name == name)
                    {
                        item = entry.Value;
                        return true;
                    }
                }
            }
            item = null;
            return false;
        }

        private static NormalizedValueEntry Entry(string name, NormalizedValue value)
        {
            return new NormalizedValueEntry { Name = name, Value = value };
        }


    }

    public sealed class FacilityBuildEffectExecutor
    {
        public const string DefinitionVersion = "2.3.0";

        public const string PlacementInteractionType = "facility.build.placement";
        public const int PlacementObservationProtocolVersion = 2;
        public const string SourceValidationVersion = "1.0.6";
        public const string PaymentTypeId = "effect.facility.pay_build_cost";

        // 仅复核本次冻结来源；取牌后不要求已按空区政策弃置的载体继续在场。
        public static bool TryValidateBuildSources(GameState state, out string diagnostic)
        {
            diagnostic = "build_source_restore_invalid";
            foreach (var node in state.EffectRuntime.EffectNodes)
            {
                if (!FacilityBuildContract.TryValidateNode(state, node, out diagnostic)) return false;
                if (FacilityBuildContract.IsSelection(node.EffectTypeId, node.NormalizedArguments)) continue;
                if (node.EffectTypeId == FacilityEntryEffectTypeIds.Build && !FacilityBuildJournal.TryValidate(state, node, out diagnostic)) return false;
                if (!FacilityPlacementObservations.TryValidateState(state, node, out diagnostic)) return false;
                diagnostic = "build_source_restore_invalid";
                if (node.Status == EffectNodeStatus.Completed || node.Status == EffectNodeStatus.Failed || node.Status == EffectNodeStatus.Faulted) continue;
                var expectedArgument = Value(node.NormalizedArguments, "expectedSourceZoneId");
                if (node.EffectTypeId == FacilityEntryEffectTypeIds.Build && expectedArgument != null && expectedArgument.Kind != NormalizedValueKind.String) return false;

                if (node.EffectTypeId != FacilityEntryEffectTypeIds.Build || Text(node.NormalizedArguments, "expectedSourceZoneId").Length == 0 || node.FlowStage.Length == 0) continue;
                string expected = Text(node.NormalizedArguments, "expectedSourceZoneId");
                string selectedId = Value(node.ContinuationData, "selectedItemIds")?.Items.FirstOrDefault()?.StringValue;
                var selectedItem = state.ItemZones.Items.Find(item => item.ItemId == selectedId);
                var sourceZone = state.ItemZones.Zones.Find(zone => zone.ZoneId == expected);
                if (selectedItem == null || sourceZone == null || Text(node.NormalizedArguments, "facilityId") != selectedId ||
                    !ValidFrozenTake(state, node, expected, selectedId) ||
                    Text(node.ContinuationData, "originalSupplySlotZoneId") != (sourceZone.TemplateId == "core.zone.facility_supply_slot" ? expected : "")) return false;
                if (node.FlowStage == "pay" && selectedItem.ZoneId != expected) return false;
                var payment = state.EffectRuntime.EffectNodes.Find(child => child.ParentEffectId == node.EffectId && child.EffectTypeId == PaymentTypeId);
                if (payment != null && Text(payment.NormalizedArguments, "facilityId") != selectedItem.DefinitionId) return false;
            }
            diagnostic = ""; return true;
        }

        private static bool ValidFrozenTake(GameState state, EffectNodeRuntimeState node, string source, string item)
        {
            var staging = state.ItemZones.Zones.SingleOrDefault(z => z.OwnerEffectId == node.EffectId &&
                z.TemplateId == "core.zone.effect_staging" && z.LocalZoneId == "build_pending");
            if (node.NestedEffects?.Count != 1) return false;
            var take = node.NestedEffects[0];
            if (staging == null || take?.EffectTypeId != ItemTransferEffectExecutor.TypeId || take.PlayerId != node.PlayerId ||
                take.DefinitionVersion != ItemTransferEffectExecutor.TransferDefinitionVersion) return false;
            var expected = ItemMovementV4.TransferSpec(node.PlayerId, new[] { item }, source, staging.ZoneId, "unordered", 1);
            return ItemTransferService.MovementV4Digest(take.NormalizedArguments) == ItemTransferService.MovementV4Digest(expected.NormalizedArguments);
        }

        public static void Register(EffectRegistry registry)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            EffectRegistration ignored;
            if (registry.TryGet(FacilityEntryEffectTypeIds.Build, out ignored)) return;
            var executor = new FacilityBuildEffectExecutor();
            registry.Register(new EffectRegistration(PaymentTypeId, PayEntityCost, EffectExecutorKind.IntrinsicFlow) { ExecutionDoesNotRetainState = true });
            registry.Register(new EffectRegistration(
                FacilityEntryEffectTypeIds.Build,
                executor.Execute,
                EffectExecutorKind.IntrinsicFlow,
                DefinitionVersion)
            {
                ExecutionDoesNotRetainState = true,
                NativeReadOnlySpecValidator = ValidateSpec
            });
        }

        private EffectStepResult Execute(EffectExecutionContext context)
        {
            if (FacilityBuildContract.IsV3(context.Node.NormalizedArguments))
            {
                if (!ItemZoneLegacyProjection.IsActive(context.State)) return EffectStepResult.Failed("build_v3_entity_state_required");
                FacilityBuildContract.Initialize(context.Node);
                if (!FacilityBuildContract.TryValidateNode(context.State, context.Node, out string invalid)) throw new InvalidOperationException(invalid);
                return FacilityBuildContract.Complete(context, FacilityBuildContract.IsSelection(context.Node.EffectTypeId, context.Node.NormalizedArguments)
                    ? FacilitySelectionEffectExecutor.ExecuteBuildSelection(context) : ExecuteEntity(context));
            }
            if (ItemZoneLegacyProjection.IsActive(context.State)) return ExecuteEntity(context);
            if (context.Node.PendingOutcome != EffectPendingOutcome.None)
                return EffectStepResult.Completed(context.Node.NormalizedResult == null ? NormalizedValue.CreateNull() : context.Node.NormalizedResult.Clone());
            string facilityId = ReadString(context.Node.NormalizedArguments, "facilityId", string.Empty);
            int slot = ReadInt(context.Node.NormalizedArguments, "cityBoardSlotIndex", -1);
            string payment = ReadString(context.Node.NormalizedArguments, "paymentMode", BuildFacilityService.PaymentModeAuto);
            bool reserve = ReadBool(context.Node.NormalizedArguments, "reserveForFree", false);
            if (string.IsNullOrEmpty(context.Node.FlowStage) || context.Node.FlowStage == "awaiting_placement")
            {
                var service = BuildFacilityService.CreateForEffectTree();
                BuildFacilityResult result;
                if (context.Node.FlowStage == "awaiting_placement")
                {
                    var answer = context.GetLatestInteractionAnswer();
                    if (answer != null && answer.Kind == NormalizedValueKind.Array && answer.Items.Count == 1) answer = answer.Items[0];
                    var encoded = answer == null ? null : answer.Kind == NormalizedValueKind.StableReference ? answer.ReferenceId : answer.StringValue;
                    if (!int.TryParse(encoded, NumberStyles.Integer, CultureInfo.InvariantCulture, out slot))
                        return EffectStepResult.Failed("invalid_build_placement");
                    result = service.PlacePaidFacility(context.State, context.Node.PlayerId, facilityId, slot, payment);
                }
                else if (!reserve && slot < 0)
                {
                    result = service.PayAndRefillForPlacement(context.State, context.Node.PlayerId, facilityId, payment);
                    if (!result.Succeeded) return EffectStepResult.Failed(result.Validation.ErrorCode.ToString(), NormalizedValue.CreateString(result.Validation.Reason));
                    var request = new EffectInteractionSpec
                    {
                        InteractionTypeId = PlacementInteractionType, AnsweringPlayerId = context.Node.PlayerId,
                        Visibility = "owner", PromptKey = "facility.build.place_paid", AnswerSchema = "candidate_id",
                        MinSelections = 1, MaxSelections = 1, AllowDecline = false,
                        PromptParameters = context.Node.NormalizedArguments.Clone()
                    };
                    for (var index = 0; index < BuildFacilityService.CityBoardSlotCount; index++)
                        if (service.ValidatePaidPlacement(context.State, context.Node.PlayerId, facilityId, index).IsValid)
                            request.CandidateIds.Add(index.ToString(CultureInfo.InvariantCulture));
                    // FlowStage 随请求一起持久化，恢复时只放置，不重复扣费或补牌。
                    return EffectStepResult.Continue("awaiting_placement").AddInteraction(request);
                }
                else result = reserve
                    ? service.BuildReserveForFree(context.State, context.Node.PlayerId, facilityId, slot)
                    : service.BuildForEffectTree(context.State, context.Node.PlayerId, facilityId, slot, payment);
                if (!result.Succeeded) return EffectStepResult.Failed(result.Validation.ErrorCode.ToString(), NormalizedValue.CreateString(result.Validation.Reason));
                if (!reserve && ReadBool(context.Node.NormalizedArguments, "consumeMainAction", true))
                {
                    new MainActionBudgetService().SpendCompletedMainAction(context.State, context.Node.PlayerId, YC.Domain.Rules.MainActionBudgetService.Build);
                }
                FacilityPlacement placement = null;
                for (int i = 0; i < context.State.Map.Facilities.Count; i++)
                    if (context.State.Map.Facilities[i] != null && context.State.Map.Facilities[i].PlayerId == context.Node.PlayerId && context.State.Map.Facilities[i].CityBoardSlotIndex == slot)
                        placement = context.State.Map.Facilities[i];
                var step = EffectStepResult.Continue("awaiting_entry");
                if (!reserve && placement != null && result.Facility.HasEntryEffect)
                    step.AddChild(FacilityEntryEffectSpecFactory.Activate(context.Node.PlayerId, result.Facility.FacilityId, placement.ContentInstanceId, slot, "facility.build.effect"));
                if (placement == null || reserve || !result.Facility.HasEntryEffect) return EffectStepResult.Completed(NormalizedValue.CreateString(result.Facility.FacilityId));
                return step;
            }

            if (context.Node.FlowStage == "awaiting_entry")
            {
                for (int i = 0; i < context.ChildNodes.Count; i++) if (!IsTerminal(context.ChildNodes[i].Status)) return EffectStepResult.NoProgress("额外建设的入场效果尚未结束。");
                return context.ChildNodes.Count > 0 && context.ChildNodes[0].Status != EffectNodeStatus.Completed
                    ? EffectStepResult.Failed("additional_build_entry_failed")
                    : EffectStepResult.Completed(NormalizedValue.CreateString(facilityId));
            }
            return EffectStepResult.Failed("invalid_build_effect_stage");
        }

        private static EffectStepResult PayEntityCost(EffectExecutionContext context)
        {
            var preparation = context.Node.Payment?.Preparation;
            if (preparation != null)
            {
                if (preparation.IsCancelled || !ResourcePaymentPreparationService.TryQuotePreparation(context.State, context.Node, out var preparedCost, out var reason, context.Registry))
                    return EffectStepResult.Failed("payment_preparation_source_changed");
                return ResourceEffectExecutor.ExecutePayment(context, preparedCost, Object("paid", NormalizedValue.CreateBoolean(true)));
            }
            var owner = context.State.EffectRuntime.EffectNodes.Find(node => node.EffectId == context.Node.ParentEffectId);
            if (owner?.EffectTypeId == FacilityEntryEffectTypeIds.Build && Text(owner.NormalizedArguments, "expectedSourceZoneId").Length > 0)
            {
                var frozen = owner.NestedEffects.FirstOrDefault();
                var selector = Value(frozen?.NormalizedArguments, "selector");
                var ids = Value(selector, "itemIds");
                string expectedSource = Text(Value(selector, "expectedSource"), "zoneId");
                if (!ItemMovementV4.IsV4(frozen?.EffectTypeId, frozen?.NormalizedArguments) ||
                    Text(selector, "mode") != "explicit" || expectedSource != Text(owner.NormalizedArguments, "expectedSourceZoneId") ||
                    ids?.Kind != NormalizedValueKind.Array || ids.Items.Count != 1 || ids.Items[0].StringValue != Text(owner.NormalizedArguments, "facilityId")) return EffectStepResult.Failed("source_zone_changed");
                if (!ValidFrozenTake(context.State, owner, expectedSource, ids.Items[0].StringValue)) return EffectStepResult.Failed("source_zone_changed");
                var item = context.State.ItemZones.Items.Find(value => value.ItemId == ids.Items[0].StringValue);
                if (item?.ZoneId != expectedSource || item.DefinitionId != Text(context.Node.NormalizedArguments, "facilityId")) return EffectStepResult.Failed("source_zone_changed");
                var facts = FacilityBuildJournal.Read(owner);
                if (facts != null)
                {
                    try { context.Registry.FacilityBuildQueries.AuthorizeSource(context.State, owner.PlayerId, item.ItemId,
                        Text(facts.Data, "sourceKind"), owner.EffectId, Text(facts.Data, "sourceKey")); }
                    catch (InvalidOperationException e) when (e.Message == "invalid_build_source") { return EffectStepResult.Failed("source_zone_changed"); }
                    if (context.Registry.FacilityBuildQueries.ResolveSlots(context.State, owner.PlayerId, item.ItemId, owner.EffectId).Count == 0)
                        return EffectStepResult.Failed("invalid_build_slot");
                    var built = context.Registry.FacilityBuildQueries.ResolveBuiltFacts(context.State, owner.PlayerId, owner.EffectId);
                    if (FacilityCardDatabase.PlayerHasBuiltUniqueFacilityForInstances(context.State, context.State.FindPlayer(owner.PlayerId),
                        FacilityCardDatabase.Get(context.State, item.DefinitionId), built.ItemIds)) return EffectStepResult.Failed("unique_facility_changed");
                }
                else
                {
                    var source = context.State.ItemZones.Zones.Find(zone => zone.ZoneId == item.ZoneId);
                    if (source?.TemplateId == "core.zone.card_facility_storage" && !FacilityBuildCandidateQuery.IsActiveStoredFacility(context.State, source, owner.PlayerId)) return EffectStepResult.Failed("source_zone_changed");
                }
            }
            var definition = FacilityCardDatabase.Get(context.State, Text(context.Node.NormalizedArguments, "facilityId"));
            var player = context.State.FindPlayer(context.Node.PlayerId);
            if (definition == null || player == null) return EffectStepResult.Failed("invalid_build_target");
            var bound = Value(context.Node.NormalizedArguments, "maxGoldVoucherCost");
            if (bound != null && (bound.Kind != NormalizedValueKind.Integer || bound.IntegerValue < 0 || definition.GoldVoucherCost > bound.IntegerValue)) return EffectStepResult.Failed("facility_cost_above_limit");
            string mode = Text(context.Node.NormalizedArguments, "paymentMode");
            var cost = mode == BuildFacilityService.PaymentModeFree ? new ResourceSet() : mode == BuildFacilityService.PaymentModeGold ? new ResourceSet { GoldVoucher = definition.GoldVoucherCost } : new FacilityBuildCostService().GetEffectiveResourceCostForInstances(context.State, player, definition,
                context.Registry.FacilityBuildQueries.ResolveBuiltFacts(context.State, player.PlayerId, owner?.EffectId ?? context.Node.EffectId).ItemIds);
            if (mode == "resources") FacilityBuildContract.ApplyDiscount(cost, owner);
            return ResourceEffectExecutor.ExecutePayment(context, cost, Object("paid", NormalizedValue.CreateBoolean(true)));
        }
        private static EffectStepResult ExecuteEntity(EffectExecutionContext context)
        {
            var state = context.State;
            var node = context.Node;
            var queries = context.Registry.FacilityBuildQueries;
            var service = BuildFacilityService.CreateForEffectTree().UseQueries(queries);
            if (node.PendingOutcome != EffectPendingOutcome.None) return EffectStepResult.Completed(node.NormalizedResult);
            var failedBuildChild = context.ChildNodes.FirstOrDefault(child =>
                child.Status == EffectNodeStatus.Failed &&
                !(node.FlowStage == "awaiting_entry" &&
                  child.EffectTypeId != FacilityEntryEffectTypeIds.Activate &&
                  FacilityEntryEffectExecutor.IsBenignEntrySubtreeFailure(state, child)));
            if (failedBuildChild != null)
                throw new InvalidOperationException("entity_build_child_failed:" + failedBuildChild.EffectTypeId + ":" + failedBuildChild.FailureReason);
            var query = new ItemZoneQuery();
            string stage = node.FlowStage;
            int slot = Number(node.NormalizedArguments, "cityBoardSlotIndex", -1);
            string preparedId = Text(node.NormalizedArguments, "preparedPaymentOwnerEffectId");
            var preparedPayment = preparedId.Length == 0 ? null : state.EffectRuntime.EffectNodes.Find(value => value.EffectId == preparedId);
            if (preparedId.Length > 0 && (preparedPayment?.Payment?.Preparation?.PromotedActionEffectId != node.EffectId ||
                !preparedPayment.Payment.IsCommitted || preparedPayment.Payment.Preparation.ActionKind != "build" ||
                preparedPayment.Payment.Preparation.TargetId != Text(node.NormalizedArguments, "facilityId")))
                throw new InvalidOperationException("payment_preparation_context_invalid");
            EffectStepResult RejectInitial(string reason)
            {
                if(preparedPayment?.Payment?.IsCommitted==true) throw new InvalidOperationException("paid_build_precondition_failed:"+reason);
                return EffectStepResult.Failed(reason);
            }
            if (stage.Length == 0)
            {
                string requested = Text(node.NormalizedArguments, "facilityInstanceId", Text(node.NormalizedArguments, "facilityId"));
                var item = query.FindItem(state, requested);
                if (item == null)
                {
                    if (FacilityBuildContract.IsV3(node.NormalizedArguments)) return RejectInitial("facility_instance_required");
                    var matches = state.ItemZones.Items.Where(value => value.DefinitionId == requested && FacilityLayerQuery.IsSupplyTop(state, value.ItemId)).ToList();
                    if (matches.Count != 1) return RejectInitial("facility_instance_required");
                    item = matches[0];
                }
                var source = query.FindZone(state, item.ZoneId);
                string expectedSource = Text(node.NormalizedArguments, "expectedSourceZoneId");
                if (expectedSource.Length > 0 && item.ZoneId != expectedSource) return RejectInitial("source_zone_changed");
                bool reserve = ReadBool(node.NormalizedArguments, "reserveForFree", false);
                if(!reserve && ReadBool(node.NormalizedArguments,"consumeMainAction",true) && !new MainActionBudgetService().ValidateCanSpend(state,node.PlayerId,YC.Domain.Rules.MainActionBudgetService.Build).IsValid) return RejectInitial("main_action_budget_unavailable");
                string sourceKind = Text(node.NormalizedArguments, "sourceKind", reserve ? "reserve" : "supply");
                FacilityBuildSourceAuthorization authorization;
                try { authorization = queries.AuthorizeSource(state, node.PlayerId, item.ItemId, sourceKind, node.EffectId, Text(node.NormalizedArguments, "sourceKey")); }
                catch (InvalidOperationException e) when (e.Message == "invalid_build_source") { return RejectInitial(e.Message); }
                var definition = FacilityCardDatabase.Get(state, item.DefinitionId);
                var built = queries.ResolveBuiltFacts(state, node.PlayerId, node.EffectId);
                var slots = queries.ResolveSlots(state, node.PlayerId, item.ItemId, node.EffectId);
                if (FacilityCardDatabase.PlayerHasBuiltUniqueFacilityForInstances(state, state.FindPlayer(node.PlayerId), definition, built.ItemIds) ||
                    slots.Count == 0 || slot >= 0 && !slots.Any(c => c.SlotIndex == slot)) return RejectInitial("invalid_build_slot");
                if (slot >= 0)
                {
                    var candidate = slots.Single(c => c.SlotIndex == slot);
                    var observed = Value(node.NormalizedArguments, "slotObservation");
                    if (FacilityBuildContract.IsV3(node.NormalizedArguments))
                    {
                        observed = FacilityBuildJournal.EncodeSlot(candidate);
                        Set(node, "explicitSlotObservation", observed);
                    }
                    if (candidate.IsOverlay && observed == null) return RejectInitial("facility_slot_observation_required");
                    if (observed != null) queries.RevalidateSlot(state, FacilityBuildJournal.DecodeSlot(observed), node.EffectId);
                }
                var bound = Value(node.NormalizedArguments, "maxGoldVoucherCost");
                if (bound != null && (bound.Kind != NormalizedValueKind.Integer || bound.IntegerValue < 0 || definition.GoldVoucherCost > bound.IntegerValue))
                    return RejectInitial("facility_cost_above_limit");
                var resources = new FacilityBuildCostService().GetEffectiveResourceCostForInstances(state, state.FindPlayer(node.PlayerId), definition, built.ItemIds);
                FacilityBuildContract.ApplyDiscount(resources, node);
                string requestedMode = Text(node.NormalizedArguments, "paymentMode", "auto");
                bool free = requestedMode == BuildFacilityService.PaymentModeFree || reserve;
                bool canPayResources = queries.CanPayBuildCost(state, node, item.ItemId, resources);
                string mode = free ? BuildFacilityService.PaymentModeFree : preparedPayment != null ? requestedMode :
                    (requestedMode == BuildFacilityService.PaymentModeResources || requestedMode == BuildFacilityService.PaymentModeAuto) && canPayResources ? BuildFacilityService.PaymentModeResources :
                    requestedMode == BuildFacilityService.PaymentModeResources ? "" :
                    FacilityBuildContract.HasPaymentOptions(node) && queries.CanPayBuildCost(state, node, item.ItemId,
                        new ResourceSet { GoldVoucher = definition.GoldVoucherCost }, "gold") ? BuildFacilityService.PaymentModeGold :
                    BuildFacilityService.ResolvePaymentMode(state, state.FindPlayer(node.PlayerId), definition, resources, requestedMode);
                if (mode.Length == 0) return RejectInitial("insufficient_resources");
                var declaration = new CardZoneDefinition { LocalZoneId = "build_pending", ZoneTemplateId = "core.zone.effect_staging",
                    AcceptedItemKinds = new System.Collections.Generic.List<ItemPhysicalKind> { ItemPhysicalKind.Card },
                    AcceptedTypeIds = new System.Collections.Generic.List<string> { "core.facility_card" }, CapacityPolicy = "bounded", Capacity = 1,
                    OrderingKind = ZoneOrderingKind.Unordered, EntryPolicyId = "core.explicit_transfer", ExitPolicyId = "core.explicit_transfer",
                    CarrierExitPolicyId = "core.preserve_contents", VisibilityPolicyId = ItemZoneVisibility.Owner };
                if (!new ItemZoneStateFactory().TryCreateEffectStaging(state, node.EffectId, declaration, out string staging, out string reason))
                    throw new InvalidOperationException(reason);
                node = context.Node;
                var transfer = new ItemTransferRequest { ItemIds = new System.Collections.Generic.List<string> { item.ItemId },
                    ExecutingPlayerId = node.PlayerId, ExpectedSource = new ItemPositionRef { ZoneId = item.ZoneId },
                    Destination = new ZoneRef { ZoneId = staging }, RequiredCount = 1, InsertionKind = "unordered", OperationProfileId = "core.facility_card_transfer" };
                var validation = new ItemTransferService().Validate(state, transfer);
                if (!validation.IsValid) return RejectInitial(validation.ReasonCode);
                Set(node, "selectedItemIds", Strings(new[] { item.ItemId }));
                Set(node, "originalSupplySlotZoneId", NormalizedValue.CreateString(source.TemplateId == FacilityLayerQuery.SupplyTemplate ? source.ZoneId : ""));
                Set(node, "paid", NormalizedValue.CreateBoolean(false)); Set(node, "refilled", NormalizedValue.CreateBoolean(false));
                FacilityBuildJournal.Start(context, authorization, definition.HasEntryEffect && !ReadBool(node.NormalizedArguments, "suppressEntry", false));
                node = context.Node;
                node.NestedGroupSizes = new System.Collections.Generic.List<int> { 1 };
                node.NestedEffects = new System.Collections.Generic.List<EffectSpecRuntimeState> {
                    ItemMovementV4.TransferSpec(node.PlayerId, new[] { item.ItemId }, item.ZoneId, staging, "unordered", 1).ToRuntimeState() };
                var paymentArgs = Object("facilityId", NormalizedValue.CreateString(item.DefinitionId), "paymentMode", NormalizedValue.CreateString(mode),
                    "paymentProtocolVersion",NormalizedValue.CreateInteger(2));
                if (bound != null) { paymentArgs.Properties.Add(new NormalizedValueEntry { Name = "maxGoldVoucherCost", Value = bound.Clone() }); paymentArgs.Properties.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name)); }
                var payStep = EffectStepResult.Continue("pay");
                if (preparedPayment == null && !free) payStep.AddChild(EffectSpec.Create(PaymentTypeId, paymentArgs, node.PlayerId));
                return payStep;
            }
            string selected = Value(node.ContinuationData, "selectedItemIds")?.Items.FirstOrDefault()?.StringValue;
            var selectedItem = query.FindItem(state, selected);
            var facts = FacilityBuildJournal.Read(node);
            if (selectedItem == null || facts == null) throw new InvalidOperationException("entity_build_state_invalid");
            var facility = FacilityCardDatabase.Get(state, selectedItem.DefinitionId);
            if (stage == "pay")
            {
                Set(node, "paid", NormalizedValue.CreateBoolean(true));
                string expected = Text(Value(Value(node.NestedEffects.First().NormalizedArguments, "selector"), "expectedSource"), "zoneId");
                if (selectedItem.ZoneId != expected) throw new InvalidOperationException("paid_build_source_changed");
                // 已付后的取牌失败是故障，不能转取另一个同名实例。
                queries.AuthorizeSource(state, node.PlayerId, selected, Text(facts.Data, "sourceKind"), node.EffectId, Text(facts.Data, "sourceKey"));
                return EffectStepResult.Continue("take").AddChild(EffectRegistry.FromRuntimeSpec(node.NestedEffects[0]));
            }
            if (stage == "take")
            {
                string original = Text(node.ContinuationData, "originalSupplySlotZoneId");
                var step = EffectStepResult.Continue("refill");
                if (original.Length > 0 && query.GetItemIds(state, original).Count == 0) step.AddChild(RefillSpec(node.PlayerId, original));
                return step;
            }
            if (stage == "refill" || stage == "awaiting_placement")
            {
                if (stage == "refill") Set(node, "refilled", NormalizedValue.CreateBoolean(true));
                var available = queries.ResolveSlots(state, node.PlayerId, selected, node.EffectId);
                if (available.Count == 0) throw new InvalidOperationException("paid_build_no_legal_placement");
                if (stage == "awaiting_placement")
                {
                    if (!FacilityPlacementObservations.TryValidateState(state, node, out string observationDiagnostic))
                        throw new InvalidOperationException(observationDiagnostic);
                    if (!int.TryParse(Answer(context), NumberStyles.None, CultureInfo.InvariantCulture, out slot))
                        return AwaitLayeredPlacement(context, available, facility);
                    var saved = Value(node.ContinuationData, "placementCandidates")?.Items.SingleOrDefault(v => Number(v, "slotIndex", -1) == slot);
                    if (saved == null) return AwaitLayeredPlacement(context, available, facility);
                    if (Number(saved, "protocolVersion") == PlacementObservationProtocolVersion)
                    {
                        int observedRevision = Number(saved, "stateRevision", -1);
                        var current = available.SingleOrDefault(candidate => candidate.SlotIndex == slot);
                        if (saved.Properties.Count != 4 || Value(saved, "slotIndex")?.Kind != NormalizedValueKind.Integer ||
                            observedRevision < 0 || current == null ||
                            Text(saved, "observationDigest") != PlacementObservationDigest(current, observedRevision))
                            return AwaitLayeredPlacement(context, available, facility).AddLog(new EffectLogEntrySpec {
                                PlayerId = node.PlayerId, Message = FacilityPlacementObservations.Changed });
                    }
                    else if (Number(saved, "protocolVersion") == 1)
                    {
                        try { queries.RevalidateSlot(state, FacilityBuildJournal.DecodeSlot(saved), node.EffectId); }
                        catch (InvalidOperationException) { return AwaitLayeredPlacement(context, available, facility); }
                    }
                    else return AwaitLayeredPlacement(context, available, facility);
                }
                else if (slot < 0) return AwaitLayeredPlacement(context, available, facility);
                var chosen = available.SingleOrDefault(c => c.SlotIndex == slot);
                if (chosen == null) return AwaitLayeredPlacement(context, available, facility);
                var declaredObservation = FacilityBuildContract.IsV3(node.NormalizedArguments)
                    ? Value(node.ContinuationData, "explicitSlotObservation") : Value(node.NormalizedArguments, "slotObservation");
                if (stage == "refill" && declaredObservation != null)
                    queries.RevalidateSlot(state, FacilityBuildJournal.DecodeSlot(declaredObservation), node.EffectId);
                // 已选择的完整事实写入BuildJournal；其余候选观察不再重复占用ContinuationData预算。
                node.ContinuationData.Properties.RemoveAll(entry => entry.Name == "placementCandidates");
                FacilityBuildJournal.SelectSlot(node, chosen);
                var cell = FacilityLayerQuery.ResolveCell(state, node.PlayerId, slot);
                var legs = new System.Collections.Generic.List<ItemTransferRequest>();
                if (chosen.IsOverlay) legs.Add(new ItemTransferRequest { ExecutingPlayerId = node.PlayerId,
                    ItemIds = new System.Collections.Generic.List<string> { chosen.ExpectedTopItemId }, RequiredCount = 1,
                    ExpectedSource = new ItemPositionRef { ZoneId = cell.CellZoneId }, Destination = new ZoneRef { ZoneId = cell.CoveredZoneId },
                    InsertionKind = "top", OperationProfileId = "core.facility_card_transfer" });
                legs.Add(new ItemTransferRequest { ExecutingPlayerId = node.PlayerId, ItemIds = new System.Collections.Generic.List<string> { selected },
                    RequiredCount = 1, ExpectedSource = new ItemPositionRef { ZoneId = selectedItem.ZoneId },
                    Destination = new ZoneRef { ZoneId = cell.CellZoneId }, InsertionKind = "unordered", OperationProfileId = "core.facility_card_transfer" });
                return EffectStepResult.Continue("place").AddChild(FacilityPlacementMovement.Create(state,node.PlayerId,legs));
            }
            if (stage == "place")
            {
                if (!FacilityLayerQuery.IsDirectTop(state, selected, node.PlayerId)) throw new InvalidOperationException("facility_build_placement_missing");
                FacilityBuildJournal.RecordScore(context);
                FacilityInstanceStateService.EnsureIdentity(state, state.Map.Facilities.Single(p => p.ContentInstanceId == selected));
                state.FindPlayer(node.PlayerId).Score += facility.Score;
                return EffectStepResult.Continue("score");
            }
            if (stage == "score")
            {
                if (ReadBool(node.NormalizedArguments, "consumeMainAction", true) && !ReadBool(node.NormalizedArguments, "reserveForFree", false))
                    new MainActionBudgetService().SpendCompletedMainAction(state, node.PlayerId, YC.Domain.Rules.MainActionBudgetService.Build);
                var step = EffectStepResult.Continue("awaiting_entry").AddEventBeforeChildren(FacilityBuildJournal.PlacedEvent(context));
                if (facts.EntryRequired) step.AddChild(FacilityEntryEffectSpecFactory.Activate(node.PlayerId, facility.FacilityId, selected,
                    FacilityLayerQuery.CitySlot(state, selected), node.SourceId));
                return step;
            }
            if (stage == "awaiting_entry")
            {
                if (!facts.AssemblyCommitted) throw new InvalidOperationException("facility_build_assembly_not_recorded");
                return EffectStepResult.Completed(NormalizedValue.CreateString(facility.FacilityId));
            }
            throw new InvalidOperationException("entity_build_stage_invalid");
        }
        private static EffectStepResult AwaitLayeredPlacement(EffectExecutionContext context,
            System.Collections.Generic.IReadOnlyList<FacilityBuildSlotCandidate> candidates, FacilityCardDefinition facility)
        {
            if (candidates.Count == 0) throw new InvalidOperationException("paid_build_no_legal_placement");
            // 原完整单项编码保留在摘要和最终选中事实中，12槽候选只保存有界观察，不能扩大128预算。
            var values = candidates.Select(candidate => Object("protocolVersion", NormalizedValue.CreateInteger(PlacementObservationProtocolVersion),
                "slotIndex", NormalizedValue.CreateInteger(candidate.SlotIndex), "stateRevision", NormalizedValue.CreateInteger(candidate.StateRevision),
                "observationDigest", NormalizedValue.CreateString(PlacementObservationDigest(candidate, candidate.StateRevision)))).ToList();
            Set(context.Node, "placementCandidates", NormalizedValue.CreateArray(values));
            var request = new EffectInteractionSpec { InteractionTypeId = PlacementInteractionType,
                AnsweringPlayerId = context.Node.PlayerId, Visibility = "owner", PromptKey = "facility.build.place_paid",
                AnswerSchema = "candidate_id", MinSelections = 1, MaxSelections = 1, AllowDecline = false,
                PromptParameters = Object("facilityId", NormalizedValue.CreateString(facility.FacilityId),
                    "facilityItemId", NormalizedValue.CreateString(Value(context.Node.ContinuationData, "selectedItemIds").Items[0].StringValue),
                    "candidateSlots", NormalizedValue.CreateArray(values)) };
            var preparationOwner = context.State.EffectRuntime.EffectNodes.Find(n => n.EffectId == context.Node.ParentEffectId);
            if (preparationOwner != null && FacilityBuildContract.IsExplicitAuto(preparationOwner.NormalizedArguments))
            {
                request.PromptParameters.Properties.Add(new NormalizedValueEntry { Name = "fixedFacilityId",
                    Value = Value(preparationOwner.NormalizedArguments, "facilityId").Clone() });
                request.PromptParameters.Properties.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            }
            request.CandidateIds.AddRange(candidates.Select(c => c.SlotIndex.ToString(CultureInfo.InvariantCulture)));
            return EffectStepResult.Continue("awaiting_placement").AddInteraction(PrepareInteraction(context, request));
        }

        internal static string PlacementObservationDigest(FacilityBuildSlotCandidate candidate, int observedRevision)
        {
            var complete = FacilityBuildJournal.EncodeSlot(candidate);
            // 答案提交会推进修订；其他完整字段必须仍与原观察一致。
            complete.Properties.Single(entry => entry.Name == "stateRevision").Value = NormalizedValue.CreateInteger(observedRevision);
            return StableIdFactory.Create("facility_slot_observation.v2", complete.ToDeterministicString());
        }

        private static string ValidateSpec(EffectSpec spec)
        {
            if (FacilityBuildContract.IsV3(spec?.NormalizedArguments)) return FacilityBuildContract.ValidateSpec(spec);
            if (new[] { "allowDecline", "effectId", "includeStoredFacilities", "excludeRainbow" }.Any(k => Value(spec?.NormalizedArguments, k) != null))
                return "build_contract_version_required";
            return spec == null || string.IsNullOrEmpty(ReadString(spec.NormalizedArguments, "facilityId", string.Empty))
                ? "设施建设 Effect 必须提供 facilityId。" : string.Empty;
        }

        private static bool IsTerminal(EffectNodeStatus status)
        {
            return status == EffectNodeStatus.Completed || status == EffectNodeStatus.Failed || status == EffectNodeStatus.Faulted;
        }

        private static string ReadString(NormalizedValue value, string name, string fallback)
        {
            NormalizedValue item;
            return TryGet(value, name, out item) && item != null && item.Kind == NormalizedValueKind.String
                ? item.StringValue ?? fallback : fallback;
        }

        private static int ReadInt(NormalizedValue value, string name, int fallback)
        {
            NormalizedValue item;
            return TryGet(value, name, out item) && item != null && item.Kind == NormalizedValueKind.Integer
                ? (int)item.IntegerValue : fallback;
        }

        private static bool ReadBool(NormalizedValue value, string name, bool fallback)
        {
            NormalizedValue item;
            return TryGet(value, name, out item) && item != null && item.Kind == NormalizedValueKind.Boolean
                ? item.BooleanValue : fallback;
        }

        private static bool TryGet(NormalizedValue value, string name, out NormalizedValue item)
        {
            if (value != null && value.Kind == NormalizedValueKind.Object && value.Properties != null)
            {
                for (int i = 0; i < value.Properties.Count; i++)
                {
                    NormalizedValueEntry entry = value.Properties[i];
                    if (entry != null && entry.Name == name)
                    {
                        item = entry.Value;
                        return true;
                    }
                }
            }
            item = null;
            return false;
        }
    }
}
