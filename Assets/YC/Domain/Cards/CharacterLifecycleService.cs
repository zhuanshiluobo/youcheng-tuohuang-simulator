using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using YC.Domain.Effects;
using YC.Domain.Items;
using YC.Domain.Influence;
using YC.Domain.Rules;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Domain.Cards
{
    // 只绑定真实持续订阅产生的响应根；不把历史激活节点或Lua载荷单独当成授权。
    [Serializable] public sealed class PersistentSourceFactsBinding
    {
        public int ProtocolVersion = 1;
        public AbilitySourceRef SourceRef;
        public string ContentPackHash = "", TriggerEventId = "", SubscriptionId = "", HandlerId = "", HandlerHash = "", HandlerVersion = "";
        public string ActivationEffectId = "", UseId = "";
        public string SourceDigest = "";
    }
    /// <summary>真实角色区域、使用上下文及结束策略。所有变更只作用于内核工作副本。</summary>
    public sealed class CharacterLifecycleService
    {
        public const string DefinitionVersion = "2.0.0";
        public const string ActionArgumentProtocolVersion = "1.0.0";
        public static string NormalizeActionArguments(NormalizedValue input, out NormalizedValue normalized)
        {
            normalized = null;
            if (input?.Kind != NormalizedValueKind.Object || !input.IsValid() || input.Properties.Any(p => !new[] { "mode", "order", "offerSecondEffect" }.Contains(p.Name))) return "character_arguments_invalid";
            if (input.Properties.Any(p => p.Value.Kind != (p.Name == "offerSecondEffect" ? NormalizedValueKind.Boolean : NormalizedValueKind.String))) return "character_argument_type_invalid";
            string mode = Text(input, "mode"), order = Text(input, "order");
            if (mode.Length > 0 && !new[] { "strategy", "tactic", "both" }.Contains(mode)) return "character_mode_invalid";
            if (mode == "both" ? !new[] { "strategy-first", "tactic-first" }.Contains(order) : order.Length > 0) return "character_order_invalid";
            normalized = Object("mode", NormalizedValue.CreateString(mode), "order", NormalizedValue.CreateString(order), "offerSecondEffect", NormalizedValue.CreateBoolean(Flag(input, "offerSecondEffect")));
            return "";
        }
        public const string UseStartingEvent = "CharacterUseStarting";
        public const string UseTypeId = "character.use";
        public const string QuickActionTypeId = "character.quick_action";
        public const string SecondModeInteractionTypeId = "character.use.second_mode";
        public const string FinishChoiceId = "finish", CancelChoiceId = "cancel";
        public const string ModeStoppedReason = "character_mode_stopped";
        public const string StoppedUseKey = "stoppedCharacterUseId";
        public const string ConsumeSourceTypeId = "character.consume_double_use_source";
        public const string ModeInteractionTypeId = "character.use.mode", OrderInteractionTypeId = "character.use.order";
        public const string DeferredDependencyStage = "awaiting_deferred_dependencies";
        private const string DeferredResumeStageKey = "deferredResumeStage";
        public static string GetResumableFlowStage(EffectNodeRuntimeState node) =>
            node.FlowStage == DeferredDependencyStage ? Value(node.ContinuationData, DeferredResumeStageKey)?.Kind == NormalizedValueKind.String
                ? Text(node.ContinuationData, DeferredResumeStageKey) : "deferred_resume_stage_invalid" : node.FlowStage;
        public static void ResumeDeferredDependencies(EffectExecutionContext context)
        {
            if (context.Node.FlowStage != DeferredDependencyStage) return;
            var resume = Value(context.Node.ContinuationData, DeferredResumeStageKey);
            if (resume?.Kind != NormalizedValueKind.String) throw new InvalidOperationException("deferred_resume_stage_missing");
            context.Node.FlowStage = resume.StringValue;
            context.Node.ContinuationData.Properties.RemoveAll(entry => entry.Name == DeferredResumeStageKey);
        }
        public static bool TryAwaitDeferredDependencies(EffectExecutionContext context, params DeferredDependencyQuery[] queries)
        {
            var dependencies = new List<DeferredResponseDependency>();
            foreach (var query in queries)
            {
                query.OwnerEffectId = context.Node.EffectId;
                dependencies.AddRange(EffectTreeExecutor.GetDeferredResponseDependencies(context.State, query));
            }
            var unique = dependencies.GroupBy(value => value.DeferredResponseId, StringComparer.Ordinal).Select(group => group.First()).ToList();
            if (unique.Count == 0 || !context.TryAttachDeferredResponseDependenciesOnWorking(unique)) return false;
            Set(context.Node, DeferredResumeStageKey, NormalizedValue.CreateString(context.Node.FlowStage ?? string.Empty));
            return true;
        }
        public static bool TryAwaitCardMoves(EffectExecutionContext context, IEnumerable<string> itemIds, string destinationZoneId)
        {
            var queries = CardMoveDependencyQueries(context.State, itemIds, destinationZoneId).ToArray();
            return TryAwaitDeferredDependencies(context, queries);
        }
        private static IEnumerable<DeferredDependencyQuery> CardMoveDependencyQueries(GameState state, IEnumerable<string> itemIds, string destinationZoneId)
        {
            var destination = state.ItemZones.Zones.Find(zone => zone.ZoneId == destinationZoneId);
            foreach (string id in itemIds.Distinct(StringComparer.Ordinal))
            {
                var item = state.ItemZones.Items.Find(value => value.ItemId == id);
                if (item == null || destination == null || item.ZoneId == destinationZoneId) continue;
                yield return new DeferredDependencyQuery { DependencyKind = DeferredDependencyKind.ExactItemUse, ItemIds = new List<string> { id } };
                bool remains = (destination.TemplateId == "core.zone.character_covered" || destination.TemplateId == "core.zone.character_persistent") &&
                    destination.OwnerPlayerId == item.ControllerSubject.PlayerId;
                if (!remains) yield return new DeferredDependencyQuery { DependencyKind = DeferredDependencyKind.CarrierExit, SourceCardInstanceId = id };
            }
        }
        public static EffectStepResult DeferredDependencyWait() => EffectStepResult.Continue(DeferredDependencyStage);
        public static bool TryAwaitEmptyCarrierExits(EffectExecutionContext context, IEnumerable<string> sourceZoneIds, IEnumerable<string> leavingItemIds)
        {
            var leaving = new HashSet<string>(leavingItemIds, StringComparer.Ordinal);
            var queries = new List<DeferredDependencyQuery>();
            foreach (string id in sourceZoneIds.Distinct(StringComparer.Ordinal))
            {
                var zone = context.State.ItemZones.Zones.Find(value => value.ZoneId == id);
                if (zone?.ParentKind != ZoneParentKind.Item || zone.Configuration?.EmptyExitPolicyId != "core.discard_carrier_when_empty" ||
                    context.State.ItemZones.Items.Any(item => item.ZoneId == id && !leaving.Contains(item.ItemId))) continue;
                var card = context.State.ItemZones.Items.Find(item => item.ItemId == zone.ParentId);
                if (card != null && context.State.ItemZones.Zones.Any(value => value.ZoneId == card.ZoneId && value.TemplateId == "core.zone.character_persistent"))
                    queries.Add(new DeferredDependencyQuery { DependencyKind = DeferredDependencyKind.CarrierExit, SourceCardInstanceId = card.ItemId });
            }
            return TryAwaitDeferredDependencies(context, queries.ToArray());
        }
        public static void Register(EffectRegistry registry)
        {
            CharacterAbilityEffectExecutor.Register(registry);
            RegisterOnce(registry, UseTypeId, ExecuteUse, EffectExecutorKind.IntrinsicFlow);
            RegisterOnce(registry, QuickActionTypeId, ExecuteQuickAction, EffectExecutorKind.IntrinsicFlow);
            if (!registry.TryGet(ConsumeSourceTypeId, out _)) registry.Register(new EffectRegistration(ConsumeSourceTypeId,
                context => { ResumeDeferredDependencies(context); return CharacterDoubleUseConsumption.Execute(context); }, EffectExecutorKind.IntrinsicFlow, CharacterDoubleUseConsumption.DefinitionVersion));
            RegisterOnce(registry, LuaDomainEffectTypeIds.SetCharacterDoubleUseRule, SetDoubleUse);
            OperatorDispatchFlow.Register(registry);
        }
        private static void RegisterOnce(EffectRegistry registry, string id, Func<EffectExecutionContext, EffectStepResult> execute, EffectExecutorKind kind = EffectExecutorKind.Atomic)
        {
            if (!registry.TryGet(id, out _)) registry.Register(new EffectRegistration(id, context => { ResumeDeferredDependencies(context); return execute(context); }, kind, DefinitionVersion) {ExecutionDoesNotRetainState=id==UseTypeId || id==QuickActionTypeId});
        }
        public static int GetActionRoundSequence(GameState state)
        {
            if (state.Round < 1 || state.ActionRound != 1 && state.ActionRound != 2) throw new InvalidOperationException("action_round_invalid");
            return checked((state.Round - 1) * 2 + state.ActionRound);
        }
        public static CharacterCardDefinition GetDefinition(GameState state, string itemId)
        {
            var item = state.ItemZones.Items.Find(value => value.ItemId == itemId);
            return CharacterCardDatabase.Get(state, item == null ? itemId : item.DefinitionId);
        }
        public static CharacterAvailability GetAvailability(GameState state, int playerId, string itemId)
        {
            var item = state.ItemZones.Items.Find(value => value.ItemId == itemId);
            var slot = state.CharacterCoverSlots.Find(value => value.CardInstanceId == itemId);
            var zone = state.ItemZones.Zones.Find(value => value.ZoneId == item?.ZoneId);
            string reason = state.FindPlayer(playerId) == null ? "invalid_player" :
                item == null ? "unknown_item" : item.ControllerSubject.Kind != ItemSubjectKind.Player || item.ControllerSubject.PlayerId != playerId ? "not_current_holder" :
                state.Phase != GamePhase.ActionRound1 && state.Phase != GamePhase.ActionRound2 ? "wrong_phase" :
                state.CurrentPlayerId != playerId ? "not_current_player" : state.FindPlayer(playerId).CharacterCardLockedThisTurn ? "character_action_round_locked" :
                zone?.TemplateId != "core.zone.character_covered" || slot == null || slot.PlayerId != playerId || item.SlotId != slot.SlotId ? "character_not_covered" :
                !slot.AllowedActionRounds.Contains(state.ActionRound) ? "character_window_closed" :
                slot.BlockedActionRoundSequence >= GetActionRoundSequence(state) ? "character_instance_blocked" :
                state.CharacterUses.Any(use => !use.Finished && !use.SelectionCancelled && use.ExecutingPlayerId == playerId) ? "character_use_in_progress" :
                "";
            var result = new CharacterAvailability { ItemId = itemId, DefinitionId = item?.DefinitionId ?? "", ZoneId = item?.ZoneId ?? "", SlotId = item?.SlotId ?? "",
                ControllerPlayerId = item?.ControllerSubject.PlayerId ?? -1, BlockedActionRoundSequence = slot?.BlockedActionRoundSequence ?? 0, CanUse = reason.Length == 0, DisabledReasonCode = reason };
            var current = state.CharacterUses.LastOrDefault(use => use.CardInstanceId == itemId && use.ExecutingPlayerId == playerId && !use.Finished);
            if (current != null)
                foreach (var request in state.EffectRuntime.InteractionRequests.Where(value => value.Status == "open" && value.AnsweringPlayerId == playerId))
                    if (TryGetModeStopScope(state, playerId, current.UseId, request.GetStableInteractionId(), state.EffectRuntime.StateRevision, out _, out _))
                    { result.CanStopPendingMode = true; result.PendingUseId = current.UseId; result.PendingModeInteractionId = request.GetStableInteractionId(); break; }
            return result;
        }
        // 只穿过本模式主处理器、普通子式和本模式 continuation；外部事件响应整树保留。
        public static HashSet<string> GetModeOwnedEffects(GameState state, CharacterUseRuntimeState use, EffectNodeRuntimeState activation)
        {
            var owned = new HashSet<string>(StringComparer.Ordinal) { activation.EffectId };
            string ability = use != null
                ? use.Modes.Single(mode => mode.Mode == Text(activation.NormalizedArguments, "mode")).AbilityId
                : Text(activation.NormalizedArguments, "abilityId");
            var pending = new Queue<EffectNodeRuntimeState>(); pending.Enqueue(activation);
            while (pending.Count > 0)
            {
                var parent = pending.Dequeue();
                foreach (string id in parent.ChildEffectIds)
                {
                    var child = state.EffectRuntime.EffectNodes.Single(node => node.EffectId == id);
                    var receipt = state.EffectRuntime.DispatchReceipts.Find(value => value.AttachedEffectIds.Contains(id));
                    if (receipt != null)
                    {
                        var ruleEvent = state.EffectRuntime.RuleEvents.Find(value => value.EventId == receipt.EventId);
                        bool primary = parent.EffectId == activation.EffectId && ruleEvent?.EventType == CharacterAbilityEffectExecutor.CharacterEffectActivatedEventType &&
                            ruleEvent.RouteKey == ability && receipt.RouteTier == (int)EffectRouteTier.Targeted;
                        bool continuation = receipt.HandlerId == parent.ContinuationHandlerId && !string.IsNullOrEmpty(parent.ContinuationBindingId) &&
                            parent.ContinuationAbilityId == ability && receipt.AbilityId == ability &&
                            receipt.ContentInstanceId == parent.ContinuationContentInstanceId && receipt.RouteTier == (int)EffectRouteTier.Targeted;
                        if (!primary && !continuation) continue;
                    }
                    if (owned.Add(id)) pending.Enqueue(child);
                }
            }
            return owned;
        }
        public static bool TryGetModeStopScope(GameState state, int playerId, string useId, string interactionId, int expectedRevision,
            out EffectNodeRuntimeState activation, out HashSet<string> owned)
        {
            activation = null; owned = null;
            var runtime = state?.EffectRuntime;
            if (runtime == null || runtime.Status != EffectRuntimeStatus.Active || runtime.StateRevision != expectedRevision || state.CurrentPlayerId != playerId) return false;
            var use = state.CharacterUses.Find(value => value.UseId == useId);
            if (use == null || use.ExecutingPlayerId != playerId || use.Finished || use.SelectionProtocolVersion < 2 || use.ModeOrder.Count != 2 ||
                use.SkippedModes.Count != 0 || !use.CompletedModes.Contains(use.ModeOrder[0]) || use.CompletedModes.Contains(use.ModeOrder[1])) return false;
            var window = runtime.MainNodes.Find(value => value.NodeId == runtime.ActiveMainNodeId && value.NodeTypeId == RoundMainlineNodeTypeIds.PlayerActionWindow && value.PlayerId == playerId);
            var owner = runtime.EffectNodes.Find(value => value.EffectId == use.OwnerEffectId);
            var quick = runtime.EffectNodes.Find(value => value.EffectId == owner?.ParentEffectId && value.EffectTypeId == QuickActionTypeId);
            var outer = runtime.EffectNodes.Find(value => value.EffectId == quick?.ParentEffectId && value.EffectTypeId == AbilityActionExecutor.TypeId);
            if (window == null || quick == null || (outer?.ParentEffectId ?? quick.ParentEffectId) != window.ExecutionEffectId || owner.FlowStage != "resolving_modes") return false;
            var first = runtime.EffectNodes.Find(value => value.ParentEffectId == use.OwnerEffectId && value.EffectTypeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId && Text(value.NormalizedArguments, "mode") == use.ModeOrder[0]);
            if (first == null || first.Status != EffectNodeStatus.Completed && first.Status != EffectNodeStatus.Failed) return false;
            activation = runtime.EffectNodes.Find(value => value.ParentEffectId == use.OwnerEffectId && value.EffectTypeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId &&
                Text(value.NormalizedArguments, "useId") == useId && Text(value.NormalizedArguments, "mode") == use.ModeOrder[1]);
            if (activation == null || activation.Status == EffectNodeStatus.Completed || activation.Status == EffectNodeStatus.Failed || activation.Status == EffectNodeStatus.Faulted) return false;
            owned = GetModeOwnedEffects(state, use, activation);
            var scope = owned; string activationId = activation.EffectId;
            return runtime.InteractionRequests.Any(request => request.GetStableInteractionId() == interactionId && request.Status == "open" &&
                request.AnsweringPlayerId == playerId && scope.Contains(request.OwnerEffectId) && request.OwnerEffectId != activationId);
        }

        public static EffectSpec CreateUseSpec(int playerId, string cardInstanceId, string mode = "", string order = "")
        {
            var spec = EffectSpec.Create(UseTypeId, Object("cardInstanceId", NormalizedValue.CreateString(cardInstanceId), "mode", NormalizedValue.CreateString(mode), "effectOrder", NormalizedValue.CreateString(order)), playerId);
            spec.Visibility = GameStateVisibilityPolicy.Owner; return spec;
        }

        public static EffectSpec CreateQuickActionSpec(int playerId, string cardInstanceId, string mode = "", string order = "", bool offerSecondEffect = false)
        {
            var spec = CreateUseSpec(playerId, cardInstanceId, mode, order);
            spec.EffectTypeId = QuickActionTypeId;
            SetArgument(spec, "selectionProtocolVersion", NormalizedValue.CreateInteger(4));
            SetArgument(spec, "offerSecondEffect", NormalizedValue.CreateBoolean(offerSecondEffect));
            return spec;
        }
        private static void SetArgument(EffectSpec spec, string name, NormalizedValue value)
        {
            spec.NormalizedArguments.Properties.Add(new NormalizedValueEntry { Name = name, Value = value });
            spec.NormalizedArguments.Properties.Sort((left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
        }
        private static EffectStepResult ExecuteQuickAction(EffectExecutionContext context)
        {
            var node = context.Node;
            if (string.IsNullOrEmpty(node.FlowStage))
            {
                var spec = EffectSpec.Create(UseTypeId, GameStateCloneService.DeepClone(node.NormalizedArguments), node.PlayerId);
                spec.Visibility = GameStateVisibilityPolicy.Owner; spec.StableKey = "character_use";
                return EffectStepResult.Continue("awaiting_use").AddChild(spec);
            }
            if (node.FlowStage != "awaiting_use") throw new InvalidOperationException("character_quick_action_stage_invalid");
            var child = context.State.EffectRuntime.EffectNodes.Single(value => value.ParentEffectId == node.EffectId && value.EffectTypeId == UseTypeId);
            return child.Status == EffectNodeStatus.Failed ? EffectStepResult.Failed(child.FailureReason) :
                EffectStepResult.Completed(GameStateCloneService.DeepClone(child.NormalizedResult));
        }

        private static EffectStepResult ExecuteUse(EffectExecutionContext context)
        {
            context.Node.Visibility = GameStateVisibilityPolicy.Owner;
            var state = context.State; var node = context.Node;
            var use = state.CharacterUses.Find(value => value.OwnerEffectId == node.EffectId);
            if (use == null)
            {
                string id = Text(node.NormalizedArguments, "cardInstanceId");
                var available = GetAvailability(state, node.PlayerId, id);
                if (!available.CanUse) return EffectStepResult.Failed(available.DisabledReasonCode);
                var definition = GetDefinition(state, id);
                if (definition == null) return EffectStepResult.Failed("character_definition_missing");
                use = new CharacterUseRuntimeState { UseId = StableIdFactory.Create("character_use", node.EffectId), OwnerEffectId = node.EffectId,
                    CardInstanceId = id, ExecutingPlayerId = node.PlayerId, ActionRoundSequence = GetActionRoundSequence(state),
                    SelectionProtocolVersion = Number(node.NormalizedArguments, "selectionProtocolVersion") >= 2 ? Number(node.NormalizedArguments, "selectionProtocolVersion") : 1,
                    OfferSecondEffect = Value(node.NormalizedArguments, "offerSecondEffect")?.BooleanValue == true };
                foreach (string mode in new[] { "strategy", "tactic" })
                {
                    string ability = mode == "strategy" ? definition.StrategyAbilityId : definition.TacticAbilityId;
                    if (!context.Registry.CharacterActivationSubscriptions.TryGetValue(ability, out string subscription) || !context.Registry.HasEventHandler(subscription)) return EffectStepResult.Failed("character_ability_missing");
                    if (!context.Registry.CharacterAbilityContracts.TryGetValue(ability, out var configured)) return EffectStepResult.Failed("character_mode_contract_missing");
                    if (configured.Mode != mode || configured.AbilityId != ability || !new[] { "normal", "persistent", "one_shot" }.Contains(configured.SkillType)) return EffectStepResult.Failed("character_mode_contract_invalid");
                    var contract = GameStateCloneService.DeepClone(configured);
                    contract.Activated = false;
                    use.Modes.Add(contract);
                }
                use.DoubleUseGranted = state.CharacterActionRoundPermissions.Any(permission => permission.PlayerId == node.PlayerId && permission.ExpiresActionRoundSequence == use.ActionRoundSequence);
                use.CanOfferSecondEffect = use.SelectionProtocolVersion >= 2 && (use.DoubleUseGranted || state.StartPlayerId == node.PlayerId);
                state.CharacterUses.Add(use); Set(node, "currentUseId", NormalizedValue.CreateString(use.UseId));
                if (use.SelectionProtocolVersion >= 2) Set(node, "canOfferSecondEffect", NormalizedValue.CreateBoolean(use.CanOfferSecondEffect));
                if (context.Registry.HasEventSubscribers(UseStartingEvent))
                    return EffectStepResult.Continue("before_mode").AddEvent(new EffectEventRequest {
                        EventId = StableIdFactory.Create("event", node.EffectId, UseStartingEvent), EventType = UseStartingEvent,
                        SourceEffectId = node.EffectId, OwnerNodeId = node.EffectId, PlayerId = node.PlayerId, Visibility = GameStateVisibilityPolicy.Owner,
                        Payload = Object("useId", NormalizedValue.CreateString(use.UseId), "cardInstanceId", NormalizedValue.CreateString(id),
                            "canDoubleUse", NormalizedValue.CreateBoolean(CanSelectBoth(context, use))) });
            }
            if (node.FlowStage == "" || node.FlowStage == "before_mode")
            {
                EffectStepResult RejectMode(string reason)
                {
                    state.CharacterUses.Remove(use);
                    node.ContinuationData.Properties.RemoveAll(p => p.Name == "currentUseId" || p.Name == "canOfferSecondEffect" || p.Name == "doubleUseOverride");
                    return EffectStepResult.Failed(reason);
                }
                string selectedMode = Text(node.NormalizedArguments, "mode");
                if (selectedMode.Length > 0)
                {
                    if (selectedMode == "both")
                    {
                        if (!CanSelectBoth(context, use)) return RejectMode("character_double_use_not_granted");
                        use.DoubleUseGranted = true;
                        if (!SetOrder(use, Text(node.NormalizedArguments, "effectOrder"))) return RejectMode("character_order_invalid");
                    }
                    else if (selectedMode == "strategy" || selectedMode == "tactic") use.ModeOrder.Add(selectedMode);
                    else return RejectMode("character_mode_invalid");
                }
                return use.ModeOrder.Count > 0 ? StartNextMode(context, use) : ChooseMode(context, use);
            }
            if (use.Finished) return EffectStepResult.Completed(Object("useId", NormalizedValue.CreateString(use.UseId)));
            if (node.FlowStage == "awaiting_insertion")
            {
                if (!use.DoubleUseGranted) return ChooseMode(context, use);
                return ChooseOrder(context, use);
            }
            if (node.FlowStage == "choose_mode")
            {
                string selected = Answer(context);
                if (selected == CancelChoiceId) return CancelSelection(context, use);
                if (selected == "both" && CanSelectBoth(context, use)) { use.DoubleUseGranted = true; return ChooseOrder(context, use); }
                if (selected != "strategy" && selected != "tactic") return EffectStepResult.Failed("character_mode_invalid");
                use.ModeOrder = new List<string> { selected }; return StartNextMode(context, use);
            }
            if (node.FlowStage == "choose_order")
            {
                string selected = Answer(context);
                if (selected == CancelChoiceId) return CancelSelection(context, use);
                if (use.SelectionProtocolVersion >= 4)
                {
                    if (selected != "strategy-first" && selected != "tactic-first") return EffectStepResult.Failed("character_order_invalid");
                    use.DoubleUseGranted = true;
                    use.CanOfferSecondEffect = true;
                    Set(node, "canOfferSecondEffect", NormalizedValue.CreateBoolean(true));
                    use.ModeOrder = new List<string> { selected == "strategy-first" ? "strategy" : "tactic" };
                    return StartNextMode(context, use);
                }
                if (!SetOrder(use, selected)) return EffectStepResult.Failed("character_order_invalid");
                return StartNextMode(context, use);
            }
            if (node.FlowStage == "choose_second_mode")
            {
                string selected = Answer(context);
                if (selected == FinishChoiceId) return new CharacterLifecycleService().FinishUse(context, use.UseId);
                if (!ShouldOfferSecondMode(use) || selected != RemainingMode(use)) return EffectStepResult.Failed("character_second_mode_invalid");
                use.DoubleUseGranted = true;
                use.ModeOrder.Add(selected);
                return StartNextMode(context, use);
            }
            if (node.FlowStage == "resolving_modes")
            {
                if (!use.ModeOrder.All(mode => use.CompletedModes.Contains(mode) || use.SkippedModes.Contains(mode))) return StartNextMode(context, use);
                if (use.SelectionProtocolVersion == 3 && use.CanOfferSecondEffect && use.ModeOrder.Count == 1)
                {
                    use.DoubleUseGranted = true; use.ModeOrder.Add(RemainingMode(use));
                    return StartNextMode(context, use);
                }
                return ShouldOfferSecondMode(use) ? Choice(context, "choose_second_mode", SecondModeInteractionTypeId, new[] { RemainingMode(use), FinishChoiceId }) :
                    new CharacterLifecycleService().FinishUse(context, use.UseId);
            }
            throw new InvalidOperationException("character_use_stage_invalid");
        }
        private static EffectStepResult ChooseMode(EffectExecutionContext context, CharacterUseRuntimeState use)
        {
            if (context.Node.SettlementWindow == null)
                context.Node.SettlementWindow = SettlementEntryService.CreateWindow(context.State, context.Node,
                    SettlementEntryService.CharacterUse, use.ExecutingPlayerId, use.UseId, "");
            if (!context.Node.SettlementWindow.IsClosed)
                context.State.EffectRuntime.ActiveSettlementWindowId = context.Node.SettlementWindow.Context.Id;
            var choices = new List<string> { "strategy", "tactic" };
            if (CanSelectBoth(context, use)) choices.Add("both");
            if (CanCancelSelection(context, use)) choices.Add(CancelChoiceId);
            return Choice(context, "choose_mode", ModeInteractionTypeId, choices);
        }
        private static EffectStepResult ChooseOrder(EffectExecutionContext context, CharacterUseRuntimeState use)
        {
            CloseModeInsertionWindow(context);
            var choices = new List<string> { "strategy-first", "tactic-first" };
            if (CanCancelSelection(context, use)) choices.Add(CancelChoiceId);
            return Choice(context, "choose_order", OrderInteractionTypeId, choices);
        }
        private static bool CanSelectBoth(EffectExecutionContext context, CharacterUseRuntimeState use) =>
            Value(context.Node.ContinuationData, "doubleUseOverride")?.BooleanValue ??
            (use.DoubleUseGranted || (use.SelectionProtocolVersion >= 2 ? use.CanOfferSecondEffect : context.State.StartPlayerId == use.ExecutingPlayerId));
        private static bool ShouldOfferSecondMode(CharacterUseRuntimeState use) =>
            use.ModeOrder.Count == 1 && use.CompletedModes.Count == 1 &&
            (use.SelectionProtocolVersion == 2 && use.OfferSecondEffect && use.CanOfferSecondEffect ||
             use.SelectionProtocolVersion >= 4 && (use.DoubleUseGranted || use.CanOfferSecondEffect));
        private static string RemainingMode(CharacterUseRuntimeState use) => use.ModeOrder[0] == "strategy" ? "tactic" : "strategy";
        private static bool CanCancelSelection(EffectExecutionContext context, CharacterUseRuntimeState use) =>
            use.SelectionProtocolVersion >= 2 && !use.Finished && !use.SourceConsumed && use.ModeOrder.Count == 0 && use.CompletedModes.Count == 0 &&
            !context.State.EffectRuntime.EffectNodes.Any(node => node.ParentEffectId == use.OwnerEffectId && node.EffectTypeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId);
        private static EffectStepResult CancelSelection(EffectExecutionContext context, CharacterUseRuntimeState use)
        {
            if (!CanCancelSelection(context, use)) return EffectStepResult.Failed("character_selection_cannot_cancel");
            CloseModeInsertionWindow(context);
            use.SelectionCancelled = true; use.Finished = true;
            return EffectStepResult.Completed(Object("useId", NormalizedValue.CreateString(use.UseId), "cancelled", NormalizedValue.CreateBoolean(true)));
        }
        private static EffectStepResult Choice(EffectExecutionContext context, string stage, string type, IEnumerable<string> choices)
        {
            var request = new EffectInteractionSpec { InteractionTypeId = type, AnsweringPlayerId = context.Node.PlayerId, Visibility = "owner", PromptKey = type, MinSelections = 1, MaxSelections = 1, AnswerSchema = "candidate_id" };
            request.CandidateIds.AddRange(choices);
            return EffectStepResult.Continue(stage).AddInteraction(PrepareInteraction(context, request));
        }
        private static bool SetOrder(CharacterUseRuntimeState use, string order)
        {
            if (order != "strategy-first" && order != "tactic-first") return false;
            use.ModeOrder = order == "strategy-first" ? new List<string> { "strategy", "tactic" } : new List<string> { "tactic", "strategy" }; return true;
        }
        private static EffectStepResult StartNextMode(EffectExecutionContext context, CharacterUseRuntimeState use)
        {
            CloseModeInsertionWindow(context);
            string mode = use.ModeOrder.First(value => !use.CompletedModes.Contains(value) && !use.SkippedModes.Contains(value));
            var contract = use.Modes.Single(value => value.Mode == mode);
            var spec = CharacterAbilityEffectExecutor.CreateActivationSpec(use.CardInstanceId, contract.AbilityId, mode, use.ExecutingPlayerId, "mode:" + mode);
            spec.NormalizedArguments.Properties.Add(new NormalizedValueEntry { Name = "useId", Value = NormalizedValue.CreateString(use.UseId) });
            spec.NormalizedArguments.Properties.Sort((left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
            return EffectStepResult.Continue("resolving_modes").AddChild(spec);
        }
        private static void CloseModeInsertionWindow(EffectExecutionContext context)
        {
            var window = context.Node.SettlementWindow;
            if (window?.Context?.Kind != SettlementEntryService.CharacterUse) return;
            window.IsClosed = true;
            if (context.State.EffectRuntime.ActiveSettlementWindowId == window.Context.Id)
                context.State.EffectRuntime.ActiveSettlementWindowId = "";
        }
        public EffectStepResult FinishUse(EffectExecutionContext context, string useId)
        {
            ResumeDeferredDependencies(context);
            var use = context.State.CharacterUses.Find(value => value.UseId == useId);
            if (use == null || use.ExecutingPlayerId != context.Node.PlayerId || use.OwnerEffectId != context.Node.EffectId) return EffectStepResult.Failed("character_use_owner_mismatch");
            if (use.Finished) return EffectStepResult.Completed(Object("changed", NormalizedValue.CreateBoolean(false)));
            if (use.ModeOrder.Count == 0 || use.ModeOrder.Any(mode => !use.CompletedModes.Contains(mode) && !use.SkippedModes.Contains(mode))) return EffectStepResult.Failed("character_modes_incomplete");
            if (context.State.EffectRuntime.EffectNodes.Any(node => node.ParentEffectId == use.OwnerEffectId &&
                node.EffectTypeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId && node.Status != EffectNodeStatus.Completed && node.Status != EffectNodeStatus.Failed))
                return EffectStepResult.Failed("character_mode_responses_incomplete");
            var item = context.State.ItemZones.Items.Single(value => value.ItemId == use.CardInstanceId);
            // 本次执行者是历史事实；已转交、由卡面自行离场或已回盒的牌不再重复收走。
            var zone = context.State.ItemZones.Zones.Single(value => value.ZoneId == item.ZoneId);
            if (item.ControllerSubject.PlayerId == use.ExecutingPlayerId && zone.TemplateId == "core.zone.character_covered")
            {
                string destination = use.CompletedModes.Concat(use.SkippedModes).Any(mode => use.Modes.Single(value => value.Mode == mode).SkillType == "one_shot") ? "retired" :
                    use.Modes.Any(mode => mode.SkillType == "persistent" && mode.Activated) ? "persistent" : "discard";
                if (destination == "persistent" && context.State.ItemZones.Zones.Any(value => value.ParentKind == ZoneParentKind.Item && value.ParentId == item.ItemId &&
                    value.Configuration?.EmptyExitPolicyId == "core.discard_carrier_when_empty" && !context.State.ItemZones.Items.Any(content => content.ZoneId == value.ZoneId))) destination = "discard";
                var target = FindZone(context.State, destination, destination == "retired" ? -1 : use.ExecutingPlayerId);
                if (TryAwaitCardMoves(context, new[] { item.ItemId }, target.ZoneId)) return DeferredDependencyWait();
                string error = MoveCard(context, item.ItemId, target.ZoneId);
                if (error.Length > 0) return EffectStepResult.Failed(error);
            }
            use = context.State.CharacterUses.Single(value => value.UseId == useId);
            item = context.State.ItemZones.Items.Single(value => value.ItemId == use.CardInstanceId);
            use.FinishDestinationZoneId = item.ZoneId; use.Finished = true;
            var player = context.State.FindPlayer(use.ExecutingPlayerId); player.UsedCharacterThisRound = true; player.UsedCharacterThisTurn = true;
            DetachExitedFacilityBindings(context.State, item.ItemId);
            return EffectStepResult.Completed(Object("useId", NormalizedValue.CreateString(useId), "changed", NormalizedValue.CreateBoolean(true))).AddEvent(new EffectEventRequest { EventType = "CharacterUseFinished", PlayerId = use.ExecutingPlayerId, Payload = Object("useId", NormalizedValue.CreateString(useId)) });
        }
        public static string MoveCard(EffectExecutionContext context, string itemId, string destinationZoneId)
        {
            if (HasCardMoveDependencies(context,itemId,destinationZoneId))
                return "deferred_response_pending";
            var preview=CreateCardMovePreview(context,true,out var reference,out bool narrow);
            using var branch=narrow?GameStateCloneService.MeasureDiagnostic("character.node_preview"):default;
            var work = new EffectExecutionContext(preview, preview.EffectRuntime.EffectNodes.Single(value => value.EffectId == context.Node.EffectId), context.Registry);
            string reason = MoveCardCore(work, itemId, destinationZoneId);
            if(reference!=null)
            {
                GameStateCloneService.VerifyItemWorldNodePreviewSource(context.State,reference);
                using var originalFactories=ItemTransferService.UseFullStructuralPreviewsForDiagnostics();
                var original=new EffectExecutionContext(reference,reference.EffectRuntime.EffectNodes.Single(node=>node.EffectId==context.Node.EffectId),context.Registry);
                string expected=MoveCardCore(original,itemId,destinationZoneId);
                if(reason!=expected)throw new InvalidOperationException("角色移动预演与原完整克隆诊断不一致。");
                GameStateCloneService.VerifyItemWorldNodePreviewResult(preview,reference,reason.Length==0,expected.Length==0);
            }
            if (reason.Length == 0) PublishCardMovePreview(context,preview,narrow,reference!=null);
            return reason;
        }
        private static bool HasCardMoveDependencies(EffectExecutionContext context,string itemId,string destinationZoneId) =>
            CardMoveDependencyQueries(context.State,new[]{itemId},destinationZoneId)
                .Any(query=>{query.OwnerEffectId=context.Node.EffectId;return EffectTreeExecutor.GetDeferredResponseDependencies(context.State,query).Count>0;});
        private static string MoveCardCore(EffectExecutionContext context, string itemId, string destinationZoneId)
        {
            string error = PrepareCardCarrierExit(context, itemId, destinationZoneId);
            if (error.Length > 0) return error;
            var item = context.State.ItemZones.Items.Single(value => value.ItemId == itemId);
            var move = TransferRequest(context.Node.PlayerId, item, destinationZoneId, "core.character_card_transfer");
            var valid = new ItemTransferService().Validate(context.State, move);
            if (!valid.IsValid) return valid.ReasonCode;
            new ItemTransferService().RelocateItems(context, move);
            foreach (var slot in context.State.CharacterCoverSlots.Where(value => value.CardInstanceId == itemId)) slot.CardInstanceId = "";
            DetachExitedFacilityBindings(context.State, itemId);
            return "";
        }
        internal static string PrepareCardCarrierExit(EffectExecutionContext context, string itemId, string destinationZoneId)
        {
            var item = context.State.ItemZones.Items.Find(value => value.ItemId == itemId);
            if (item == null) return "unknown_item";
            var destinationZone = context.State.ItemZones.Zones.Find(zone => zone.ZoneId == destinationZoneId);
            if (destinationZone == null) return "destination_rejected";
            bool remainsInPlay = (destinationZone.TemplateId == "core.zone.character_covered" || destinationZone.TemplateId == "core.zone.character_persistent") && destinationZone.OwnerPlayerId == item.ControllerSubject.PlayerId;
            // 卡载离场政策逐实例执行；未定义去向的类别明确拒绝，不能销毁剩余内容。
            foreach (var zone in context.State.ItemZones.Zones.Where(value => !remainsInPlay && value.ParentKind == ZoneParentKind.Item && value.ParentId == itemId && value.Configuration?.CarrierExitPolicyId == "core.return_contents_before_exit"))
            foreach (var content in context.State.ItemZones.Items.Where(value => value.ZoneId == zone.ZoneId).ToList())
            {
                string destination; string profile; string insertion = "unordered";
                if (content.PhysicalKind == ItemPhysicalKind.Cube)
                { destination = CubeSupply(context.State, content).ZoneId; profile = "core.cube_storage"; }
                else if (content.TypeId == "core.facility_card")
                { destination = FindZone(context.State, "facility_deck").ZoneId; profile = "core.facility_card_transfer"; insertion = "bottom"; }
                else return "carrier_content_destination_undefined";
                var request = TransferRequest(context.Node.PlayerId, content, destination, profile, insertion);
                var validation = new ItemTransferService().Validate(context.State, request);
                if (!validation.IsValid) return validation.ReasonCode;
                new ItemTransferService().RelocateCarrierExitContent(context, itemId, request);
            }
            return "";
        }
        public static ZoneInstanceState CubeSupply(GameState state, ItemInstanceState cube)
        {
            if (cube.OriginalSupplyZoneId.Length > 0) return state.ItemZones.Zones.Single(zone => zone.ZoneId == cube.OriginalSupplyZoneId);
            if (cube.OwnerSubject.Kind == ItemSubjectKind.Player && cube.TypeId == "core.player_marker") return FindZone(state, "supply", cube.OwnerSubject.PlayerId);
            if (cube.OwnerSubject.Kind == ItemSubjectKind.Company) return FindZone(state, "company_markers");
            throw new InvalidOperationException("carrier_content_destination_undefined");
        }
        public static void ExitEmptyCarriers(EffectExecutionContext context, IEnumerable<string> sourceZoneIds)
        {
            foreach (string source in sourceZoneIds.Distinct().ToList())
            {
                var zone = context.State.ItemZones.Zones.Find(value => value.ZoneId == source);
                if (zone?.ParentKind != ZoneParentKind.Item || zone.Configuration?.EmptyExitPolicyId != "core.discard_carrier_when_empty" || context.State.ItemZones.Items.Any(item => item.ZoneId == source)) continue;
                var card = context.State.ItemZones.Items.Single(item => item.ItemId == zone.ParentId);
                if (!context.State.ItemZones.Zones.Any(value => value.ZoneId == card.ZoneId && value.TemplateId == "core.zone.character_persistent")) continue;
                if (card.ControllerSubject.PlayerId != context.Node.PlayerId) throw new InvalidOperationException("carrier_exit_permission_denied");
                string reason = MoveCard(context, card.ItemId, FindZone(context.State, "discard", card.ControllerSubject.PlayerId).ZoneId);
                if (reason.Length > 0) throw new InvalidOperationException(reason);
            }
        }
        private static ItemTransferRequest TransferRequest(int playerId, ItemInstanceState item, string destination, string profile, string insertion = "unordered") => new ItemTransferRequest {
            ExecutingPlayerId = playerId, ItemIds = new List<string> { item.ItemId }, ExpectedSource = new ItemPositionRef { ZoneId = item.ZoneId }, Destination = new ZoneRef { ZoneId = destination }, InsertionKind = insertion, OperationProfileId = profile, RequiredCount = 1 };
        public static void DetachExitedFacilityBindings(GameState state, string itemId)
        {
            var item = state.ItemZones.Items.Single(value => value.ItemId == itemId);
            var zone = state.ItemZones.Zones.Single(value => value.ZoneId == item.ZoneId);
            if (zone.TemplateId == "core.zone.character_persistent") return;
            foreach (var binding in state.FacilityCharacterBindings.Where(value => value.CharacterItemId == itemId)) binding.Active = false;
            // TimingBindings是已经登记的独立义务，不在此注销。
        }
        public static IEnumerable<CharacterModeDefinition> PersistentModes(GameState state, ItemInstanceState card)
        {
            if (card == null) return Enumerable.Empty<CharacterModeDefinition>();
            var definition = state.ContentDefinitions?.Characters.Find(d => d.CardId == card.DefinitionId || d.TemplateId == card.DefinitionId);
            if (definition?.PersistentModes != null) return definition.PersistentModes;
            if (definition == null && state.ContentDefinitions?.Characters.Count > 0) return Enumerable.Empty<CharacterModeDefinition>();
            // 旧对局可能尚未冻结模式声明。
            var installed = CharacterCardDatabase.IsInitialized ? CharacterCardDatabase.Get(card.DefinitionId) : null;
            return installed?.PersistentModes ?? Enumerable.Empty<CharacterModeDefinition>();
        }

        public static bool IsSubscriptionActive(GameState state, string itemId, string abilityId)
        {
            var card = state.ItemZones.Items.Find(i => i.ItemId == itemId);
            return card != null && state.ItemZones.Zones.Exists(z => z.ZoneId == card.ZoneId && z.TemplateId == "core.zone.character_persistent") &&
                PersistentModes(state, card).Any(m => m.AbilityId == abilityId);
        }
        private sealed class PersistentSourceFactsCall
        {
            internal EffectRegistry Registry;
            internal EffectEventHandlerContext Trigger;
            internal string ItemId, AbilityId, HandlerHash;
        }
        private static readonly ConditionalWeakTable<EffectEventHandlerContext, PersistentSourceFactsCall> PersistentSourceFactsCalls =
            new ConditionalWeakTable<EffectEventHandlerContext, PersistentSourceFactsCall>();
        public static bool TryResolvePersistentSourceFacts(EffectRegistry registry, EffectEventHandlerContext context,
            string abilityId, string handlerHash, out AbilitySourceRef source)
        {
            source = null;
            if (context == null || !PersistentSourceFactsCalls.TryGetValue(context, out var binding) ||
                !ReferenceEquals(registry, binding.Registry) || binding.AbilityId != abilityId || binding.HandlerHash != handlerHash) return false;
            var state = context.State; var owner = context.OwnerNode; var trigger = binding.Trigger;
            var registration = context.Registration;
            if (state?.EffectRuntime == null || state.ContentPackHash != registry.ContentPackHash || owner == null ||
                !ReferenceEquals(state, trigger.State) || !ReferenceEquals(registration, trigger.Registration) || registration == null ||
                !ReferenceEquals(registration, registry.FindEventHandler(registration.SubscriptionId)) ||
                registration.AbilityId != abilityId || registration.ContentHash != handlerHash || registration.EventType != context.Event.EventType ||
                !state.EffectRuntime.RuleEvents.Any(e => ReferenceEquals(e, trigger.Event)) ||
                !state.EffectRuntime.EffectNodes.Any(n => ReferenceEquals(n, owner)) ||
                !IsSubscriptionActive(state, binding.ItemId, abilityId)) return false;
            if (!ReferenceEquals(owner, trigger.OwnerNode) && (owner.EffectTypeId != CharacterAbilityEffectExecutor.ActivationEffectTypeId ||
                Text(owner.NormalizedArguments, "abilityId") != abilityId || Value(owner.NormalizedArguments, "cardInstanceId")?.ReferenceId != binding.ItemId)) return false;
            source = registry.QuerySources(state, context.Event.PlayerId).SingleOrDefault(s => s.ItemId == binding.ItemId && s.AbilityId == abilityId);
            return source != null;
        }
        public static EffectNodeRuntimeState PersistentSourceFactsRoot(GameState state, EffectNodeRuntimeState owner)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (owner != null && visited.Add(owner.EffectId))
            {
                if (owner.PersistentSourceFacts != null) return owner;
                // 外部响应有自己的执行凭据时，不能跨过它继承另一条持续订阅的来源。
                if (state.EffectRuntime.AbilitySourceUses.Any(r => r.OwnerEffectId == owner.EffectId) ||
                    state.EffectRuntime.AbilityActionInvocations.Any(r => r.OwnerEffectId == owner.EffectId) ||
                    CleanupSourceService.Invocations(state).Any(r => r.TargetEffectId == owner.EffectId)) return null;
                owner = state.EffectRuntime.EffectNodes.SingleOrDefault(n => n.EffectId == owner.ParentEffectId);
            }
            return null;
        }
        public static bool TryResolvePersistentSourceFactsContinuation(EffectRegistry registry, EffectEventHandlerContext context,
            string handlerId, string handlerHash, out AbilitySourceRef source)
        {
            source = null;
            var state = context?.State; var owner = context?.OwnerNode;
            if (state?.EffectRuntime == null || owner == null || !state.EffectRuntime.EffectNodes.Any(n => ReferenceEquals(n, owner)) ||
                !state.EffectRuntime.RuleEvents.Any(e => ReferenceEquals(e, context.Event)) || context.Event.EventType != "EffectCompleted" ||
                context.Event.OwnerNodeId != owner.EffectId || context.Event.SourceEffectId != owner.EffectId || context.Event.EventId != owner.CompletedEventId ||
                owner.ContinuationHandlerId != handlerId || owner.ContinuationContentHash != handlerHash ||
                !registry.TryGetContinuation(handlerId, "EffectCompleted", owner.ContinuationContentId, owner.ContinuationContentInstanceId,
                    owner.ContinuationAbilityId, owner.ContinuationDefinitionVersion, owner.ContinuationContentHash, out var registration) || !ReferenceEquals(registration, context.Registration) ||
                !registration.Matches(context.Event, owner, true) ||
                state.EffectRuntime.DispatchReceipts.Any(r => r.EventId == context.Event.EventId && r.SubscriptionId == registration.SubscriptionId)) return false;
            var root = PersistentSourceFactsRoot(state, owner);
            if (root == null || !ValidatePersistentSourceFactsBinding(state, registry, root, true, out _) ||
                root.PersistentSourceFacts.HandlerHash != handlerHash || registration.AbilityId != root.PersistentSourceFacts.SourceRef.AbilityId ||
                registration.DefinitionVersion != root.PersistentSourceFacts.HandlerVersion || owner.ContinuationAbilityId != registration.AbilityId) return false;
            var continuation = state.EffectRuntime.ContinuationBindings.SingleOrDefault(b => b.BindingId == owner.ContinuationBindingId);
            if (continuation == null || continuation.SourceEffectId != owner.EffectId || continuation.HandlerId != handlerId ||
                continuation.ContentHash != handlerHash || continuation.AbilityId != registration.AbilityId ||
                continuation.CompletionEventId != context.Event.EventId || continuation.DefinitionVersion != registration.DefinitionVersion ||
                continuation.Status == ContinuationBindingStatus.Cancelled) return false;
            source = GameStateCloneService.DeepClone(root.PersistentSourceFacts.SourceRef); return true;
        }
        private static bool ValidatePersistentSourceFactsBinding(GameState state, EffectRegistry registry, EffectNodeRuntimeState root,
            bool current, out string reason)
        {
            if (!ValidatePersistentSourceFactsHistory(state, registry, root.PersistentSourceFacts, root.SourceId, root.PlayerId, current, out var receipt, out reason)) return false;
            if (!receipt.AttachedEffectIds.Any(id => InfluenceDepartureProtocol.IsWithin(state, root.EffectId, id)))
            { reason = "source_facts_binding_invalid"; return false; }
            return true;
        }
        // 保存的spec与实际node共用历史身份校验；调用方另证明其真实保存/附着上下文，不制造临时owner。
        private static bool ValidatePersistentSourceFactsHistory(GameState state, EffectRegistry registry, PersistentSourceFactsBinding binding,
            string sourceId, int player, bool current, out DispatchReceipt receipt, out string reason)
        {
            receipt = null; reason = "source_facts_binding_invalid";
            var source = binding?.SourceRef;
            if (binding == null || (binding.ProtocolVersion != 1 && binding.ProtocolVersion != 2) || source == null || source.GrantingSourceRefs == null ||
                binding.SourceDigest != PersistentSourceDigest(source) ||
                binding.ContentPackHash != state.ContentPackHash || source.RuleOwnerItemId != source.ItemId ||
                sourceId != "character-card:" + source.ItemId || player != source.AuthorizedPlayerId ||
                source.SourceKey != StableIdFactory.Create("ability-source", source.ItemId, source.AbilityId, source.ActiveFaceId, source.DeclarationVersion,
                    source.AuthorizedPlayerId.ToString(CultureInfo.InvariantCulture))) return false;
            var trigger = state.EffectRuntime.RuleEvents.SingleOrDefault(e => e.EventId == binding.TriggerEventId);
            var activation = state.EffectRuntime.EffectNodes.SingleOrDefault(n => n.EffectId == binding.ActivationEffectId);
            var use = state.CharacterUses.SingleOrDefault(u => u.UseId == binding.UseId);
            if (trigger == null || binding.SubscriptionId != source.AbilityId + ".persistent." + trigger.EventType ||
                binding.HandlerId != binding.SubscriptionId || string.IsNullOrEmpty(binding.HandlerHash) || string.IsNullOrEmpty(binding.HandlerVersion) ||
                !state.ItemZones.Items.Any(i => i.ItemId == source.ItemId && i.DefinitionId == source.DefinitionId)) return false;
            if (binding.ProtocolVersion == 1)
            {
                if (activation?.EffectTypeId != CharacterAbilityEffectExecutor.ActivationEffectTypeId || Text(activation.NormalizedArguments, "abilityId") != source.AbilityId ||
                    activation.Status != EffectNodeStatus.Completed || activation.LastCommitSequence > trigger.CommitSequence ||
                    Value(activation.NormalizedArguments, "cardInstanceId")?.ReferenceId != source.ItemId || Text(activation.NormalizedArguments, "useId") != binding.UseId ||
                    use == null || use.CardInstanceId != source.ItemId || use.OwnerEffectId != activation.ParentEffectId ||
                    !use.Modes.Any(m => m.AbilityId == source.AbilityId && m.Mode == Text(activation.NormalizedArguments, "mode") && m.Activated)) return false;
            }
            else if (binding.UseId != "" || binding.ActivationEffectId != "") return false;
            receipt = state.EffectRuntime.DispatchReceipts.SingleOrDefault(r => r.EventId == trigger.EventId && r.SubscriptionId == binding.SubscriptionId);
            if (receipt == null || !receipt.Succeeded || receipt.HandlerId != binding.HandlerId || receipt.AbilityId != source.AbilityId ||
                receipt.DefinitionVersion != binding.HandlerVersion || receipt.RouteTier != (int)EffectRouteTier.Observer) return false;
            if (registry != null)
            {
                var registration = registry.FindEventHandler(binding.SubscriptionId);
                var declaration = registry.SelectSingleOrDefaultAbilityDeclaration(d => d.AbilityId == source.AbilityId && d.DefinitionId == source.DefinitionId);
                if (registry.ContentPackHash != binding.ContentPackHash || registration == null || registration.Role != EffectHandlerRole.Observer ||
                    registration.HandlerId != binding.HandlerId || registration.ContentHash != binding.HandlerHash || registration.DefinitionVersion != binding.HandlerVersion ||
                    registration.AbilityId != source.AbilityId || registration.EventType != trigger.EventType ||
                    declaration == null || declaration.DeclarationVersion != source.DeclarationVersion) return false;
                if (current && !registry.IsCurrentSourceFactsSource(state, source)) { reason = "source_facts_binding_source_stale"; return false; }
            }
            else if (current && (state.ContentDefinitions?.AbilitySources == null ||
                !AbilitySourceService.IsCurrent(state, state.ContentDefinitions.AbilitySources, source)))
            { reason = "source_facts_binding_source_stale"; return false; }
            if (current && !IsSubscriptionActive(state, source.ItemId, source.AbilityId))
            { reason = "source_facts_binding_source_stale"; return false; }
            reason = ""; return true;
        }
        public static bool TryValidatePersistentSourceFacts(GameState state, EffectRegistry registry, out string reason)
        {
            reason = "source_facts_binding_invalid";
            foreach (var root in state.EffectRuntime.EffectNodes.Where(n => n.PersistentSourceFacts != null))
            {
                // 存档验证历史来源凭据；资格在真正读取SourceData时重验。
                // 来源后来离场不应抹掉已合法提交的费用及已经构造的后继效果。
                if (!ValidatePersistentSourceFactsBinding(state, registry, root, false, out reason)) return false;
            }
            if (!ValidateStoredPersistentSourceFacts(state, registry, out reason)) return false;
            // 旧完成历史可保留；没有来源凭据的未完成持续响应不能静默补权或降级恢复。
            foreach (var receipt in state.EffectRuntime.DispatchReceipts.Where(r => r.Succeeded && r.RouteTier == (int)EffectRouteTier.Observer))
            {
                var trigger = state.EffectRuntime.RuleEvents.SingleOrDefault(e => e.EventId == receipt.EventId);
                if (trigger == null || receipt.SubscriptionId != receipt.AbilityId + ".persistent." + trigger.EventType) continue;
                foreach (var id in receipt.AttachedEffectIds)
                {
                    var root = state.EffectRuntime.EffectNodes.SingleOrDefault(n => n.EffectId == id);
                    // 旧离场收据记录的是旁路结算段，Lua 正文在段的直接子节点上。
                    if (root?.EffectTypeId == SettlementEntryService.SegmentTypeId && state.EffectRuntime.DeferredResponses.Any(r =>
                        r.ProtocolVersion == 0 && r.ResponseRootEffectId == id && r.SourceEventId == receipt.EventId &&
                        receipt.DeferredResponseIds.Contains(r.DeferredResponseId)))
                    {
                        bool declared = state.ContentDefinitions?.AbilitySources.Any(d => d.AbilityId == receipt.AbilityId) == true ||
                            registry?.ContainsAbilityDeclaration(d => d.AbilityId == receipt.AbilityId) == true;
                        if (declared && root.Status != EffectNodeStatus.Completed && root.Status != EffectNodeStatus.Failed &&
                            root.ChildEffectIds.Any(child => state.EffectRuntime.EffectNodes.Single(n => n.EffectId == child).PersistentSourceFacts == null))
                        { reason = "source_facts_binding_missing"; return false; }
                        continue;
                    }
                    if (root != null && root.SourceId.StartsWith("character-card:", StringComparison.Ordinal) && root.PersistentSourceFacts == null &&
                        root.Status != EffectNodeStatus.Completed && root.Status != EffectNodeStatus.Failed && root.Status != EffectNodeStatus.Faulted &&
                        (state.ContentDefinitions?.AbilitySources.Any(d => d.AbilityId == receipt.AbilityId) == true || registry?.HasAbilityCatalog == true))
                    { reason = "source_facts_binding_missing"; return false; }
                }
            }
            reason = ""; return true;
        }
        private static bool RequiresPersistentSourceFacts(GameState state, EffectRegistry registry, DispatchReceipt receipt)
        {
            var trigger = state.EffectRuntime.RuleEvents.SingleOrDefault(e => e.EventId == receipt?.EventId);
            return trigger != null && receipt.Succeeded && receipt.RouteTier == (int)EffectRouteTier.Observer &&
                receipt.SubscriptionId == receipt.AbilityId + ".persistent." + trigger.EventType &&
                (registry?.HasAbilityCatalog == true || state.ContentDefinitions?.AbilitySources.Any(d => d.AbilityId == receipt.AbilityId) == true);
        }
        private static bool SamePersistentBinding(PersistentSourceFactsBinding a, PersistentSourceFactsBinding b) =>
            a == null || b == null ? a == b : a.ProtocolVersion == b.ProtocolVersion && a.SourceDigest == b.SourceDigest &&
            a.ContentPackHash == b.ContentPackHash && a.TriggerEventId == b.TriggerEventId && a.SubscriptionId == b.SubscriptionId &&
            a.HandlerId == b.HandlerId && a.HandlerHash == b.HandlerHash && a.HandlerVersion == b.HandlerVersion &&
            a.ActivationEffectId == b.ActivationEffectId && a.UseId == b.UseId;
        private static bool HasStoredBinding(IEnumerable<EffectSpecRuntimeState> specs) =>
            specs != null && specs.Any(s => s != null && (s.PersistentSourceFacts != null || HasStoredBinding(s.NestedEffects)));
        private static bool SameStoredBindings(IList<EffectSpecRuntimeState> a, IList<EffectSpecRuntimeState> b)
        {
            if (!HasStoredBinding(a) && !HasStoredBinding(b)) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a[i] == null || b[i] == null || a[i].EffectTypeId != b[i].EffectTypeId || a[i].SourceId != b[i].SourceId ||
                    a[i].StableKey != b[i].StableKey || !SamePersistentBinding(a[i].PersistentSourceFacts, b[i].PersistentSourceFacts) ||
                    !SameStoredBindings(a[i].NestedEffects, b[i].NestedEffects)) return false;
            return true;
        }
        private static bool ValidateStoredSpec(GameState state, EffectRegistry registry, EffectSpecRuntimeState spec,
            DispatchReceipt receipt, string card, int player, bool required, out string reason)
        {
            reason = "source_facts_binding_invalid";
            if (spec == null || spec.NestedEffects == null) return false;
            if (required && spec.PersistentSourceFacts == null) { reason = "source_facts_binding_missing"; return false; }
            if (spec.PersistentSourceFacts != null)
            {
                if (!ValidatePersistentSourceFactsHistory(state, registry, spec.PersistentSourceFacts, spec.SourceId, spec.PlayerId, false, out var origin, out reason)) return false;
                if (!ReferenceEquals(origin, receipt) || spec.PersistentSourceFacts.SourceRef.ItemId != card || spec.PlayerId != player)
                { reason = "source_facts_binding_invalid"; return false; }
            }
            foreach (var nested in spec.NestedEffects)
                if (!ValidateStoredSpec(state, registry, nested, receipt, card, player, false, out reason)) return false;
            reason = ""; return true;
        }
        private static bool ValidateStoredPersistentSourceFacts(GameState state, EffectRegistry registry, out string reason)
        {
            reason = "source_facts_binding_invalid";
            var runtime = state.EffectRuntime;
            // 可选结算Offer由结算目录独立编译，不经过持续observer；其保存正文不能借用observer凭据。
            // 包括尚未物化的嵌套正文；普通无凭据结算项仍交原结算合同验证。
            foreach (var node in runtime.EffectNodes.Where(n => n.SettlementWindow != null))
                if (node.SettlementWindow.Entries.Any(entry => HasStoredBinding(entry.Effects))) return false;
            foreach (var response in runtime.DeferredResponses.Where(r => r.ProtocolVersion == 1))
            {
                var receipt = runtime.DispatchReceipts.SingleOrDefault(r => r.EventId == response.SourceEventId && r.SubscriptionId == response.SubscriptionId);
                bool required = RequiresPersistentSourceFacts(state, registry, receipt);
                if (!required && !HasStoredBinding(response.PendingBody)) continue;
                // 先核真正的响应/原事件/原收据/包装根关系；不从另一棵树借来源。
                if (!EffectTreeExecutor.ValidateDepartureResponse(state, response, registry, out reason)) return false;
                var root = runtime.EffectNodes.Single(n => n.EffectId == response.ResponseRootEffectId);
                if (root.PersistentSourceFacts != null) { reason = "source_facts_binding_invalid"; return false; }
                for (int i = 0; i < response.PendingBody.Count; i++)
                {
                    var spec = response.PendingBody[i];
                    if (!ValidateStoredSpec(state, registry, spec, receipt, response.SourceCardInstanceId, response.AnsweringPlayerId, required, out reason)) return false;
                    string id = StableIdFactory.Create("effect", root.EffectId, "event", response.SubscriptionId,
                        i.ToString(CultureInfo.InvariantCulture), spec.EffectTypeId ?? "", spec.StableKey ?? "");
                    var body = runtime.EffectNodes.SingleOrDefault(n => n.EffectId == id);
                    if (body != null && (response.Status == DeferredResponseStatus.Queued || response.Status == DeferredResponseStatus.Ineligible))
                    { reason = "source_facts_binding_invalid"; return false; }
                    if (body == null)
                    {
                        if (response.Status != DeferredResponseStatus.Queued && response.Status != DeferredResponseStatus.Ineligible)
                        { reason = "source_facts_binding_invalid"; return false; }
                        continue;
                    }
                    var original = runtime.InfluencePlaceMappings.SingleOrDefault(m => m.ActualRootEffectId == id)?.OriginalSpec;
                    if (body.ParentEffectId != root.EffectId || !root.ChildEffectIds.Contains(id) || !receipt.AttachedEffectIds.Contains(id) ||
                        body.SourceId != spec.SourceId || body.PlayerId != spec.PlayerId || !SamePersistentBinding(body.PersistentSourceFacts, spec.PersistentSourceFacts) ||
                        !SameStoredBindings(spec.NestedEffects, original?.NestedEffects ?? body.NestedEffects))
                    { reason = "source_facts_binding_invalid"; return false; }
                }
            }
            foreach (var batch in runtime.InfluenceDepartureBatches)
            foreach (var offer in batch.Offers)
            {
                var receipt = runtime.DispatchReceipts.SingleOrDefault(r => r.EventId == offer.EventId && r.SubscriptionId == offer.SubscriptionId);
                bool required = RequiresPersistentSourceFacts(state, registry, receipt);
                if (!required && !HasStoredBinding(new[] { offer.Body })) continue;
                var binding = offer.Body?.PersistentSourceFacts;
                if (required && binding == null) { reason = "source_facts_binding_missing"; return false; }
                if (receipt == null || binding?.SourceRef?.SourceKey != offer.SourceKey || offer.EventIds == null || !offer.EventIds.Contains(offer.EventId) ||
                    !offer.DepartureIds.Any(id => runtime.InfluenceDepartures.Any(d => d.DepartureId == id && d.BatchId == batch.BatchId && d.EventIds.Contains(offer.EventId))))
                { reason = "source_facts_binding_invalid"; return false; }
                if (!ValidateStoredSpec(state, registry, offer.Body, receipt, binding.SourceRef.ItemId, binding.SourceRef.AuthorizedPlayerId, required, out reason)) return false;
                foreach (var response in runtime.DeferredResponses.Where(r => r.ProtocolVersion == 1 && r.BatchId == batch.BatchId && r.SourceKey == offer.SourceKey))
                    if (response.PendingBody == null || response.PendingBody.Count != 1 || response.SourceEventId != offer.EventId || response.SubscriptionId != offer.SubscriptionId ||
                        !SamePersistentBinding(offer.Body.PersistentSourceFacts, response.PendingBody[0].PersistentSourceFacts) ||
                        !SameStoredBindings(offer.Body.NestedEffects, response.PendingBody[0].NestedEffects))
                    { reason = "source_facts_binding_invalid"; return false; }
            }
            foreach (var mapping in runtime.InfluencePlaceMappings)
            {
                var root = runtime.EffectNodes.SingleOrDefault(n => n.EffectId == mapping.ActualRootEffectId);
                if (root?.PersistentSourceFacts == null && !HasStoredBinding(new[] { mapping.OriginalSpec })) continue;
                if (root == null || mapping.OriginalSpec == null || mapping.ParentEffectId != root.ParentEffectId ||
                    !SamePersistentBinding(root.PersistentSourceFacts, mapping.OriginalSpec.PersistentSourceFacts))
                { reason = "source_facts_binding_invalid"; return false; }
                var boundRoot = PersistentSourceFactsRoot(state, root);
                var binding = boundRoot?.PersistentSourceFacts;
                var receipt = runtime.DispatchReceipts.SingleOrDefault(r => r.EventId == binding?.TriggerEventId && r.SubscriptionId == binding.SubscriptionId);
                if (binding == null) { reason = "source_facts_binding_invalid"; return false; }
                if (!ValidateStoredSpec(state, registry, mapping.OriginalSpec, receipt, binding.SourceRef.ItemId,
                    binding.SourceRef.AuthorizedPlayerId, root.PersistentSourceFacts != null, out reason)) return false;
            }
            foreach (var node in runtime.EffectNodes.Where(n => HasStoredBinding(n.NestedEffects) ||
                n.NestedEffects.Count > 0 && n.ChildEffectIds.Any(id => runtime.EffectNodes.Any(child => child.EffectId == id && child.PersistentSourceFacts != null))))
            {
                var boundRoot = PersistentSourceFactsRoot(state, node);
                var binding = boundRoot?.PersistentSourceFacts;
                var receipt = runtime.DispatchReceipts.SingleOrDefault(r => r.EventId == binding?.TriggerEventId && r.SubscriptionId == binding.SubscriptionId);
                if (HasStoredBinding(node.NestedEffects) && binding == null) { reason = "source_facts_binding_invalid"; return false; }
                foreach (var nested in node.NestedEffects)
                {
                    if (HasStoredBinding(new[] { nested }) && !ValidateStoredSpec(state, registry, nested, receipt,
                        binding.SourceRef.ItemId, binding.SourceRef.AuthorizedPlayerId, false, out reason)) return false;
                    // 内核按实际父节点/子索引/原spec稳定键物化，不能用同名的任意后代匹配。
                    for (int i = 0; i < node.ChildEffectIds.Count; i++)
                    {
                        string id = StableIdFactory.Create("effect", node.EffectId, "child", "child_effect", i.ToString(CultureInfo.InvariantCulture),
                            nested.EffectTypeId ?? "", nested.StableKey ?? "");
                        if (node.ChildEffectIds[i] != id) continue;
                        var actual = runtime.EffectNodes.SingleOrDefault(n => n.EffectId == id && n.ParentEffectId == node.EffectId);
                        if (actual == null || !SamePersistentBinding(nested.PersistentSourceFacts, actual.PersistentSourceFacts))
                        { reason = "source_facts_binding_invalid"; return false; }
                    }
                }
            }
            reason = ""; return true;
        }
        private static string PersistentSourceDigest(AbilitySourceRef source) => StableIdFactory.ComputeSha256(StableIdFactory.EncodeCanonicalInput(
            "persistent_source_facts.v1", new[] { source.SourceKey, source.ItemId, source.DefinitionId, source.AbilityId, source.ActiveFaceId,
                source.DeclarationVersion, source.AuthorizedPlayerId.ToString(CultureInfo.InvariantCulture), source.AuthorizationRef,
                source.EffectiveZoneId, source.RuleOwnerItemId }.Concat(source.GrantingSourceRefs).ToArray()));
        /// <summary>按持续区内的真实牌实例分发事件，每个响应保留自己的来源。</summary>
        public static void RegisterPersistentObserver(EffectRegistry registry, string abilityId, string eventType, string version, string contentHash, Func<EffectEventHandlerContext, IList<EffectSpec>> handler, string observerSubjectPolicy = "controller",
            EventResponseAttachmentKind responseAttachment = EventResponseAttachmentKind.RequiredChild,
            Func<EffectEventHandlerContext, EffectSpec, DeferredEventResponseDescriptor> describeDeferredResponse = null)
        {
            string id = abilityId + ".persistent." + eventType;
            if (registry.HasEventHandler(id)) return;
            registry.RegisterEventHandler(new EffectEventHandlerRegistration(id, eventType, "*", id, context => {
                var effects = new List<EffectSpec>();
                var activeSources = registry.HasAbilityCatalog ? new HashSet<string>(registry.QuerySources(context.State).Where(s => s.AbilityId == abilityId).Select(s => s.ItemId), StringComparer.Ordinal) : null;
                foreach (var item in context.State.ItemZones.Items.Where(item => item.ControllerSubject.Kind == ItemSubjectKind.Player && (observerSubjectPolicy == "departed_owner" || eventType == "CollectionStarted" || item.ControllerSubject.PlayerId == context.Event.PlayerId) &&
                    (activeSources != null ? activeSources.Contains(item.ItemId) : IsSubscriptionActive(context.State, item.ItemId, abilityId))))
                {
                    if (observerSubjectPolicy == "departed_owner")
                    {
                        if (Number(context.Event.Payload, "eventProtocolVersion") == 2 && eventType == InfluenceEventTypeIds.InfluenceReplaced) continue;
                        var departure = context.State.EffectRuntime.EffectNodes.Find(node => node.EffectId == context.Event.SourceEffectId);
                        var cube = context.State.ItemZones.Items.Find(value => value.ItemId == (Text(context.Event.Payload, "departureId").Length > 0 ? Text(context.Event.Payload, "influenceId") : Text(departure?.ContinuationData, "pendingItemId")));
                        if (cube == null || cube.PhysicalKind != ItemPhysicalKind.Cube || cube.OwnerSubject.Kind != ItemSubjectKind.Player || cube.OwnerSubject.PlayerId != item.ControllerSubject.PlayerId ||
                            !context.State.ItemZones.Zones.Any(zone => zone.ParentKind == ZoneParentKind.Item && zone.ParentId == item.ItemId && zone.Configuration?.EntryPolicyId == "core.removed_owned_influence")) continue;
                    }
                    if (eventType == "PlayerCleanupStarted")
                    {
                        string key = context.State.Round.ToString(CultureInfo.InvariantCulture) + ":" + context.State.ActionRound.ToString(CultureInfo.InvariantCulture);
                        var cleanup = Value(item.LocalState, "lastCleanupByAbility");
                        if (cleanup == null)
                        {
                            cleanup = Object();
                            item.LocalState.Properties.Add(new NormalizedValueEntry { Name = "lastCleanupByAbility", Value = cleanup });
                            item.LocalState.Properties.Sort((a,b) => StringComparer.Ordinal.Compare(a.Name,b.Name));
                        }
                        var prior = Value(cleanup, abilityId);
                        if (prior?.StringValue == key || prior == null && context.State.CharacterUses.Any(u => u.CardInstanceId == item.ItemId &&
                            u.Modes.Any(m => m.AbilityId == abilityId && m.LastCleanupKey == key))) continue;
                        cleanup.Properties.RemoveAll(p => p.Name == abilityId);
                        cleanup.Properties.Add(new NormalizedValueEntry { Name = abilityId, Value = NormalizedValue.CreateString(key) });
                        cleanup.Properties.Sort((a,b) => StringComparer.Ordinal.Compare(a.Name,b.Name));
                    }
                    var activation = context.State.EffectRuntime.EffectNodes.LastOrDefault(node => node.EffectTypeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId &&
                        node.Status == EffectNodeStatus.Completed && node.PlayerId == item.ControllerSubject.PlayerId &&
                        Text(node.NormalizedArguments, "abilityId") == abilityId && Value(node.NormalizedArguments, "cardInstanceId")?.ReferenceId == item.ItemId &&
                        context.State.CharacterUses.Any(u => u.UseId == Text(node.NormalizedArguments, "useId") && u.Modes.Any(m => m.AbilityId == abilityId && m.Activated)));
                    var source = activation ?? context.OwnerNode;
                    string useId = Text(activation?.NormalizedArguments, "useId");
                    var ruleEvent = GameStateCloneService.DeepClone(context.Event);
                    ruleEvent.PlayerId = item.ControllerSubject.PlayerId;
                    ruleEvent.HostOnlyPayload = context.Event.HostOnlyPayload?.Kind == NormalizedValueKind.Object ? context.Event.HostOnlyPayload.Clone() : context.Event.Payload?.Kind == NormalizedValueKind.Object ? context.Event.Payload.Clone() : Object();
                    foreach (var entry in new[] { new NormalizedValueEntry { Name = "cardInstanceRef", Value = NormalizedValue.CreateStableReference("character_card", item.ItemId) }, new NormalizedValueEntry { Name = "useId", Value = NormalizedValue.CreateString(useId) } })
                    { ruleEvent.HostOnlyPayload.Properties.RemoveAll(existing => existing.Name == entry.Name); ruleEvent.HostOnlyPayload.Properties.Add(entry); }
                    ruleEvent.HostOnlyPayload.Properties.Sort((left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
                    var scoped = new EffectEventHandlerContext(context.State, ruleEvent, source, context.Registration);
                    PersistentSourceFactsCalls.Add(scoped, new PersistentSourceFactsCall { Registry = registry, Trigger = context,
                        ItemId = item.ItemId, AbilityId = abilityId, HandlerHash = contentHash });
                    IList<EffectSpec> specs;
                    try
                    {
                        specs = handler(scoped);
                        if (registry.HasAbilityCatalog)
                        {
                            if (!TryResolvePersistentSourceFacts(registry, scoped, abilityId, contentHash, out var actualSource))
                                throw new InvalidOperationException("source_facts_subscription_invalid");
                            foreach (var spec in specs) spec.PersistentSourceFacts = new PersistentSourceFactsBinding {
                                SourceRef = GameStateCloneService.DeepClone(actualSource), SourceDigest = PersistentSourceDigest(actualSource), ContentPackHash = context.State.ContentPackHash,
                                TriggerEventId = context.Event.EventId, SubscriptionId = context.Registration.SubscriptionId,
                                HandlerId = context.Registration.HandlerId, HandlerHash = contentHash, HandlerVersion = version,
                                ProtocolVersion = activation == null ? 2 : 1, ActivationEffectId = activation?.EffectId ?? "", UseId = useId };
                        }
                    }
                    finally { PersistentSourceFactsCalls.Remove(scoped); }
                    for (int index = 0; index < specs.Count; index++) { specs[index].SourceId = "character-card:" + item.ItemId; specs[index].StableKey = StableIdFactory.Create("persistent_trigger", item.ItemId, abilityId, context.Event.EventId, index.ToString(CultureInfo.InvariantCulture)); effects.Add(specs[index]); }
                }
                return effects;
            }, EffectHandlerRole.Observer, definitionVersion: version, contentHash: contentHash, abilityId: abilityId)
            { AttachmentKind = responseAttachment, DescribeDeferredResponse = describeDeferredResponse });
        }
        internal static bool IsPrimaryCoverSlot(CoverSlotState slot) =>
            slot != null && !slot.Reusable &&
            slot.SourceEffectId.StartsWith("main-cover:", StringComparison.Ordinal);

        internal static string FindOccupiedPrimaryCoverItemId(GameState state, int playerId, string coveredZoneId) =>
            state.ItemZones.Items
                .Where(item => item.ZoneId == coveredZoneId &&
                    state.CharacterCoverSlots.Any(slot => slot.PlayerId == playerId &&
                        slot.CardInstanceId == item.ItemId && slot.SlotId == item.SlotId &&
                        IsPrimaryCoverSlot(slot)))
                .OrderBy(item => item.ItemId, StringComparer.Ordinal)
                .Select(item => item.ItemId)
                .FirstOrDefault() ?? "";

        public static bool IsDoubleUseDisabled(EffectNodeRuntimeState owner) =>
            owner != null && Value(owner.ContinuationData, "doubleUseOverride")?.BooleanValue == false;

        public static EffectStepResult Cover(EffectExecutionContext context, string cardId, bool additional, int blockedSequence = 0, string acceptedTypeId = "core.character_card", bool reusable = false)
        {
            var state = context.State; var item = state.ItemZones.Items.Find(value => value.ItemId == cardId);
            var types = ItemTypeRegistry.CreateBuiltIn();
            if (item == null || !types.IsAssignableTo(item.TypeId, acceptedTypeId) || !types.HasOperationProfile(item.TypeId, "core.character_card_use")) return EffectStepResult.Failed("character_type_rejected");
            var source = state.ItemZones.Zones.Single(value => value.ZoneId == item.ZoneId);
            if (item.ControllerSubject.PlayerId != context.Node.PlayerId || source.OwnerPlayerId != context.Node.PlayerId ||
                source.LocalZoneId != "hand" && (!additional || source.LocalZoneId != "discard")) return EffectStepResult.Failed("character_cover_source_invalid");
            var target = FindZone(state, "covered", context.Node.PlayerId);
            if (!additional && FindOccupiedPrimaryCoverItemId(state, context.Node.PlayerId, target.ZoneId).Length > 0) return EffectStepResult.Failed("character_primary_slot_occupied");
            string sourceId = context.Node.SourceId.Length > 0 ? context.Node.SourceId : context.Node.EffectId;
            var slot = reusable ? state.CharacterCoverSlots.Find(value => value.PlayerId == context.Node.PlayerId && value.SourceEffectId == sourceId && value.Reusable && value.CardInstanceId.Length == 0) : null;
            if (slot != null && slot.AcceptedTypeId != acceptedTypeId) return EffectStepResult.Failed("character_slot_type_changed");
            if (slot == null) { slot = new CoverSlotState { SlotId = StableIdFactory.Create("cover_slot", context.Node.EffectId, additional ? "additional" : "primary"), PlayerId = context.Node.PlayerId, SourceEffectId = sourceId, AcceptedTypeId = acceptedTypeId, Reusable = reusable }; state.CharacterCoverSlots.Add(slot); }
            if (!target.LegalSlotIds.Contains(slot.SlotId)) target.LegalSlotIds.Add(slot.SlotId);
            var request = TransferRequest(context.Node.PlayerId, item, target.ZoneId, "core.character_card_transfer");
            var validation = new ItemTransferService().Validate(state, request);
            if (!validation.IsValid) return EffectStepResult.Failed(validation.ReasonCode);
            new ItemTransferService().RelocateItems(context, request);
            slot.CardInstanceId = item.ItemId; slot.BlockedActionRoundSequence = blockedSequence; item.SlotId = slot.SlotId;
            return EffectStepResult.Completed(Object("changed", NormalizedValue.CreateBoolean(true)));
        }
        // 主链显式指定回收范围；持续区从不参加回收，重复调用由真实区域自然幂等。
        [ThreadStatic] private static bool fullRecycleCopies;
        public static IDisposable UseFullRecycleCopiesForDiagnostics() => new FullRecycleCopyScope();
        private sealed class FullRecycleCopyScope : IDisposable
        {
            private readonly bool previous=fullRecycleCopies;
            private bool closed;
            internal FullRecycleCopyScope(){fullRecycleCopies=true;}
            public void Dispose(){if(closed)return;closed=true;fullRecycleCopies=previous;}
        }
        public static EffectStepResult Recycle(EffectExecutionContext context, int playerId, bool includeDiscard, IEnumerable<string> coveredItemIds)
        {
            ResumeDeferredDependencies(context);
            if (playerId != context.Node.PlayerId) return EffectStepResult.Failed("character_recycle_permission_denied");
            var pendingIds = new List<string>(coveredItemIds ?? Array.Empty<string>());
            if (includeDiscard) pendingIds.AddRange(context.State.ItemZones.Items.Where(item => item.ZoneId == FindZone(context.State, "discard", playerId).ZoneId).Select(item => item.ItemId));
            if (TryAwaitCardMoves(context, pendingIds, FindZone(context.State, "hand", playerId).ZoneId)) return DeferredDependencyWait();
            // 真实自定义枚举可能执行代码；保留原两次枚举、原完整预演和发布。
            bool nativeIds=coveredItemIds==null || coveredItemIds.GetType()==typeof(string[]) || coveredItemIds.GetType()==typeof(List<string>);
            var preview=CreateCardMovePreview(context,nativeIds,out var reference,out bool narrow);
            using var branch=narrow?GameStateCloneService.MeasureDiagnostic("character.node_preview"):default;
            var work = new EffectExecutionContext(preview, preview.EffectRuntime.EffectNodes.Single(node => node.EffectId == context.Node.EffectId), context.Registry);
            string error=RecyclePreview(work,playerId,includeDiscard,coveredItemIds,out int moved);
            if(reference!=null)
            {
                GameStateCloneService.VerifyItemWorldNodePreviewSource(context.State,reference);
                using var originalCopies=UseFullRecycleCopiesForDiagnostics();
                using var originalFactories=ItemTransferService.UseFullStructuralPreviewsForDiagnostics();
                var original=new EffectExecutionContext(reference,reference.EffectRuntime.EffectNodes.Single(node=>node.EffectId==context.Node.EffectId),context.Registry);
                string expected=RecyclePreview(original,playerId,includeDiscard,coveredItemIds,out int expectedMoved);
                if(error!=expected || moved!=expectedMoved)throw new InvalidOperationException("角色回收预演与原完整克隆诊断不一致。");
                GameStateCloneService.VerifyItemWorldNodePreviewResult(preview,reference,error.Length==0,expected.Length==0);
            }
            if(error.Length>0)return EffectStepResult.Failed(error);
            PublishCardMovePreview(context,preview,narrow,reference!=null);
            return EffectStepResult.Completed(Object("movedCount", NormalizedValue.CreateInteger(moved), "changed", NormalizedValue.CreateBoolean(moved > 0)));
        }
        private static string RecyclePreview(EffectExecutionContext work,int playerId,bool includeDiscard,IEnumerable<string> coveredItemIds,out int moved)
        {
            var preview=work.State;
            var hand = FindZone(preview, "hand", playerId);
            var ids = new List<string>(coveredItemIds ?? Array.Empty<string>());
            if (includeDiscard) ids.AddRange(preview.ItemZones.Items.Where(item => item.ZoneId == FindZone(preview, "discard", playerId).ZoneId).Select(item => item.ItemId));
            moved = 0;
            foreach (string id in ids.Distinct().ToList())
            {
                var item = preview.ItemZones.Items.Find(value => value.ItemId == id);
                if (item == null) return "unknown_item";
                if (item.ZoneId == hand.ZoneId) continue;
                var source = preview.ItemZones.Zones.Single(zone => zone.ZoneId == item.ZoneId);
                if (source.OwnerPlayerId != playerId || source.LocalZoneId != "covered" && source.LocalZoneId != "discard") return "character_recycle_source_invalid";
                // 仍逐牌验证真实依赖和离场规则；任意失败丢弃整批。
                string reason = fullRecycleCopies ? MoveCard(work,id,hand.ZoneId) :
                    HasCardMoveDependencies(work,id,hand.ZoneId) ? "deferred_response_pending" : MoveCardCore(work,id,hand.ZoneId);
                if (reason.Length > 0) return reason; moved++;
            }
            return "";
        }
        [ThreadStatic] private static bool fullCharacterItemWorldPreviews;
        public static IDisposable UseFullCharacterItemWorldPreviewsForDiagnostics() => new FullCharacterItemWorldScope();
        private sealed class FullCharacterItemWorldScope:IDisposable
        {
            private readonly bool previous=fullCharacterItemWorldPreviews;
            private bool closed;
            internal FullCharacterItemWorldScope(){fullCharacterItemWorldPreviews=true;}
            public void Dispose(){if(closed)return;closed=true;fullCharacterItemWorldPreviews=previous;}
        }
        private static GameState CreateCardMovePreview(EffectExecutionContext context,bool allowNarrow,out GameState reference,out bool narrow)
        {
            reference=null;narrow=false;
            if(!allowNarrow || fullRecycleCopies || fullCharacterItemWorldPreviews)return GameStateCloneService.DeepClone(context.State);
            return GameStateCloneService.CreateItemWorldNodePreviewForPublication(context.State,context.Node.EffectId,out reference,out narrow);
        }
        private static void PublishCardMovePreview(EffectExecutionContext context,GameState preview,bool narrow,bool verify)
        {
            if(narrow)GameStateCloneService.CopyItemWorldNodePreviewTo(context.State,preview,context.Node.EffectId,verify);
            else GameStateCloneService.CopyTo(context.State,preview);
        }
        public static EffectSpec CreateDoubleUseInsertion(int player, string useId, string sourceId)
        {
            var args = Object("useId", NormalizedValue.CreateString(useId), "sourceItemId", NormalizedValue.CreateString(sourceId));
            var spec = EffectSpec.Condition(new[] { EffectSpec.Create(ConsumeSourceTypeId, args, player) }, new[] { EffectSpec.Create(LuaDomainEffectTypeIds.SetCharacterDoubleUseRule,
                Object("apiVersion", NormalizedValue.CreateInteger(1), "player", NormalizedValue.CreateString(player.ToString(CultureInfo.InvariantCulture)), "scope", NormalizedValue.CreateString("current_use"), "useId", NormalizedValue.CreateString(useId)), player) });
            spec.Visibility = GameStateVisibilityPolicy.Owner; return spec;
        }
        private static EffectStepResult SetDoubleUse(EffectExecutionContext context)
        {
            string error = ValidateArguments(context.Node.EffectTypeId, context.Node.NormalizedArguments);
            if (error.Length > 0) return EffectStepResult.Failed(error);
            var args = context.Node.NormalizedArguments;
            if (ParsePlayer(Text(args, "player")) != context.Node.PlayerId) return EffectStepResult.Failed("invalid_player");
            if (Text(args, "scope") == "action_round")
            {
                int sequence = GetActionRoundSequence(context.State);
                if (Number(args, "expiresActionRoundSequence") != sequence) return EffectStepResult.Failed("character_permission_expiry_invalid");
                if (!context.State.CharacterActionRoundPermissions.Any(value => value.SourceEffectId == context.Node.EffectId)) context.State.CharacterActionRoundPermissions.Add(new CharacterActionRoundPermission { PlayerId = context.Node.PlayerId, ExpiresActionRoundSequence = sequence, SourceEffectId = context.Node.EffectId });
                return EffectStepResult.Completed();
            }
            string useId = Text(args, "useId");
            CharacterUseRuntimeState use = null;
            if (useId.Length > 0) use = context.State.CharacterUses.Find(value => value.UseId == useId);
            else
                for (var cursor = context.Node; cursor != null && use == null; cursor = context.State.EffectRuntime.EffectNodes.Find(n => n.EffectId == cursor.ParentEffectId))
                    use = context.State.CharacterUses.Find(value => value.OwnerEffectId == cursor.EffectId);
            if (use == null || use.Finished || use.ExecutingPlayerId != context.Node.PlayerId || use.ModeOrder.Count != 0) return EffectStepResult.Failed("character_double_use_target_invalid");
            var owner = context.State.EffectRuntime.EffectNodes.Find(n => n.EffectId == use.OwnerEffectId);
            bool granted = Value(args, "enabled")?.BooleanValue ?? true;
            if (granted && IsDoubleUseDisabled(owner)) return EffectStepResult.Failed("character_double_use_disabled");
            Set(owner, "doubleUseOverride", NormalizedValue.CreateBoolean(granted));
            if (use.SelectionProtocolVersion >= 2)
            {
                use.CanOfferSecondEffect = granted;
                Set(owner, "canOfferSecondEffect", NormalizedValue.CreateBoolean(granted));
            }
            use.DoubleUseGranted = granted; return EffectStepResult.Completed();
        }
        public static int ParsePlayer(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0 ? id : -1;
        public static int GetRetainedBasicCharacterCount(GameState state, int playerId)
        {
            if (state == null || state.FindPlayer(playerId) == null) throw new ArgumentException("invalid_player");
            var types = ItemTypeRegistry.CreateBuiltIn();
            return state.ItemZones.Items.Count(item => item.ControllerSubject.Kind == ItemSubjectKind.Player && item.ControllerSubject.PlayerId == playerId &&
                types.IsAssignableTo(item.TypeId, "core.basic_character_card") && IsRetainedPlayerCardZone(state, item.ZoneId, playerId));
        }
        private static bool IsRetainedPlayerCardZone(GameState state, string zoneId, int player)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (visited.Add(zoneId))
            {
                var zone = state.ItemZones.Zones.Find(z => z.ZoneId == zoneId);
                if (zone == null) return false;
                if (zone.TemplateId == "core.zone.effect_staging" || zone.TemplateId == "core.zone.player_panel" && zone.OwnerPlayerId == player) return true;
                if (zone.ParentKind == ZoneParentKind.Item) zoneId = state.ItemZones.Items.Find(i => i.ItemId == zone.ParentId)?.ZoneId ?? "";
                else if (zone.ParentKind == ZoneParentKind.Zone) zoneId = zone.ParentId;
                else return false;
            }
            return false;
        }
        public static bool ValidateRetainedBasicCharacters(GameState state, out string reason)
        {
            reason = string.Empty;
            if (state.SetupRecipe == null) return true;
            foreach (var player in state.Players)
            {
                var retention = state.EffectRuntime.EffectNodes.Find(node => node.EffectTypeId == ExpansionSetupFlow.RetentionTypeId &&
                    node.PlayerId == player.PlayerId && Flag(node.ContinuationData, "basicCharacterRetentionCompleted"));
                if (retention == null || GetRetainedBasicCharacterCount(state, player.PlayerId) <= state.SetupRecipe.MaxRetainedBasicCharacterCount) continue;
                var protectedIds = Value(retention.ContinuationData, ExpansionSetupFlow.ProtectedCardsKey)?.Items;
                var types = ItemTypeRegistry.CreateBuiltIn();
                if (protectedIds == null || state.ItemZones.Items.Any(item => item.ControllerSubject.Kind == ItemSubjectKind.Player &&
                    item.ControllerSubject.PlayerId == player.PlayerId && types.IsAssignableTo(item.TypeId, "core.basic_character_card") &&
                    IsRetainedPlayerCardZone(state, item.ZoneId, player.PlayerId) && !protectedIds.Any(id => id.StringValue == item.ItemId)))
                { reason = "basic_character_limit_exceeded"; return false; }
            }
            return true;
        }
        private static bool IsCleanupKeyValid(string key)
        {
            if (key == null) return false;
            if (key.Length == 0) return true;
            var parts = key.Split(':');
            return parts.Length == 2 && parts.All(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value >= 0);
        }
        public static bool TryValidate(GameState state, out string reason)
        {
            reason = "character_runtime_invalid";
            foreach (var node in state.EffectRuntime.EffectNodes)
            {
                var resume = Value(node.ContinuationData, DeferredResumeStageKey);
                if (node.FlowStage != DeferredDependencyStage) { if (resume != null) return false; continue; }
                if (resume?.Kind != NormalizedValueKind.String || resume.StringValue == DeferredDependencyStage ||
                    node.PendingOutcome != EffectPendingOutcome.None || node.Status == EffectNodeStatus.Completed || node.Status == EffectNodeStatus.Failed || node.Status == EffectNodeStatus.Faulted ||
                    !state.EffectRuntime.Blockers.Any(blocker => blocker.OwnerEffectId == node.EffectId && blocker.BlockerKind == "deferred_response_dependency" &&
                        state.EffectRuntime.DeferredResponses.Any(response => response.ResponseRootEffectId == blocker.TargetEffectId))) return false;
            }
            if (!ValidateRetainedBasicCharacters(state, out var limitReason)) { reason = limitReason; return false; }
            if (state.CharacterUses == null || state.CharacterCoverSlots == null || state.FacilityCharacterBindings == null || state.CharacterActionRoundPermissions == null) return false;
            if (state.CharacterUses.Any(use => use == null) || state.CharacterUses.Select(use => use.UseId).Distinct().Count() != state.CharacterUses.Count) return false;
            foreach (var use in state.CharacterUses)
            {
                if (string.IsNullOrEmpty(use.UseId) || !state.EffectRuntime.EffectNodes.Any(node => node.EffectId == use.OwnerEffectId && node.EffectTypeId == UseTypeId && node.PlayerId == use.ExecutingPlayerId && Text(node.ContinuationData, "currentUseId") == use.UseId) || !state.ItemZones.Items.Any(item => item.ItemId == use.CardInstanceId) || state.FindPlayer(use.ExecutingPlayerId) == null || use.ActionRoundSequence < 1 ||
                    use.ModeOrder == null || use.CompletedModes == null || use.SkippedModes == null || use.Modes == null || use.Modes.Count != 2 || use.Modes.Any(mode => mode == null) || use.Modes.Select(mode => mode.Mode).Distinct().Count() != 2 ||
                    use.Modes.Any(mode => mode == null || mode.Mode != "strategy" && mode.Mode != "tactic" || string.IsNullOrEmpty(mode.AbilityId) || !new[] { "normal", "persistent", "one_shot" }.Contains(mode.SkillType) || !IsCleanupKeyValid(mode.LastCleanupKey)) ||
                    use.ModeOrder.Distinct().Count() != use.ModeOrder.Count || use.ModeOrder.Any(mode => mode != "strategy" && mode != "tactic") || use.CompletedModes.Distinct().Count() != use.CompletedModes.Count || use.CompletedModes.Any(mode => !use.ModeOrder.Contains(mode)) ||
                    use.SourceConsumed && string.IsNullOrEmpty(use.DoubleUseSourceItemId) || use.Finished && !use.SelectionCancelled && (use.ModeOrder.Count == 0 || string.IsNullOrEmpty(use.FinishDestinationZoneId) || use.ModeOrder.Any(mode => !use.CompletedModes.Contains(mode) && !use.SkippedModes.Contains(mode)))) return false;
                if (use.SelectionProtocolVersion < 1 || use.SelectionProtocolVersion > 4) return false;
                if (use.SelectionProtocolVersion == 1 && (use.OfferSecondEffect || use.CanOfferSecondEffect || use.SelectionCancelled)) return false;
                var owner = state.EffectRuntime.EffectNodes.Single(node => node.EffectId == use.OwnerEffectId);
                if (use.SkippedModes.Count > 1 || use.SkippedModes.Count == 0 && (!string.IsNullOrEmpty(use.StopCommandId) || !string.IsNullOrEmpty(use.StoppedActivationEffectId))) return false;
                if (use.SkippedModes.Count == 1)
                {
                    if (use.SelectionProtocolVersion < 2 || use.ModeOrder.Count != 2 || use.SkippedModes[0] != use.ModeOrder[1] ||
                        !use.CompletedModes.Contains(use.ModeOrder[0]) || use.CompletedModes.Contains(use.ModeOrder[1]) || string.IsNullOrEmpty(use.StopCommandId)) return false;
                    var stopped = state.EffectRuntime.EffectNodes.Find(node => node.EffectId == use.StoppedActivationEffectId && node.ParentEffectId == use.OwnerEffectId &&
                        node.EffectTypeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId && Text(node.NormalizedArguments, "useId") == use.UseId && Text(node.NormalizedArguments, "mode") == use.SkippedModes[0]);
                    if (stopped == null || use.Finished && (stopped.Status != EffectNodeStatus.Failed || stopped.FailureReason != ModeStoppedReason)) return false;
                    var scope = GetModeOwnedEffects(state, use, stopped);
                    if (!state.EffectRuntime.RuleJournalEntries.Any(entry => entry.CommandId == use.StopCommandId && entry.Detail == ModeStoppedReason && scope.Contains(entry.EntityId)) ||
                        !state.EffectRuntime.EffectNodes.Any(node => node.ParentEffectId == use.OwnerEffectId && node.EffectTypeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId &&
                            Text(node.NormalizedArguments, "mode") == use.ModeOrder[0] && (node.Status == EffectNodeStatus.Completed || node.Status == EffectNodeStatus.Failed))) return false;
                    foreach (var stoppedNode in state.EffectRuntime.EffectNodes.Where(node => Text(node.ContinuationData, StoppedUseKey) == use.UseId))
                        if (!scope.Contains(stoppedNode.EffectId) || stoppedNode.FailureReason != ModeStoppedReason || stoppedNode.PendingOutcome != EffectPendingOutcome.Failed ||
                            state.EffectRuntime.InteractionRequests.Any(request => request.OwnerEffectId == stoppedNode.EffectId && request.AnsweringPlayerId == use.ExecutingPlayerId && request.Status == "open") ||
                            !string.IsNullOrEmpty(stoppedNode.ContinuationBindingId) && !state.EffectRuntime.ContinuationBindings.Any(binding => binding.BindingId == stoppedNode.ContinuationBindingId && binding.Status == ContinuationBindingStatus.Cancelled)) return false;
                }
                if (Number(owner.NormalizedArguments, "selectionProtocolVersion") >= 2 && use.SelectionProtocolVersion != Number(owner.NormalizedArguments, "selectionProtocolVersion")) return false;
                if (use.SelectionProtocolVersion >= 2)
                {
                    if (Number(owner.NormalizedArguments, "selectionProtocolVersion") != use.SelectionProtocolVersion ||
                        !state.EffectRuntime.EffectNodes.Any(node => node.EffectId == owner.ParentEffectId && node.EffectTypeId == QuickActionTypeId && node.PlayerId == use.ExecutingPlayerId && node.ChildEffectIds.Contains(owner.EffectId))) return false;
                    if (use.OfferSecondEffect != Flag(owner.NormalizedArguments, "offerSecondEffect") ||
                        Value(owner.ContinuationData, "canOfferSecondEffect")?.Kind != NormalizedValueKind.Boolean ||
                        use.CanOfferSecondEffect != Flag(owner.ContinuationData, "canOfferSecondEffect")) return false;
                    if (use.ModeOrder.Count == 2 && !use.DoubleUseGranted) return false;
                    if (!use.Finished && owner.FlowStage == "choose_second_mode" && !ShouldOfferSecondMode(use)) return false;
                    if (use.SelectionCancelled && (!use.Finished || use.SourceConsumed || use.ModeOrder.Count != 0 || use.CompletedModes.Count != 0 ||
                        !string.IsNullOrEmpty(use.FinishDestinationZoneId) || use.Modes.Any(mode => mode.Activated) ||
                        state.EffectRuntime.EffectNodes.Any(node => node.ParentEffectId == owner.EffectId && node.EffectTypeId == CharacterAbilityEffectExecutor.ActivationEffectTypeId))) return false;
                }
            }
            if (state.EffectRuntime.EffectNodes.Any(node => Text(node.ContinuationData, StoppedUseKey).Length > 0 &&
                !state.CharacterUses.Any(use => use.UseId == Text(node.ContinuationData, StoppedUseKey) && use.SkippedModes.Count == 1))) return false;
            if (state.CharacterCoverSlots.Any(slot => slot == null) || state.CharacterCoverSlots.Select(slot => slot.SlotId).Distinct().Count() != state.CharacterCoverSlots.Count) return false;
            foreach (var slot in state.CharacterCoverSlots)
            {
                if (string.IsNullOrEmpty(slot.SlotId) || slot.CardInstanceId == null || string.IsNullOrEmpty(slot.SourceEffectId) || slot.BlockedActionRoundSequence < 0 || slot.AllowedActionRounds == null || slot.AllowedActionRounds.Any(round => round != 1 && round != 2) || state.FindPlayer(slot.PlayerId) == null) return false;
                if (slot.CardInstanceId.Length == 0) continue;
                var item = state.ItemZones.Items.Find(value => value.ItemId == slot.CardInstanceId);
                if (item == null || item.SlotId != slot.SlotId || !state.ItemZones.Zones.Any(zone => zone.ZoneId == item.ZoneId && zone.OwnerPlayerId == slot.PlayerId && zone.TemplateId == "core.zone.character_covered")) return false;
            }
            foreach (var item in state.ItemZones.Items.Where(item => state.ItemZones.Zones.Any(zone => zone.ZoneId == item.ZoneId && zone.TemplateId == "core.zone.character_covered")))
                if (state.CharacterCoverSlots.Count(slot => slot.CardInstanceId == item.ItemId) != 1) return false;
            if (state.CharacterActionRoundPermissions.Any(permission => permission == null || permission.ExpiresActionRoundSequence < 1 || state.FindPlayer(permission.PlayerId) == null || !state.EffectRuntime.EffectNodes.Any(node => node.EffectId == permission.SourceEffectId))) return false;
            if (state.FacilityCharacterBindings.Any(binding => binding == null || string.IsNullOrEmpty(binding.BindingId) || !state.ItemZones.Items.Any(item => item.ItemId == binding.CharacterItemId) || !state.ItemZones.Items.Any(item => item.ItemId == binding.FacilityItemId))) return false;
            reason = ""; return true;
        }
        public static EffectStepResult BindFacility(EffectExecutionContext context, string characterItemId, string facilityItemId)
        {
            var character = context.State.ItemZones.Items.Find(item => item.ItemId == characterItemId);
            var facility = context.State.ItemZones.Items.Find(item => item.ItemId == facilityItemId);
            if (character == null || facility == null || character.ControllerSubject.PlayerId != context.Node.PlayerId || facility.ControllerSubject.PlayerId != context.Node.PlayerId ||
                !context.State.ItemZones.Zones.Any(zone => zone.ZoneId == character.ZoneId && (zone.TemplateId == "core.zone.character_persistent" || zone.TemplateId == "core.zone.character_covered")) ||
                !context.State.ItemZones.Zones.Any(zone => zone.ZoneId == facility.ZoneId && zone.TemplateId == "core.zone.city_facility_cell") ||
                context.State.FacilityCharacterBindings.Any(binding => binding.Active && binding.CharacterItemId == characterItemId)) return EffectStepResult.Failed("character_facility_binding_invalid");
            context.State.FacilityCharacterBindings.Add(new FacilityCharacterBindingState { BindingId = StableIdFactory.Create("character_facility_binding", context.Node.EffectId, characterItemId, facilityItemId), CharacterItemId = characterItemId, FacilityItemId = facilityItemId, SourceEffectId = context.Node.EffectId, ControllerPlayerId = context.Node.PlayerId, Active = true });
            return EffectStepResult.Completed();
        }
        public static string ValidateArguments(string typeId, NormalizedValue args)
        {
            if (typeId != LuaDomainEffectTypeIds.SetCharacterDoubleUseRule) return "character_arguments_invalid";
            string[] allowed = new[] { "apiVersion", "player", "scope", "useId", "sourceItemId", "expiresActionRoundSequence", "enabled" };
            if (args?.Kind != NormalizedValueKind.Object || args.Properties.Any(entry => entry.Name != "kind" && entry.Name != "effectTypeId" && !allowed.Contains(entry.Name))) return "character_arguments_invalid";
            if (Number(args, "apiVersion") != 1 || ParsePlayer(Text(args, "player")) < 1) return "character_arguments_invalid";
            if (Text(args, "scope") == "current_use") return (Value(args, "useId") == null || Text(args, "useId").Length > 0) && (Value(args, "enabled") == null || Value(args, "enabled").Kind == NormalizedValueKind.Boolean) && Value(args, "expiresActionRoundSequence") == null ? "" : "character_arguments_invalid";
            return Text(args, "scope") == "action_round" && Value(args, "expiresActionRoundSequence")?.Kind == NormalizedValueKind.Integer && Number(args, "expiresActionRoundSequence") > 0 && Value(args, "useId") == null && Value(args, "sourceItemId") == null ? "" : "character_arguments_invalid";
        }
    }
}
