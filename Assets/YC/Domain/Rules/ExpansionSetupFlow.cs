using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.State;
using YC.Domain.Presentation;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Domain.Rules
{
    /// <summary>主链拥有的开局与盖牌前子树；没有独立的回合推进器。</summary>
    public static class ExpansionSetupFlow
    {
        public const string RetentionTypeId = "setup.basic_character.retain";
        public const string RetentionStartingEvent = "PostEntranceHandRetentionStarting";
        public const string ProtectFromDiscardTypeId = "setup.entrance_discard.protect";
        public const string ProtectedCardsKey = "protectedEntranceHandIds";
        public const string RoundPreparationTypeId = "round.prepare_cover";
        public const string InitialInfluenceTypeId = "setup.initial_influence";
        public const string EnterpriseChoiceInteraction = "setup.enterprise.choose";
        public const string BasicCharacterInteraction = "setup.basic_character.discard";
        public const string LegacyBasicCharacterKeepInteraction = "setup.basic_character.keep";
        public const string SupplyRetirementInteraction = "round.supply.retire";
        public const string ReleaseUnselectedEnterprisesTypeId = "setup.enterprise.release_unselected";
        public const string ActivateExtraEnterpriseTypeId = "setup.enterprise.activate_board";

        public static void Register(EffectRegistry registry)
        {

            EntrepreneurFlow.Register(registry);
            if (!registry.TryGet(RetentionTypeId, out _)) registry.Register(new EffectRegistration(RetentionTypeId, RetainPostEntranceHand, EffectExecutorKind.IntrinsicFlow) { ExecutionDoesNotRetainState = true });
            if (!registry.TryGet(ProtectFromDiscardTypeId, out _)) registry.Register(new EffectRegistration(ProtectFromDiscardTypeId, ProtectFromEntranceDiscard, EffectExecutorKind.IntrinsicFlow) { ExecutionDoesNotRetainState = true });
            if (!registry.TryGet(ReleaseUnselectedEnterprisesTypeId, out _))
                registry.Register(new EffectRegistration(ReleaseUnselectedEnterprisesTypeId, ReleaseUnselectedEnterprises, EffectExecutorKind.Atomic, "1.0.0")
                {
                    ExecutionDoesNotRetainState = true,
                    Validator = spec => ValidateReleaseUnselectedArguments(spec.NormalizedArguments)
                });
            if (!registry.TryGet(ActivateExtraEnterpriseTypeId, out _))
                registry.Register(new EffectRegistration(ActivateExtraEnterpriseTypeId, ActivateExtraEnterprise, EffectExecutorKind.IntrinsicFlow, "1.0.0")
                {
                    ExecutionDoesNotRetainState = true,
                    Validator = spec => ValidateActivateExtraEnterpriseArguments(spec.NormalizedArguments)
                });
            if (!registry.TryGet(RoundPreparationTypeId, out _))
                registry.Register(new EffectRegistration(RoundPreparationTypeId, PrepareRound, EffectExecutorKind.IntrinsicFlow, "2.0.0")
                {
                    ExecutionDoesNotRetainState = true,
                    ExecutionPreservesUniqueReferences = EffectRegistry.BuiltinFlowPublicationProofsEnabled,
                    ExecutionPreservesJournalPrefix = EffectRegistry.BuiltinFlowPublicationProofsEnabled,
                    ExecutionPreservesRuleEventPrefix = EffectRegistry.BuiltinFlowPublicationProofsEnabled
                });
            if (!registry.TryGet(InitialInfluenceTypeId, out _)) registry.Register(new EffectRegistration(InitialInfluenceTypeId, InitialInfluence, EffectExecutorKind.IntrinsicFlow) { ExecutionDoesNotRetainState = true });
        }
        public static EffectSpec RetentionSpec(int player) => EffectSpec.Create(RetentionTypeId, playerId: player);
        public static EffectSpec RoundPreparationSpec(int player) => EffectSpec.Create(RoundPreparationTypeId, playerId: player);
        public static EffectSpec InitialInfluenceSpec(int player) => EffectSpec.Create(InitialInfluenceTypeId, playerId: player);
        private static bool Waiting(EffectExecutionContext context)
        {
            if (context.ChildNodes.Any(n => n.Status == EffectNodeStatus.Failed || n.Status == EffectNodeStatus.Faulted)) throw new InvalidOperationException("setup_child_failed");
            return context.ChildNodes.Any(n => n.Status != EffectNodeStatus.Completed);
        }
        private static List<string> ReadIds(NormalizedValue value) => value?.Kind == NormalizedValueKind.Array ? value.Items.Select(v => v.Kind == NormalizedValueKind.StableReference ? v.ReferenceId : v.StringValue).ToList() : new List<string>();
        private static EffectStepResult Choose(EffectExecutionContext context, string stage, string type, int player, IEnumerable<string> ids, int min, int max, bool decline = false)
        {
            var interaction = new EffectInteractionSpec { InteractionTypeId = type, AnsweringPlayerId = player, Visibility = "owner", PromptKey = type,
                AnswerSchema = "candidate_ids", MinSelections = min, MaxSelections = max, AllowDecline = decline };
            if (type == "setup.influence.optional")
                interaction.Presentation = new GameplayInteractionPresentation { Prompt = new GameplayTextRef("core:interaction.map.initial_influence") };
            interaction.CandidateIds.AddRange(ids.OrderBy(id => id, StringComparer.Ordinal));
            return EffectStepResult.Continue(stage).AddInteraction(PrepareInteraction(context, interaction));
        }
        private static List<string> Selected(EffectExecutionContext context)
        {
            var answer = context.GetLatestInteractionAnswer();
            if (answer?.Kind == NormalizedValueKind.Array) return ReadIds(answer);
            string id = Answer(context);
            return string.IsNullOrEmpty(id) ? new List<string>() : new List<string> { id };
        }
        internal static IEnumerable<ItemInstanceState> ReservedCopies(GameState state, SetupRecipeEntry entry)
        {
            string reserve = FindZone(state, "reserve").ZoneId;
            int count = entry.Quantity * (entry.PerPlayer ? state.Players.Count : 1);
            var ids = new HashSet<string>(Enumerable.Range(0, count).Select(index => StableIdFactory.Create("item",
                state.GameId, entry.DefinitionId, entry.EntryId, index.ToString(System.Globalization.CultureInfo.InvariantCulture))), StringComparer.Ordinal);
            return state.ItemZones.Items.Where(item => item.ZoneId == reserve && ids.Contains(item.ItemId));
        }

        internal static bool ActivateConditionalComponents(EffectExecutionContext context, List<string> boards)
        {
            bool initializedOperators = false;
            var runtimeIds = boards.Select(id => context.Registry.EnterpriseDefinitions.FindEnterprise(context.State.ItemZones.Items.Single(i => i.ItemId == id).DefinitionId).RuntimeId).ToList();
            foreach (var entry in context.State.SetupRecipe.Entries.Where(e => e.Condition.Kind == "enterprise_selected" && runtimeIds.Contains(e.Condition.RuntimeId)))
                foreach (var item in ReservedCopies(context.State, entry))
                    {
                    string destination = context.State.ItemZones.Zones.Single(z => z.LocalZoneId == entry.InitialZoneRole && z.OwnerPlayerId == (entry.PerPlayer ? item.OwnerSubject.PlayerId : -1)).ZoneId;
                    ItemZoneStateMigrator.SetPosition(context.State, item, destination);
                    if (entry.InitialZoneRole == "operator_deck") initializedOperators = true;
                    if (item.PhysicalKind == ItemPhysicalKind.Cube) item.OriginalSupplyZoneId = destination;
                }
            return initializedOperators;
        }
        public static void ActivateAbilityComponents(EffectExecutionContext context, string abilityId)
        {
            if (context?.State?.SetupRecipe == null || string.IsNullOrEmpty(abilityId)) throw new ArgumentException("ability_components_context_invalid");
            foreach (var entry in context.State.SetupRecipe.Entries.Where(e => e.Condition.Kind == "ability_granted" && e.Condition.AbilityId == abilityId))
                foreach (var item in ReservedCopies(context.State, entry).Where(i => !entry.PerPlayer || i.OwnerSubject.PlayerId == context.Node.PlayerId))
                    ItemZoneStateMigrator.SetPosition(context.State, item, FindZone(context.State, entry.InitialZoneRole, entry.PerPlayer ? context.Node.PlayerId : -1).ZoneId);
        }
        private static EffectStepResult ProtectFromEntranceDiscard(EffectExecutionContext context)
        {
            var owner = context.Node;
            while (owner != null && owner.EffectTypeId != RetentionTypeId)
                owner = context.State.EffectRuntime.EffectNodes.Find(node => node.EffectId == owner.ParentEffectId);
            if (owner?.FlowStage != "awaiting_retention_responses" || owner.PlayerId != context.Node.PlayerId)
                return EffectStepResult.Failed("entrance_discard_protection_outside_window");
            var ids = ReadIds(Value(context.Node.NormalizedArguments, "itemIds"));
            var hand = FindZone(context.State, "hand", owner.PlayerId);
            if (ids.Except(context.State.ItemZones.Items.Where(item => item.ZoneId == hand.ZoneId).Select(item => item.ItemId)).Any())
                return EffectStepResult.Failed("entrance_discard_protection_not_in_hand");
            var protectedIds = ReadIds(Value(owner.ContinuationData, ProtectedCardsKey));
            Set(owner, ProtectedCardsKey, Strings(protectedIds.Union(ids)));
            context.Node.Visibility = GameStateVisibilityPolicy.Owner;
            return EffectStepResult.Completed();
        }

        // 玩家入场及其事件结算后，在同一个效果节点内选择并秘密移出多余的手牌。
        private static EffectStepResult RetainPostEntranceHand(EffectExecutionContext context)
        {
            var recipe = context.State.SetupRecipe;
            if (recipe == null) return EffectStepResult.Completed();
            var node = context.Node; int player = node.PlayerId;
            if (Flag(node.ContinuationData, "basicCharacterRetentionCompleted")) return EffectStepResult.Completed();
            var types = ItemTypeRegistry.CreateBuiltIn();
            var hand = FindZone(context.State, "hand", player);
            var handCards = context.State.ItemZones.Items.Where(item => item.ZoneId == hand.ZoneId &&
                item.ControllerSubject.Kind == ItemSubjectKind.Player && item.ControllerSubject.PlayerId == player &&
                types.IsAssignableTo(item.TypeId, "core.character_card")).Select(item => item.ItemId)
                .OrderBy(id => id, StringComparer.Ordinal).ToList();
            if (node.FlowStage == string.Empty && context.Registry.HasEventSubscribers(RetentionStartingEvent))
            {
                node.Visibility = GameStateVisibilityPolicy.Owner;
                return EffectStepResult.Continue("awaiting_retention_responses").AddEvent(new EffectEventRequest
                {
                    EventId = StableIdFactory.Create("event", node.EffectId, RetentionStartingEvent),
                    EventType = RetentionStartingEvent, PlayerId = player, SourceEffectId = node.EffectId, OwnerNodeId = node.EffectId,
                    Visibility = GameStateVisibilityPolicy.Owner, ResponseKind = RuleEventResponseKind.Effects,
                    Payload = Object("keepCount", NormalizedValue.CreateInteger(recipe.BasicCharacterKeepCount), "handItemIds", Strings(handCards))
                });
            }
            if (node.FlowStage == "awaiting_retention_responses" && Waiting(context))
                return EffectStepResult.NoProgress("等待入场后删牌的事件响应。");
            var protectedCards = ReadIds(Value(node.ContinuationData, ProtectedCardsKey));
            if (node.FlowStage == string.Empty || node.FlowStage == "awaiting_retention_responses")
            {
                protectedCards = protectedCards.Intersect(handCards).ToList();
                if (Value(node.ContinuationData, ProtectedCardsKey) != null)
                    Set(node, ProtectedCardsKey, Strings(protectedCards));
                var candidates = handCards.Except(protectedCards).ToList();
                int discardCount = Math.Min(candidates.Count, handCards.Count - recipe.BasicCharacterKeepCount);
                if (discardCount <= 0)
                {
                    Set(node, "basicCharacterRetentionCompleted", NormalizedValue.CreateBoolean(true));
                    node.Visibility = GameStateVisibilityPolicy.Owner;
                    return EffectStepResult.Completed(Object("retainedCount", NormalizedValue.CreateInteger(handCards.Count),
                        "retiredCount", NormalizedValue.CreateInteger(0))).WithFlowStage("finished");
                }
                Set(node, "initialBasicCharacterIds", Strings(handCards));
                if (discardCount == candidates.Count)
                {
                    Set(node, "selectedBasicCharacterDiscardIds", Strings(candidates));
                    return EffectStepResult.Continue("retire_selected_basic");
                }
                return Choose(context, "choose_basic_character_discards", BasicCharacterInteraction, player, candidates, discardCount, discardCount);
            }
            var frozen = ReadIds(Value(node.ContinuationData, "initialBasicCharacterIds"));
            int keepCount = Math.Max(recipe.BasicCharacterKeepCount, protectedCards.Count);
            int requiredDiscards = Math.Max(0, frozen.Count - keepCount);
            if (node.FlowStage == "choose_basic_character_discards")
            {
                var selected = Selected(context);
                if (selected.Count != requiredDiscards || selected.Distinct().Count() != selected.Count) return EffectStepResult.Failed("basic_character_discard_count_invalid");
                if (selected.Any(id => !frozen.Contains(id) || protectedCards.Contains(id))) return EffectStepResult.Failed("basic_character_candidate_changed");
                Set(node, "selectedBasicCharacterDiscardIds", Strings(selected));
                return EffectStepResult.Continue("retire_selected_basic");
            }
            // 仅续跑已经接受答案的旧档阶段；旧keep待选由正式命令入口明确拒绝。
            // 旧selectedBasicCharacterIds始终表示保留集合，不能按新弃牌集合解释。
            if (node.FlowStage == "choose_basic_characters")
            {
                var selected = Selected(context);
                if (selected.Count != recipe.BasicCharacterKeepCount || selected.Distinct().Count() != selected.Count) return EffectStepResult.Failed("basic_character_keep_count_invalid");
                var initial = ReadIds(Value(node.ContinuationData, "initialBasicCharacterIds"));
                if (selected.Any(id => !initial.Contains(id)) || initial.Any(id => !context.State.ItemZones.Items.Any(i => i.ItemId == id && i.ZoneId == hand.ZoneId && i.ControllerSubject.Kind == ItemSubjectKind.Player && i.ControllerSubject.PlayerId == player && types.IsAssignableTo(i.TypeId, "core.basic_character_card")))) return EffectStepResult.Failed("basic_character_candidate_changed");
                Set(node, "selectedBasicCharacterIds", Strings(selected));
                return EffectStepResult.Continue("retire_unselected_basic");
            }
            if (node.FlowStage != "retire_selected_basic" && node.FlowStage != "retire_unselected_basic") throw new InvalidOperationException("basic_character_retention_stage_invalid");
            var retained = node.FlowStage == "retire_unselected_basic" ? ReadIds(Value(node.ContinuationData, "selectedBasicCharacterIds")) :
                frozen.Except(ReadIds(Value(node.ContinuationData, "selectedBasicCharacterDiscardIds"))).ToList();
            var retired = node.FlowStage == "retire_selected_basic" ? ReadIds(Value(node.ContinuationData, "selectedBasicCharacterDiscardIds")) : frozen.Except(retained).ToList();
            if (frozen.Distinct().Count() != frozen.Count ||
                retained.Count != keepCount || retained.Distinct().Count() != retained.Count || retained.Any(id => !frozen.Contains(id)) || protectedCards.Except(retained).Any() ||
                retired.Count != requiredDiscards || retired.Distinct().Count() != retired.Count || retired.Any(id => !frozen.Contains(id)) ||
                !handCards.SequenceEqual(frozen.OrderBy(id => id, StringComparer.Ordinal)))
                return EffectStepResult.Failed("basic_character_candidate_changed");
            // 一次整组转移与完成事实共同提交；公开结果只包含数量。
            var request = new ItemTransferRequest { ExecutingPlayerId = player, ItemIds = retired, ExpectedSource = new ItemPositionRef { ZoneId = hand.ZoneId }, Destination = new ZoneRef { ZoneId = FindZone(context.State, "secret_retired").ZoneId }, InsertionKind = "unordered", OperationProfileId = "core.character_card_transfer", CarrierPolicyId = "preserve", RequiredCount = retired.Count };
            var service = new ItemTransferService(); var valid = service.Validate(context.State, request);
            if (!valid.IsValid) return EffectStepResult.Failed(valid.ReasonCode);
            service.RelocateItems(context, request);
            Set(node, "retiredBasicCharacterIds", Strings(retired)); Set(node, "basicCharacterRetentionCompleted", NormalizedValue.CreateBoolean(true));
            node.Visibility = GameStateVisibilityPolicy.Owner;
            return EffectStepResult.Completed(Object("retainedCount", NormalizedValue.CreateInteger(retained.Count), "retiredCount", NormalizedValue.CreateInteger(retired.Count))).WithFlowStage("finished");
        }
        internal static EffectStepResult ChooseInitialInfluenceSlot(EffectExecutionContext context, IReadOnlyList<string> slots) =>
            Choose(context, "awaiting_target", "setup.influence.optional", context.Node.PlayerId, slots, 0, 1, true);

        private static EffectStepResult InitialInfluence(EffectExecutionContext context)
        {
            if (context.State.Players.Count != 2 || context.Node.PlayerId == context.State.StartPlayerId) return EffectStepResult.Completed();
            if (context.Node.FlowStage == string.Empty)
                return EffectStepResult.Continue("placing_initial_influence").AddChild(
                    InfluenceEffectSpecFactory.CreatePlaceInfluence(context.Node.PlayerId, "", "setup.initial_influence"));
            // 兼容此前由准备阶段直接打开的待答选位。
            if (context.Node.FlowStage == "awaiting_initial_influence")
            {
                var selected = Selected(context); if (selected.Count == 0) return EffectStepResult.Completed();
                if (selected.Count != 1) return EffectStepResult.Failed("initial_influence_invalid");
                return EffectStepResult.Continue("placing_initial_influence").AddChild(InfluenceEffectSpecFactory.CreatePlaceInfluence(context.Node.PlayerId, selected[0], "setup.initial_influence"));
            }
            if (context.Node.FlowStage != "placing_initial_influence") throw new InvalidOperationException("initial_influence_stage_invalid");
            if (Waiting(context)) return EffectStepResult.NoProgress("等待初始影响力。");
            return EffectStepResult.Completed();
        }
        private static EffectStepResult PrepareRound(EffectExecutionContext context)
        {
            var node = context.Node; var order = context.State.EffectRuntime.PlayerOrderSnapshot;
            if (context.State.SetupRecipe == null) return EffectStepResult.Completed();
            if (node.FlowStage == string.Empty) { Set(node, "nextIndex", NormalizedValue.CreateInteger(0)); return EffectStepResult.Continue("choose_red_zone_upgrade"); }
            int index = Number(node.ContinuationData, "nextIndex");
            int openRound = order.Count == 4 ? 4 : order.Count == 3 ? 5 : 6;
            if (node.FlowStage == "choose_red_zone_upgrade" || node.FlowStage == "awaiting_red_zone_upgrade" || node.FlowStage == "resolving_red_zone_upgrade")
            {
                if (context.State.SetupRecipe.EnterpriseEntrance && context.State.Round == openRound && index < order.Count)
                {
                    if (node.FlowStage == "resolving_red_zone_upgrade") { if (Waiting(context)) return EffectStepResult.NoProgress("等待企业升级。"); Set(node, "nextIndex", NormalizedValue.CreateInteger(index + 1)); return EffectStepResult.Continue("choose_red_zone_upgrade"); }
                    var query = new EnterpriseStateQuery(context.Registry.EnterpriseDefinitions);
                    var candidates = context.Registry.OperationCandidates.Apply(context.State, node, order[index], OperationCandidateQuery.Upgrade,
                        query.GetEnterpriseItemIds(context.State).Where(id => query.CanUpgrade(context.State, order[index], id)));
                    if (candidates.Count == 0)
                    {
                        Set(node, "nextIndex", NormalizedValue.CreateInteger(index + 1));
                        return EffectStepResult.Continue("choose_red_zone_upgrade");
                    }
                    if (node.FlowStage == "choose_red_zone_upgrade") return Choose(context, "awaiting_red_zone_upgrade", "round.enterprise.upgrade", order[index], candidates, 1, 1);
                    string selected = Answer(context); if (!candidates.Contains(selected)) return EffectStepResult.Failed("enterprise_choice_invalid");
                    return EffectStepResult.Continue("resolving_red_zone_upgrade").AddChild(EnterpriseEffectExecutor.UpgradeSpec(order[index], selected, 1));
                }
                Set(node, "nextIndex", NormalizedValue.CreateInteger(0)); return EffectStepResult.Continue("choose_supply_retirement");
            }
            if (node.FlowStage == "retiring_supply_layer")
            {
                if (Waiting(context)) return EffectStepResult.NoProgress("等待供应设施退场。");
                var slot = Text(node.ContinuationData, "originalSupplySlotZoneId");
                var refill = EffectStepResult.Continue("refilling_supply");
                if (FacilityLayerQuery.ResolveSupply(context.State, slot).ItemIds.Count == 0)
                    refill.AddChild(RefillSpec(order[index], slot));
                return refill;
            }
            if (node.FlowStage == "choose_supply_retirement" || node.FlowStage == "awaiting_supply_retirement" || node.FlowStage == "refilling_supply")
            {
                int count = InfectedRoundRules.GetSupplyRetirementCount(context.State, order.Count);
                if (index >= count)
                {
                    Set(node, "nextIndex", NormalizedValue.CreateInteger(0));
                    return EffectStepResult.Continue("entrepreneur_faces");
                }
                if (node.FlowStage == "refilling_supply") { if (Waiting(context)) return EffectStepResult.NoProgress("等待供应补牌。"); Set(node, "nextIndex", NormalizedValue.CreateInteger(index + 1)); return EffectStepResult.Continue("choose_supply_retirement"); }
                var supply = FacilityLayerQuery.Supply(context.State).Where(layer => layer.TopItemId.Length != 0)
                    .ToDictionary(layer => layer.TopItemId, StringComparer.Ordinal);
                if (supply.Count == 0) { Set(node, "nextIndex", NormalizedValue.CreateInteger(index + 1)); return EffectStepResult.Continue("choose_supply_retirement"); }
                if (node.FlowStage == "choose_supply_retirement" || !supply.TryGetValue(Answer(context), out var selected))
                {
                    // 旧确认档可能还存着下层卡候选，当前请求使用重新核对的层顶。
                    var candidates = context.State.ItemZones.Items.Where(item => supply.ContainsKey(item.ItemId)).Select(item => item.ItemId);
                    return Choose(context, "awaiting_supply_retirement", SupplyRetirementInteraction, order[index], candidates, 1, 1);
                }
                string slot = selected.SlotZoneId;
                Set(node, "originalSupplySlotZoneId", NormalizedValue.CreateString(slot));
                var transfer = ItemMovementV4.TransferSpec(order[index], new[] { selected.TopItemId }, slot,
                    FindZone(context.State, "retired").ZoneId, "unordered", 1);
                if (selected.ItemIds.Count > 1)
                    return EffectStepResult.Continue("retiring_supply_layer").AddChild(transfer);
                return EffectStepResult.Continue("refilling_supply").AddChild(transfer).AddChild(RefillSpec(order[index], slot));
            }
            if (node.FlowStage == "entrepreneur_faces" || node.FlowStage == "awaiting_entrepreneur_face")
            {
                if (!EntrepreneurFlow.Enabled(context.State) || !new[] { 1, 3, 5, 7 }.Contains(context.State.Round)) return EffectStepResult.Completed();
                if (node.FlowStage == "awaiting_entrepreneur_face")
                {
                    if (Waiting(context)) return EffectStepResult.NoProgress("等待回合抉择。");
                    Set(node, "nextIndex", NormalizedValue.CreateInteger(index + 1));
                    return EffectStepResult.Continue("entrepreneur_faces");
                }
                if (index >= order.Count) return EffectStepResult.Completed();
                return EffectStepResult.Continue("awaiting_entrepreneur_face").AddChild(EntrepreneurFlow.FaceSpec(order[index]));
            }
            throw new InvalidOperationException("round_preparation_stage_invalid");
        }

        public static string ValidateReleaseUnselectedArguments(NormalizedValue args) =>
            args?.Kind == NormalizedValueKind.Object &&
            args.Properties.All(p => new[] { "kind", "effectTypeId", "apiVersion", "player" }.Contains(p.Name)) &&
            Value(args, "apiVersion")?.Kind == NormalizedValueKind.Integer &&
            Number(args, "apiVersion") == 1 &&
            CharacterLifecycleService.ParsePlayer(Text(args, "player")) > 0
                ? ""
                : "unsupported_release_unselected_enterprises_spec";

        public static string ValidateActivateExtraEnterpriseArguments(NormalizedValue args) =>
            args?.Kind == NormalizedValueKind.Object &&
            args.Properties.All(p => new[] { "kind", "effectTypeId", "apiVersion", "player", "enterpriseItemId" }.Contains(p.Name)) &&
            Value(args, "apiVersion")?.Kind == NormalizedValueKind.Integer &&
            Number(args, "apiVersion") == 1 &&
            CharacterLifecycleService.ParsePlayer(Text(args, "player")) > 0 &&
            !string.IsNullOrWhiteSpace(Text(args, "enterpriseItemId"))
                ? ""
                : "unsupported_activate_enterprise_board_spec";

        private static EffectStepResult ReleaseUnselectedEnterprises(EffectExecutionContext context)
        {
            string error = ValidateReleaseUnselectedArguments(context.Node.NormalizedArguments);
            if (error.Length > 0) return EffectStepResult.Failed(error);
            if (!PreparationFrameworkFlow.BoardsReleased(context.State)) return EffectStepResult.Failed("enterprise_boards_not_released");
            string secretZone = FindZone(context.State, "secret_retired").ZoneId;
            string reserveZone = FindZone(context.State, "reserve").ZoneId;
            var released = new List<string>();
            foreach (var item in context.State.ItemZones.Items.Where(i => i.ZoneId == secretZone &&
                context.Registry.EnterpriseDefinitions.HasEnterprise(i.DefinitionId)).OrderBy(i => i.ItemId, StringComparer.Ordinal).ToList())
            {
                var from = new ItemPositionRef { ZoneId = item.ZoneId, SlotId = item.SlotId };
                item.ControllerSubject = new ItemSubjectRef();
                ItemZoneStateMigrator.SetPosition(context.State, item, reserveZone);
                context.Node.PositionChanges.Add(new ItemPositionChange { ItemId = item.ItemId, From = from, To = new ItemPositionRef { ZoneId = reserveZone, SlotId = item.SlotId } });
                released.Add(item.ItemId);
            }
            return EffectStepResult.Completed(Object("releasedItemIds", Strings(released)));
        }

        private static EffectStepResult ActivateExtraEnterprise(EffectExecutionContext context)
        {
            string error = ValidateActivateExtraEnterpriseArguments(context.Node.NormalizedArguments);
            if (error.Length > 0) return EffectStepResult.Failed(error);
            if (!PreparationFrameworkFlow.BoardsReleased(context.State)) return EffectStepResult.Failed("enterprise_boards_not_released");
            var node = context.Node;
            string boardId = Text(node.NormalizedArguments, "enterpriseItemId");
            var board = context.State.ItemZones.Items.SingleOrDefault(i => i.ItemId == boardId);
            var definition = board == null ? null : context.Registry.EnterpriseDefinitions.FindEnterprise(board.DefinitionId);
            if (board == null || definition == null) return EffectStepResult.Failed("invalid_enterprise_target");

            if (node.FlowStage == string.Empty)
            {
                string reserveZone = FindZone(context.State, "reserve").ZoneId;
                string secretZone = FindZone(context.State, "secret_retired").ZoneId;
                string displayZone = FindZone(context.State, "enterprises").ZoneId;
                if (board.ZoneId != reserveZone && board.ZoneId != secretZone && board.ZoneId != displayZone)
                    return EffectStepResult.Failed("enterprise_source_zone_invalid");
                if (board.ZoneId != displayZone)
                {
                    var from = new ItemPositionRef { ZoneId = board.ZoneId, SlotId = board.SlotId };
                    board.OwnerSubject = ItemSubjectRef.Player(node.PlayerId);
                    board.ControllerSubject = new ItemSubjectRef();
                    ItemZoneStateMigrator.SetPosition(context.State, board, displayZone);
                    node.PositionChanges.Add(new ItemPositionChange { ItemId = board.ItemId, From = from, To = new ItemPositionRef { ZoneId = displayZone, SlotId = board.SlotId } });
                }
                else if (board.OwnerSubject.Kind == ItemSubjectKind.None)
                {
                    board.OwnerSubject = ItemSubjectRef.Player(node.PlayerId);
                }
                foreach (var player in context.State.Players.ToArray())
                    EnterpriseStateQuery.EnsureCooperationTrack(context.State, boardId, player.PlayerId);

                if (definition.DepartmentRewardPolicy == "active_department")
                {
                    var deptDisplay = FindZone(context.State, "departments");
                    foreach (var entry in context.State.SetupRecipe.Entries.Where(e => e.InitialZoneRole == "departments" &&
                        e.Condition.Kind == "enterprise_selected" && e.Condition.RuntimeId == definition.RuntimeId))
                        foreach (var item in ReservedCopies(context.State, entry).ToList())
                            ItemZoneStateMigrator.SetPosition(context.State, item, deptDisplay.ZoneId);
                    EnterpriseStateQuery.EnsureDepartmentSlot(context.State, boardId);
                }

                bool operators = ActivateConditionalComponents(context, new List<string> { boardId });
                Set(node, "shuffleRequired", NormalizedValue.CreateBoolean(operators));

                if (definition.DepartmentRewardPolicy == "active_department" &&
                    string.IsNullOrEmpty(new EnterpriseStateQuery(context.Registry.EnterpriseDefinitions).GetActiveDepartmentItemId(context.State, boardId)))
                {
                    var deptDisplay = FindZone(context.State, "departments");
                    var departments = context.State.ItemZones.Items.Where(i => i.ZoneId == deptDisplay.ZoneId &&
                        context.Registry.EnterpriseDefinitions.FindDepartment(i.DefinitionId)?.EnterpriseRuntimeId == definition.RuntimeId).ToList();
                    if (departments.Count > 0)
                        return Choose(context, "awaiting_department", "setup.department.choose", node.PlayerId, departments.Select(i => i.ItemId), 1, 1);
                }

                if (operators)
                {
                    var shuffle = EffectSpec.Create(DeckShuffleEffectExecutor.TypeId,
                        Object("apiVersion", NormalizedValue.CreateInteger(1), "player", NormalizedValue.CreateString(node.PlayerId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            "deckZone", Object("zoneId", NormalizedValue.CreateString(FindZone(context.State, "operator_deck").ZoneId))), node.PlayerId);
                    shuffle.StableKey = "extra_enterprise_operator_shuffle:" + boardId;
                    return EffectStepResult.Continue("shuffling").AddChild(shuffle);
                }
                return EffectStepResult.Completed(Object("enterpriseItemId", NormalizedValue.CreateString(boardId))).WithFlowStage("finished");
            }
            if (node.FlowStage == "awaiting_department")
            {
                var deptDisplay = FindZone(context.State, "departments");
                var departments = context.State.ItemZones.Items.Where(i => i.ZoneId == deptDisplay.ZoneId &&
                    context.Registry.EnterpriseDefinitions.FindDepartment(i.DefinitionId)?.EnterpriseRuntimeId == definition.RuntimeId).ToList();
                string selected = Answer(context);
                if (!departments.Any(i => i.ItemId == selected)) return EffectStepResult.Failed("department_choice_invalid");
                EnterpriseStateQuery.InstallDepartment(context.State, boardId, selected);
                if (Flag(node.ContinuationData, "shuffleRequired"))
                {
                    var shuffle = EffectSpec.Create(DeckShuffleEffectExecutor.TypeId,
                        Object("apiVersion", NormalizedValue.CreateInteger(1), "player", NormalizedValue.CreateString(node.PlayerId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                            "deckZone", Object("zoneId", NormalizedValue.CreateString(FindZone(context.State, "operator_deck").ZoneId))), node.PlayerId);
                    shuffle.StableKey = "extra_enterprise_operator_shuffle:" + boardId;
                    return EffectStepResult.Continue("shuffling").AddChild(shuffle);
                }
                return EffectStepResult.Completed(Object("enterpriseItemId", NormalizedValue.CreateString(boardId), "departmentItemId", NormalizedValue.CreateString(selected))).WithFlowStage("finished");
            }
            if (node.FlowStage == "shuffling")
            {
                if (Waiting(context)) return EffectStepResult.NoProgress("等待干员牌堆洗牌。");
                return EffectStepResult.Completed(Object("enterpriseItemId", NormalizedValue.CreateString(boardId))).WithFlowStage("finished");
            }
            if (node.FlowStage == "finished") return EffectStepResult.Completed(node.NormalizedResult);
            return EffectStepResult.Failed("activate_extra_enterprise_stage_invalid");
        }
    }
}
