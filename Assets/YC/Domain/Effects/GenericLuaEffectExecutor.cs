using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.Domain.Scoring;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Presentation;
using YC.Domain.Facilities;
using YC.Domain.Cards;
using YC.Domain.Items;

namespace YC.Domain.Effects
{
    /// <summary>
    /// Lua 首批契约的宿主执行器。尚未迁移的类型仍保留注册和明确失败语义；
    /// 已接入的类型在这里直接修改领域状态或挂接正式子 Effect。
    /// </summary>
    public static class LuaDomainEffectTypeIds
    {
        public const string ChoiceExecutionInteraction = "effect.choice.execute";
        public const string Choice = "effect.flow.choice";
        // 仅用于识别并拒绝旧规格；不暴露、编译或注册为可执行Effect。
        public const string Repeat = "effect.flow.repeat";
        public const string RollDice = "effect.random.roll_dice";
        public const string ResourceDiscount = "effect.resource.discount";
        public const string ResourceSell = "effect.resource.sell";
        public const string LoseScore = "effect.score.lose";
        public const string PlaceRoad = "effect.influence.place_road";
        public const string OperateToken = "effect.token.operate";
        public const string ShuffleFacilityDeck = "effect.facility.shuffle_deck";
        public const string MoveFacilityCard = "effect.facility.move_card";
        public const string RotateFacilityCard = "effect.facility.rotate_card";
        public const string RevealCharacterCard = "effect.character.reveal";
        public const string SetCharacterDoubleUseRule = "effect.character.double_use_rule";
        public const string MoveCharacterCard = "effect.character.move";
        public const string ActivateCharacterEffect = "effect.character.activate_effect";
        public const string CharacterCardModeInteraction = "character.card.mode";
        public const string DispatchOperator = "effect.operator.dispatch";
        public const string UpgradeEnterprise = "effect.enterprise.upgrade";
        public const string ActivateEnterpriseSpecial = "effect.enterprise.activate_special";
        public const string SwitchDepartment = "effect.enterprise.switch_department";
        public const string OverrideNextStartPlayer = "effect.round.override_start_player";
        public const string ExecuteMainAction = "effect.main_action.execute";
        public const string MainActionEntrySelectionInteraction = "effect.main_action.select_entry";
        public const string OpenPlayerTaskGroup = "effect.task_group.open";
        public const string MainActionDeploy = "effect.main_action.deploy";
        public const string MainActionDispatch = "effect.main_action.dispatch";
        public const string MainActionBuild = "effect.main_action.build";
        public const string MainActionMoveCity = "effect.main_action.move_city";
        public const string MainActionSpecial = "effect.main_action.special";
        public const string DeclareCityStyle = "effect.city_style.declare";
    }

    public sealed class GenericLuaEffectExecutor
    {
        public const string ChoiceDefinitionVersion="3.1.0";
        public static string ValidateSavedChoiceVersion(string version,bool runtime=false)=>version==ChoiceDefinitionVersion||!runtime&&string.IsNullOrEmpty(version)?"":"choice_effect_outcome_version_unsupported";
        public static string ResolveChoiceInteractionType(string requested, bool hasExecutableBranches) =>
            hasExecutableBranches && (string.IsNullOrEmpty(requested) || requested == "lua.choice")
                ? LuaDomainEffectTypeIds.ChoiceExecutionInteraction
                : string.IsNullOrEmpty(requested) ? "lua.choice" : requested;
        public const string ImmediateMainActionVersion = "3.0.0";
        public static string ValidateSavedMainActionVersion(string version, bool runtimeNode = false) =>
            version == ImmediateMainActionVersion || !runtimeNode && string.IsNullOrEmpty(version) ? "" : "immediate_main_action_version_unsupported";
        private readonly string effectTypeId;

        private GenericLuaEffectExecutor(string effectTypeId)
        {
            this.effectTypeId = effectTypeId;
        }

        public static void Register(EffectRegistry registry)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            AllocationEffects.Register(registry);
            CityStyleMarkerReturnChoice.Register(registry);
            TransferCountChoiceFlow.Register(registry);
            CarrierTokenPairReturnChoice.Register(registry);
            OrdinarySpecialActionChoice.Register(registry);
            ContentPrimitiveEffectExecutor.Register(registry);
            ResourceCollectionEffectExecutor.Register(registry);
            RouteResourceSelectionEffectExecutor.Register(registry);
            CityStyleDeclarationEffectExecutor.Register(registry);
            ItemTransferEffectExecutor.Register(registry);
            DeckShuffleEffectExecutor.Register(registry);

            YC.Domain.Cards.CharacterLifecycleService.Register(registry);
            YC.Domain.Cards.CharacterContentEffectExecutor.Register(registry);
            EventCardEffectExecutor.RegisterSkipChoice(registry);
            DiceRollEffectExecutor.Register(registry);
            YC.Domain.Movement.MapOperationEffectExecutor.Register(registry);
            YC.Domain.Enterprises.EnterpriseEffectExecutor.Register(registry);
            string[] effectTypeIds =
            {
                LuaDomainEffectTypeIds.Choice,
                LuaDomainEffectTypeIds.ResourceDiscount,
                LuaDomainEffectTypeIds.ResourceSell,
                LuaDomainEffectTypeIds.LoseScore,
                LuaDomainEffectTypeIds.RotateFacilityCard,
                LuaDomainEffectTypeIds.RevealCharacterCard,
                LuaDomainEffectTypeIds.OverrideNextStartPlayer,
                LuaDomainEffectTypeIds.ExecuteMainAction,
                LuaDomainEffectTypeIds.OpenPlayerTaskGroup,
                LuaDomainEffectTypeIds.MainActionDeploy,
                LuaDomainEffectTypeIds.MainActionDispatch,
                LuaDomainEffectTypeIds.MainActionBuild,
                LuaDomainEffectTypeIds.MainActionMoveCity,
                LuaDomainEffectTypeIds.MainActionSpecial,
                LuaDomainEffectTypeIds.DeclareCityStyle
            };

            for (int i = 0; i < effectTypeIds.Length; i++)
            {
                EffectRegistration ignored;
                if (registry.TryGet(effectTypeIds[i], out ignored)) continue;
                var executor = new GenericLuaEffectExecutor(effectTypeIds[i]);
                registry.Register(new EffectRegistration(
                    effectTypeIds[i],
                    executor.Execute,
                    effectTypeIds[i] == LuaDomainEffectTypeIds.Choice || effectTypeIds[i] == LuaDomainEffectTypeIds.ExecuteMainAction
                        ? EffectExecutorKind.IntrinsicFlow : EffectExecutorKind.Atomic,
                    effectTypeIds[i] == LuaDomainEffectTypeIds.ExecuteMainAction ? ImmediateMainActionVersion : effectTypeIds[i]==LuaDomainEffectTypeIds.Choice ? ChoiceDefinitionVersion : "1.0.0")
                {
                    Validator = Validate,
                    ExecutionDoesNotRetainState = effectTypeIds[i] == LuaDomainEffectTypeIds.Choice || effectTypeIds[i] == LuaDomainEffectTypeIds.LoseScore ||
                        effectTypeIds[i] == LuaDomainEffectTypeIds.ExecuteMainAction || effectTypeIds[i] == LuaDomainEffectTypeIds.RotateFacilityCard,
                    // Choice只生成脱离状态的结果/子式/请求，扣分仅写标量；实际外部回调仍撤销该证明。
                    ExecutionPreservesUniqueReferences = effectTypeIds[i] == LuaDomainEffectTypeIds.Choice || effectTypeIds[i] == LuaDomainEffectTypeIds.LoseScore,
                    ExecutionPreservesJournalPrefix = effectTypeIds[i] == LuaDomainEffectTypeIds.Choice || effectTypeIds[i] == LuaDomainEffectTypeIds.LoseScore
                });
            }
        }

        private EffectStepResult Execute(EffectExecutionContext context)
        {
            if (effectTypeId == LuaDomainEffectTypeIds.Choice)
            {
                return ExecuteChoice(context);
            }

            if (effectTypeId == LuaDomainEffectTypeIds.RotateFacilityCard)
            {
                string id = ItemTransferEffectExecutor.Text(context.Node.NormalizedArguments, "itemId");
                var item = context.State.ItemZones.Items.Find(i => i.ItemId == id);
                if (item == null || !YC.Domain.Facilities.FacilityLayerQuery.IsInCity(context.State, id, item.ControllerSubject.PlayerId))
                    return EffectStepResult.Failed("facility_not_in_city");
                if (!YC.Domain.Facilities.FacilityLayerQuery.DeclaredItemIds(context.State, item.ControllerSubject.PlayerId).Contains(id))
                {
                    item.LocalState.Properties.RemoveAll(e => e.Name == "orientation");
                    item.LocalState.Properties.Add(new NormalizedValueEntry { Name = "orientation", Value = NormalizedValue.CreateInteger(90) });
                    item.LocalState = NormalizedValue.CreateObject(item.LocalState.Properties);
                }
                return EffectStepResult.Completed();
            }

            if (effectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction)
            {
                return ExecuteMainAction(context);
            }

            if (effectTypeId == LuaDomainEffectTypeIds.LoseScore)
            {
                return ExecuteLoseScore(context);
            }

            // 注册 API 名称不等于规则已实现。静默 Completed 会吞掉整条卡面效果，
            // 让跑局和恢复测试产生假阳性；未迁移的合同必须由内核 fail-stop。
            throw new InvalidOperationException("Lua Effect 尚未实现宿主结算：" + effectTypeId);
        }

        private static EffectStepResult ExecuteChoice(EffectExecutionContext context)
        {
            if (context == null || context.Node == null)
            {
                return EffectStepResult.Failed("lua_choice_context_invalid");
            }

            if(context.Node.FlowStage=="branch_completed")
            {
                var failed=context.ChildNodes.FirstOrDefault(n=>n.Status==EffectNodeStatus.Failed);
                if(failed!=null)return EffectStepResult.Failed(failed.FailureReason,context.Node.NormalizedResult);
                if(context.ChildNodes.Any(n=>n.Status!=EffectNodeStatus.Completed))return EffectStepResult.NoProgress("等待所选分支的实际效果完成。");
                return EffectStepResult.Completed(context.Node.NormalizedResult);
            }
            string argumentError = ValidateChoiceArguments(context.Node.NormalizedArguments);
            if (argumentError.Length > 0) return EffectStepResult.Failed(argumentError);
            if (ItemTransferEffectExecutor.Value(context.Node.NormalizedArguments, "amountRange") != null)
                return ExecuteAmountChoice(context);
            List<string> candidates = ReadStringArray(context.Node.NormalizedArguments, "options");
            if (candidates.Count == 0 && ReadInteger(context.Node.NormalizedArguments, "minSelections", 1) == 0)
                return EffectStepResult.Completed(ChoiceResult(context.Node.NormalizedArguments, NormalizedValue.CreateNull()));
            if (candidates.Count == 0) return EffectStepResult.Failed("lua_choice_no_candidates");

            int minSelections = ReadInteger(context.Node.NormalizedArguments, "minSelections", 1);
            int maxSelections = ReadInteger(context.Node.NormalizedArguments, "maxSelections", minSelections);
            if (context.Node.NestedGroupSizes.Count > 0 && (minSelections < 0 || minSelections > 1 || maxSelections != 1 ||
                context.Node.NestedGroupSizes.Count != candidates.Count || minSelections == 0 && context.Node.NestedGroupSizes.Any(size => size <= 0)))
                return EffectStepResult.Failed("choice_branch_selection_contract_invalid");
            if (minSelections < 0 || maxSelections < 1 || maxSelections < minSelections || maxSelections > candidates.Count)
            {
                return EffectStepResult.Failed("lua_choice_selection_range_invalid");
            }
            if (string.Equals(ReadString(context.Node.NormalizedArguments, "interactionType", ""), LuaDomainEffectTypeIds.CharacterCardModeInteraction, StringComparison.Ordinal))
            {
                int answeringPlayer = ReadPlayerId(context.Node.NormalizedArguments, context.Node.PlayerId);
                string cardId = ReadReference(context.Node.NormalizedArguments, "cardInstanceId");
                ItemInstanceState cardItem = context.State.ItemZones?.Items.Find(item => item.ItemId == cardId);
                if (context.State.FindPlayer(answeringPlayer) == null ||
                    cardItem == null ||
                    !ItemTypeRegistry.CreateBuiltIn().IsAssignableTo(cardItem.TypeId, "core.character_card") ||
                    CharacterLifecycleService.GetDefinition(context.State, cardId) == null)
                {
                    return EffectStepResult.Failed("lua_choice_character_card_invalid");
                }
                var visible = new ItemZoneQuery().Project(context.State, GameStateViewer.Player(answeringPlayer));
                if (visible == null || !visible.Items.Any(item => item.ItemId == cardId))
                {
                    return EffectStepResult.Failed("lua_choice_character_card_not_visible");
                }
            }

            if (context.Node.FlowStage == "awaiting_choice")
            {
                NormalizedValue answer = context.GetLatestInteractionAnswer();
                if (answer == null) return EffectStepResult.NoProgress("Lua Choice 尚未收到回答。");
                if (minSelections == 0 && answer.Kind == NormalizedValueKind.Boolean && !answer.BooleanValue)
                    return EffectStepResult.Completed(ChoiceResult(context.Node.NormalizedArguments, NormalizedValue.CreateNull()));
                // UI 使用候选引用数组，诊断/旧命令可能使用字符串或单个引用。
                // continuation 只消费规范结果，不能依赖提交入口的编码形状。
                var values = answer.Kind == NormalizedValueKind.Array
                    ? answer.Items : new List<NormalizedValue> { answer };
                var selected = new List<NormalizedValue>();
                foreach (var value in values)
                {
                    if (value == null) return EffectStepResult.Failed("lua_choice_answer_invalid");
                    string id = value.Kind == NormalizedValueKind.String ? value.StringValue :
                        value.Kind == NormalizedValueKind.StableReference ? value.ReferenceId : string.Empty;
                    if (string.IsNullOrEmpty(id) || !candidates.Contains(id))
                        return EffectStepResult.Failed("lua_choice_answer_invalid");
                    selected.Add(NormalizedValue.CreateString(id));
                }
                if (selected.Count < minSelections || selected.Count > maxSelections)
                    return EffectStepResult.Failed("lua_choice_answer_invalid");
                if (InfluencePlaceChoiceAvailability.TryFilter(context.State, context.Node, candidates, out var liveCandidates) &&
                    selected.Any(value => !liveCandidates.Contains(value.StringValue)))
                {
                    if (liveCandidates.Count == 0) return EffectStepResult.Failed("insufficient_items");
                    return EffectStepResult.Continue("awaiting_choice").AddInteraction(ChoiceInteraction(context, liveCandidates, minSelections, maxSelections, true));
                }
                if (context.Node.NestedGroupSizes.Count > 0)
                {
                    if (minSelections == 0 && selected.Count == 0)
                        return EffectStepResult.Completed(ChoiceResult(context.Node.NormalizedArguments, NormalizedValue.CreateNull()));
                    if (selected.Count != 1) return EffectStepResult.Failed("choice_branch_requires_single_selection");
                    int branch = candidates.IndexOf(selected[0].StringValue);
                    if (branch >= context.Node.NestedGroupSizes.Count) return EffectStepResult.Failed("choice_branch_missing");
                    int offset = 0;
                    for (int i = 0; i < branch; i++) offset += context.Node.NestedGroupSizes[i];
                    var children = new List<EffectSpec>();
                    for (int i = 0; i < context.Node.NestedGroupSizes[branch]; i++) children.Add(EffectRegistry.FromRuntimeSpec(context.Node.NestedEffects[offset + i]));
                    context.Node.NormalizedResult = ChoiceResult(context.Node.NormalizedArguments, selected[0]);
                    return EffectStepResult.Continue("branch_completed").AddChildren(children);
                }
                return EffectStepResult.Completed(ChoiceResult(context.Node.NormalizedArguments,
                    selected.Count == 0 ? NormalizedValue.CreateNull() : maxSelections == 1 ? selected[0] : NormalizedValue.CreateArray(selected)));
            }

            bool filteredPresentation = false;
            if (InfluencePlaceChoiceAvailability.TryFilter(context.State, context.Node, candidates, out var availableCandidates))
            {
                if (availableCandidates.Count == 0) return EffectStepResult.Failed("insufficient_items");
                filteredPresentation = availableCandidates.Count != candidates.Count;
                candidates = availableCandidates;
            }
            return EffectStepResult.Continue("awaiting_choice").AddInteraction(ChoiceInteraction(context, candidates, minSelections, maxSelections, filteredPresentation));
        }

        private static EffectInteractionSpec ChoiceInteraction(EffectExecutionContext context, IReadOnlyList<string> candidates, int minSelections, int maxSelections, bool filterPresentation)
        {
            var interaction = new EffectInteractionSpec
            {
                InteractionTypeId = ResolveChoiceInteractionType(ReadString(context.Node.NormalizedArguments, "interactionType", ""),
                    context.Node.NestedGroupSizes.Count > 0 && context.Node.NestedGroupSizes.All(size => size > 0)),
                Visibility = GameStateVisibilityPolicy.Owner,
                PromptKey = ReadString(context.Node.NormalizedArguments, "promptKey", "lua.choice.select"),
                AnsweringPlayerId = ReadPlayerId(context.Node.NormalizedArguments, context.Node.PlayerId),
                MinSelections = minSelections,
                MaxSelections = maxSelections,
                AnswerSchema = maxSelections > 1 ? "candidate_id_array" : "candidate_id",
                AllowDecline = minSelections == 0
            };
            interaction.CandidateIds.AddRange(candidates);
            if (interaction.InteractionTypeId == LuaDomainEffectTypeIds.ChoiceExecutionInteraction || interaction.InteractionTypeId == "character.ability.choice.reward")
            {
                interaction.PromptParameters = ItemTransferEffectExecutor.Object("choiceIntent", NormalizedValue.CreateString("choice_execute"));
                if (interaction.InteractionTypeId == LuaDomainEffectTypeIds.ChoiceExecutionInteraction)
                    AttachAuthorizedCandidateMetadata(context.State, interaction, candidates);
            }
            else if (interaction.InteractionTypeId == LuaDomainEffectTypeIds.CharacterCardModeInteraction)
            {
                var entries = new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry
                    {
                        Name = "cardInstanceId",
                        Value = NormalizedValue.CreateStableReference("character_card", ReadReference(context.Node.NormalizedArguments, "cardInstanceId"))
                    }
                };
                if (context.Node.NestedGroupSizes.Count > 0)
                {
                    entries.Add(new NormalizedValueEntry
                    {
                        Name = "choiceIntent",
                        Value = NormalizedValue.CreateString("choice_execute")
                    });
                }
                interaction.PromptParameters = NormalizedValue.CreateObject(entries);
            }
            else
            {
                AttachAuthorizedCandidateMetadata(context.State, interaction, candidates);
            }
            if (filterPresentation && context.Node.Presentation?.Interaction != null)
                interaction.Presentation = GameplayPresentationNormalizer.ProjectInteraction(context.Node.Presentation.Interaction, true, candidates);
            return interaction;
        }

        private static void AttachAuthorizedCandidateMetadata(GameState state, EffectInteractionSpec interaction, IReadOnlyList<string> candidates)
        {
            if (state?.ItemZones == null || candidates == null || candidates.Count == 0) return;
            var visible = new ItemZoneQuery().Project(state, GameStateViewer.Player(interaction.AnsweringPlayerId));
            var authorizedItems = new Dictionary<string, ItemInstanceState>(StringComparer.Ordinal);
            if (visible?.Items != null)
                foreach (var item in visible.Items)
                    if (item != null && !string.IsNullOrEmpty(item.ItemId) && !authorizedItems.ContainsKey(item.ItemId))
                        authorizedItems.Add(item.ItemId, item);
            if (PreparationFrameworkFlow.BoardsReleased(state) && state.ItemZones.Zones != null && state.ItemZones.Items != null)
            {
                var reserveZoneIds = new HashSet<string>(state.ItemZones.Zones
                    .Where(zone => zone != null && zone.TemplateId == "core.zone.box_reserve")
                    .Select(zone => zone.ZoneId), StringComparer.Ordinal);
                foreach (var item in state.ItemZones.Items)
                    if (item != null && reserveZoneIds.Contains(item.ZoneId) && !string.IsNullOrEmpty(item.ItemId) && !authorizedItems.ContainsKey(item.ItemId))
                        authorizedItems.Add(item.ItemId, item);
            }
            if (authorizedItems.Count == 0 || !candidates.Any(id => !string.IsNullOrEmpty(id) && authorizedItems.ContainsKey(id))) return;

            var definitions = new List<string>(candidates.Count);
            var faces = new List<string>(candidates.Count);
            bool hasFace = false;
            foreach (var candidateId in candidates)
            {
                if (!string.IsNullOrEmpty(candidateId) && authorizedItems.TryGetValue(candidateId, out var item))
                {
                    definitions.Add(item.DefinitionId ?? string.Empty);
                    string faceId = ItemTransferEffectExecutor.Text(item.LocalState, "activeFaceId");
                    if (!string.IsNullOrEmpty(faceId)) hasFace = true;
                    faces.Add(faceId);
                }
                else
                {
                    definitions.Add(string.Empty);
                    faces.Add(string.Empty);
                }
            }

            var parameters = interaction.PromptParameters?.Kind == NormalizedValueKind.Object
                ? interaction.PromptParameters.Clone()
                : NormalizedValue.CreateObject(new List<NormalizedValueEntry>());
            parameters.Properties.RemoveAll(entry => entry.Name == "candidateDefinitionIds" || entry.Name == "candidateFaceIds");
            parameters.Properties.Add(new NormalizedValueEntry { Name = "candidateDefinitionIds", Value = ItemTransferEffectExecutor.Strings(definitions) });
            if (hasFace)
                parameters.Properties.Add(new NormalizedValueEntry { Name = "candidateFaceIds", Value = ItemTransferEffectExecutor.Strings(faces) });
            parameters.Properties.Sort((left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
            interaction.PromptParameters = parameters;
        }

        public static string ValidateChoiceArguments(NormalizedValue arguments)
        {
            if (arguments?.Kind != NormalizedValueKind.Object || !arguments.IsValid()) return "lua_choice_arguments_invalid";
            var resultContext = ItemTransferEffectExecutor.Value(arguments, "resultContext");
            if (resultContext != null && (resultContext.Kind != NormalizedValueKind.Object || !IsPlainChoiceContext(resultContext)))
                return "lua_choice_result_context_invalid";
            var range = ItemTransferEffectExecutor.Value(arguments, "amountRange");
            string interactionType = ReadString(arguments, "interactionType", string.Empty);
            NormalizedValue cardInstance = ItemTransferEffectExecutor.Value(arguments, "cardInstanceId");
            if (string.Equals(interactionType, LuaDomainEffectTypeIds.CharacterCardModeInteraction, StringComparison.Ordinal))
            {
                if (range != null) return "lua_choice_character_mode_range_invalid";
                if (cardInstance == null || string.IsNullOrEmpty(ReadReference(arguments, "cardInstanceId")))
                    return "lua_choice_character_card_invalid";
                int minMode = ReadInteger(arguments, "minSelections", 1);
                int maxMode = ReadInteger(arguments, "maxSelections", minMode);
                if (minMode < 0 || minMode > 1 || maxMode != 1)
                    return "lua_choice_selection_range_invalid";
                List<string> modeOptions = ReadStringArray(arguments, "options");
                if (modeOptions.Count < 1 || modeOptions.Count > 2 ||
                    modeOptions.Any(option => option != CharacterEffectModes.Strategy && option != CharacterEffectModes.Tactic) ||
                    modeOptions.Distinct(StringComparer.Ordinal).Count() != modeOptions.Count)
                {
                    return "lua_choice_character_mode_options_invalid";
                }
            }
            else if (cardInstance != null)
            {
                return "lua_choice_card_instance_unexpected";
            }
            if (range == null) return string.Empty;
            if (range.Kind != NormalizedValueKind.Object ||
                arguments.Properties.Any(entry => !new[] { "player", "amountRange", "resultContext", "kind", "effectTypeId" }.Contains(entry.Name)) ||
                new[] { "options", "branches", "minSelections", "maxSelections" }.Any(key => ItemTransferEffectExecutor.Value(arguments, key) != null) ||
                range.Properties.Any(entry => !new[] { "minAmount", "maxAmount", "sourcePlayer", "resourceType" }.Contains(entry.Name)))
                return "lua_choice_amount_range_invalid";
            var min = ItemTransferEffectExecutor.Value(range, "minAmount");
            var max = ItemTransferEffectExecutor.Value(range, "maxAmount");
            if (min?.Kind != NormalizedValueKind.Integer || max?.Kind != NormalizedValueKind.Integer ||
                min.IntegerValue < 0 || max.IntegerValue < min.IntegerValue || max.IntegerValue > int.MaxValue)
                return "lua_choice_amount_range_invalid";
            var source = ItemTransferEffectExecutor.Value(range, "sourcePlayer");
            var resource = ItemTransferEffectExecutor.Value(range, "resourceType");
            if ((source == null) != (resource == null) || source != null &&
                (!ResourceLossEffectExecutor.TryReadPlayer(source, out _) || !ResourceLossEffectExecutor.TryReadResourceType(resource, out _)))
                return "lua_choice_amount_source_invalid";
            return string.Empty;
        }

        private static bool IsPlainChoiceContext(NormalizedValue value)
        {
            if (value.Kind == NormalizedValueKind.Object)
                return !value.Properties.Any(entry => entry.Name == "effectTypeId" || entry.Name == "kind" &&
                    entry.Value.Kind == NormalizedValueKind.String && entry.Value.StringValue.Contains("effect")) &&
                    value.Properties.All(entry => IsPlainChoiceContext(entry.Value));
            return value.Kind != NormalizedValueKind.Array || value.Items.All(IsPlainChoiceContext);
        }

        private static NormalizedValue ChoiceResult(NormalizedValue arguments, NormalizedValue value)
        {
            var resultContext = ItemTransferEffectExecutor.Value(arguments, "resultContext");
            return resultContext == null ? value : ItemTransferEffectExecutor.Object("value", value,
                "context", resultContext.Clone());
        }

        private static EffectStepResult ExecuteAmountChoice(EffectExecutionContext context)
        {
            var args = context.Node.NormalizedArguments;
            if (ReadPlayerId(args, context.Node.PlayerId) != context.Node.PlayerId)
                return EffectStepResult.Failed("lua_choice_amount_player_invalid");
            var range = ItemTransferEffectExecutor.Value(args, "amountRange");
            int minimum = (int)ItemTransferEffectExecutor.Value(range, "minAmount").IntegerValue;
            int maximum = (int)ItemTransferEffectExecutor.Value(range, "maxAmount").IntegerValue;
            string amountKind = "amount";
            var source = ItemTransferEffectExecutor.Value(range, "sourcePlayer");
            if (source != null)
            {
                ResourceLossEffectExecutor.TryReadPlayer(source, out int sourcePlayer);
                if (context.State.FindPlayer(sourcePlayer)?.Resources == null) return EffectStepResult.Failed("lua_choice_amount_source_invalid");
                var resource = ItemTransferEffectExecutor.Value(range, "resourceType");
                ResourceLossEffectExecutor.TryReadResourceType(resource, out var resourceType);
                int available = ResourceLossEffectExecutor.AvailableAmount(context.State, sourcePlayer, resourceType);
                if (available < 0) return EffectStepResult.Failed("lua_choice_amount_balance_invalid");
                maximum = Math.Min(maximum, available);
                amountKind = resource.StringValue;
            }
            if (maximum < minimum) return EffectStepResult.Failed("lua_choice_amount_unavailable");
            var parameters = ItemTransferEffectExecutor.Object("minAmount", NormalizedValue.CreateInteger(minimum),
                "maxAmount", NormalizedValue.CreateInteger(maximum), "amountKind", NormalizedValue.CreateString(amountKind),
                "rowIds", NormalizedValue.CreateArray(new[] { NormalizedValue.CreateString(amountKind) }),
                "rowMaximums", NormalizedValue.CreateArray(new[] { NormalizedValue.CreateInteger(maximum) }));
            if (context.Node.FlowStage == "awaiting_amount" &&
                ContentPrimitiveEffectExecutor.TryReadBoundedAmount(parameters, context.GetLatestInteractionAnswer(), out int amount))
                return EffectStepResult.Completed(ChoiceResult(args, NormalizedValue.CreateInteger(amount)));
            // 旧答案超出实际库存时重新发布准确范围，不把答案静默截断。
            return EffectStepResult.Continue("awaiting_amount").AddInteraction(new EffectInteractionSpec
            {
                InteractionTypeId = ContentPrimitiveEffectExecutor.QuantityInteractionTypeId,
                PromptKey = ContentPrimitiveEffectExecutor.QuantityInteractionTypeId,
                AnsweringPlayerId = context.Node.PlayerId, Visibility = GameStateVisibilityPolicy.Owner,
                AnswerSchema = ContentPrimitiveEffectExecutor.QuantityAnswerSchema, PromptParameters = parameters,
                MinSelections = 0, MaxSelections = 0, AllowDecline = false
            });
        }

        private static EffectStepResult ExecuteMainAction(EffectExecutionContext context)
        {
            if (context == null || context.Node == null)
            {
                return EffectStepResult.Failed("lua_main_action_context_invalid");
            }
            string error = ValidateMainActionArguments(context.Node.NormalizedArguments);
            if (error.Length > 0) return EffectStepResult.Failed(error);
            int playerId = ReadPlayerId(context.Node.NormalizedArguments, context.Node.PlayerId);
            if (playerId != context.Node.PlayerId || context.State.FindPlayer(playerId) == null)
                return EffectStepResult.Failed("invalid_player");

            var allowed = ReadStringArray(context.Node.NormalizedArguments, "allowedActionTypes");
            string stage = context.Node.FlowStage ?? string.Empty;
            int attemptIndex = ReadInteger(context.Node.ContinuationData, "attemptIndex", 0);
            var recentCancelled = ReadStringArray(context.Node.ContinuationData, "recentCancelledActionTypes");

            if (stage.Length == 0)
            {
                var candidates = ResolveImmediateMainActionEntryCandidates(context.State, context.Registry, playerId, allowed);
                if (candidates.Count == 0)
                {
                    return EffectStepResult.Completed(MainActionResult("no_legal_target", false, string.Empty, string.Empty, NormalizedValue.CreateNull()))
                        .WithFlowStage("declined");
                }
                return EffectStepResult.Continue("choosing_action")
                    .AddInteraction(CreateMainActionEntryInteraction(context.Node, playerId, allowed, candidates, attemptIndex, recentCancelled));
            }

            if (stage == "choosing_action")
            {
                NormalizedValue answer = context.GetLatestInteractionAnswer();
                if (answer == null) return EffectStepResult.NoProgress("等待选择主要行动入口。");
                if (answer.Kind == NormalizedValueKind.Boolean && !answer.BooleanValue)
                {
                    return EffectStepResult.Completed(MainActionResult("declined", false, string.Empty, string.Empty, NormalizedValue.CreateNull()))
                        .WithFlowStage("declined");
                }
                if (answer.Kind == NormalizedValueKind.Array && answer.Items.Count == 1) answer = answer.Items[0];
                string selectedActionType = answer.Kind == NormalizedValueKind.String
                    ? answer.StringValue
                    : answer.Kind == NormalizedValueKind.StableReference ? answer.ReferenceId : string.Empty;
                if (string.IsNullOrEmpty(selectedActionType) || !allowed.Contains(selectedActionType))
                    return EffectStepResult.Failed("main_action_selection_invalid");

                var child = BuildImmediateMainActionChild(playerId, selectedActionType, context.Node.SourceId);
                if (child == null) return EffectStepResult.Failed("main_action_selection_invalid");
                child.StableKey = "immediate-main-action:" + attemptIndex.ToString(CultureInfo.InvariantCulture) + ":" + selectedActionType;

                context.Node.ContinuationData = ItemTransferEffectExecutor.Object(
                    "attemptIndex", NormalizedValue.CreateInteger(attemptIndex),
                    "selectedActionType", NormalizedValue.CreateString(selectedActionType),
                    "recentCancelledActionTypes", NormalizedValue.CreateArray(recentCancelled.Select(NormalizedValue.CreateString).ToList()));
                return EffectStepResult.Continue("executing").AddChild(child);
            }

            if (stage == "executing")
            {
                var ownChildren = OwnImmediateMainActionChildren(context.State, context.Node);
                if (ownChildren.Count == 0) return EffectStepResult.Failed("main_action_child_missing");
                var child = ownChildren[ownChildren.Count - 1];
                if (child.Status != EffectNodeStatus.Completed && child.Status != EffectNodeStatus.Failed && child.Status != EffectNodeStatus.Faulted)
                    return EffectStepResult.NoProgress("等待即时主要行动子节点完成。");

                string selectedActionType = ReadString(context.Node.ContinuationData, "selectedActionType", string.Empty);
                if (IsCancelledOrEmptyImmediateMainAction(context.State, selectedActionType, child))
                {
                    int nextAttempt = checked(attemptIndex + 1);
                    if (!string.IsNullOrEmpty(selectedActionType) && !recentCancelled.Contains(selectedActionType))
                        recentCancelled.Add(selectedActionType);
                    context.Node.ContinuationData = ItemTransferEffectExecutor.Object(
                        "attemptIndex", NormalizedValue.CreateInteger(nextAttempt),
                        "selectedActionType", NormalizedValue.CreateString(string.Empty),
                        "recentCancelledActionTypes", NormalizedValue.CreateArray(recentCancelled.Select(NormalizedValue.CreateString).ToList()));
                    var candidates = ResolveImmediateMainActionEntryCandidates(context.State, context.Registry, playerId, allowed);
                    if (candidates.Count == 0)
                    {
                        return EffectStepResult.Completed(MainActionResult("no_legal_target", false, string.Empty, string.Empty, NormalizedValue.CreateNull()))
                            .WithFlowStage("declined");
                    }
                    return EffectStepResult.Continue("choosing_action")
                        .AddInteraction(CreateMainActionEntryInteraction(context.Node, playerId, allowed, candidates, nextAttempt, recentCancelled));
                }

                if (child.Status == EffectNodeStatus.Completed)
                {
                    return EffectStepResult.Completed(MainActionResult(
                        "completed",
                        true,
                        selectedActionType,
                        child.EffectId,
                        child.NormalizedResult == null ? NormalizedValue.CreateNull() : child.NormalizedResult.Clone()))
                        .WithFlowStage("completed");
                }

                return EffectStepResult.Failed(
                    string.IsNullOrEmpty(child.FailureReason) ? "main_action_child_failed" : child.FailureReason,
                    MainActionResult(
                        "failed",
                        false,
                        selectedActionType,
                        child.EffectId,
                        child.NormalizedResult == null ? NormalizedValue.CreateNull() : child.NormalizedResult.Clone()))
                    .WithFlowStage("failed");
            }

            return EffectStepResult.Failed("main_action_stage_invalid");
        }

        private static List<string> ResolveImmediateMainActionEntryCandidates(
            GameState state,
            EffectRegistry registry,
            int playerId,
            IReadOnlyList<string> allowed)
        {
            var candidates = new List<string>(allowed.Count);
            for (int i = 0; i < allowed.Count; i++)
            {
                string actionType = allowed[i];
                if (actionType == "special" &&
                    (registry == null || !ImmediateSpecialActionFlow.Sources(state, registry, playerId).Any()))
                {
                    continue;
                }
                candidates.Add(actionType);
            }
            return candidates;
        }

        private static EffectInteractionSpec CreateMainActionEntryInteraction(
            EffectNodeRuntimeState node,
            int playerId,
            IReadOnlyList<string> allowed,
            IReadOnlyList<string> candidates,
            int attemptIndex,
            IReadOnlyList<string> recentCancelled)
        {
            var interaction = new EffectInteractionSpec
            {
                SourceNodeId = node.EffectId,
                InteractionTypeId = LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction,
                Visibility = GameStateVisibilityPolicy.Owner,
                PromptKey = LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction,
                AnsweringPlayerId = playerId,
                MinSelections = 1,
                MaxSelections = 1,
                AnswerSchema = "candidate_id",
                AllowDecline = true,
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "allowedActionTypes", NormalizedValue.CreateArray(allowed.Select(NormalizedValue.CreateString).ToList()),
                    "attemptIndex", NormalizedValue.CreateInteger(attemptIndex),
                    "ownerEffectId", NormalizedValue.CreateString(node.EffectId),
                    "recentCancelledActionTypes", NormalizedValue.CreateArray(recentCancelled.Select(NormalizedValue.CreateString).ToList())),
                Presentation = new GameplayInteractionPresentation
                {
                    Prompt = new GameplayTextRef("core:interaction.main_action.select_entry")
                }
            };
            interaction.CandidateIds.AddRange(candidates);
            return interaction;
        }

        private static EffectSpec BuildImmediateMainActionChild(int playerId, string actionType, string sourceId)
        {
            switch (actionType)
            {
                case "deploy":
                    return InfluenceEffectSpecFactory.PlaceInfluence(playerId, string.Empty, sourceId);
                case "dispatch":
                    return InfluenceDispatchActionEffectExecutor.Create(playerId, consumeMainAction: false);
                case "explore":
                    return ExplorationContract.Select(playerId, consumeMainAction: false, sourceId: sourceId ?? string.Empty);
                case "move_city":
                    return CityMoveEffectSpecFactory.Move(playerId, string.Empty, waiveBaseCost: false, consumeMainAction: false, sourceId: sourceId ?? string.Empty);
                case "build":
                {
                    var spec = FacilityBuildContract.Select(playerId, "supply", "auto", consumeMainAction: false, allowDecline: true);
                    spec.SourceId = sourceId ?? string.Empty;
                    return spec;
                }
                case "special":
                {
                    var spec = EffectSpec.Create(ImmediateSpecialActionFlow.TypeId, playerId: playerId);
                    spec.SourceId = sourceId ?? string.Empty;
                    return spec;
                }
                default:
                    return null;
            }
        }

        private static List<EffectNodeRuntimeState> OwnImmediateMainActionChildren(GameState state, EffectNodeRuntimeState node) =>
            node.ChildEffectIds
                .Where(id => !state.EffectRuntime.DispatchReceipts.Any(r => r.Succeeded && r.AttachedEffectIds.Contains(id)))
                .Select(id => state.EffectRuntime.EffectNodes.SingleOrDefault(n => n.EffectId == id))
                .Where(n => n != null)
                .ToList();

        private static bool IsCancelledOrEmptyImmediateMainAction(GameState state, string actionType, EffectNodeRuntimeState child)
        {
            if (child == null) return false;
            switch (actionType)
            {
                case "deploy":
                    if (child.Status == EffectNodeStatus.Failed && child.FailureReason == "player_cancelled") return true;
                    return child.Status == EffectNodeStatus.Completed && !ItemTransferEffectExecutor.Flag(child.NormalizedResult, "changed");
                case "dispatch":
                    return (child.Status == EffectNodeStatus.Completed || child.Status == EffectNodeStatus.Failed) &&
                           !ItemTransferEffectExecutor.Flag(child.NormalizedResult, "changed");
                case "explore":
                {
                    if (child.Status != EffectNodeStatus.Completed) return false;
                    string outcome = ItemTransferEffectExecutor.Text(child.NormalizedResult, "outcome");
                    return outcome == "cancelled" || outcome == "no_legal_target";
                }
                case "move_city":
                {
                    if (child.Status != EffectNodeStatus.Failed) return false;
                    if (child.FailureReason != "player_cancelled" &&
                        child.FailureReason != "player_declined" &&
                        child.FailureReason != "city_move_no_target")
                        return false;
                    bool committed = state.EffectRuntime.EffectNodes.Any(n =>
                        n.ParentEffectId == child.EffectId &&
                        n.EffectTypeId == CityMoveEffectTypeIds.CommitPosition &&
                        n.Status == EffectNodeStatus.Completed);
                    return !committed;
                }
                case "build":
                {
                    if (child.Status != EffectNodeStatus.Completed) return false;
                    string outcome = ItemTransferEffectExecutor.Text(child.NormalizedResult, "outcome");
                    return outcome == "player_declined" || outcome == "no_legal_target";
                }
                case "special":
                {
                    if (child.Status == EffectNodeStatus.Completed)
                    {
                        string outcome = ItemTransferEffectExecutor.Text(child.NormalizedResult, "outcome");
                        return outcome == "player_declined" || outcome == "no_legal_target";
                    }
                    return child.Status == EffectNodeStatus.Failed &&
                           (child.FailureReason == "player_declined" || child.FailureReason == "player_cancelled");
                }
                default:
                    return false;
            }
        }

        private static NormalizedValue MainActionResult(
            string outcome,
            bool executed,
            string actionType,
            string actionEffectId,
            NormalizedValue actionResult) =>
            ItemTransferEffectExecutor.Object(
                "outcome", NormalizedValue.CreateString(outcome),
                "executed", NormalizedValue.CreateBoolean(executed),
                "actionType", NormalizedValue.CreateString(actionType ?? string.Empty),
                "actionEffectId", NormalizedValue.CreateString(actionEffectId ?? string.Empty),
                "actionResult", actionResult ?? NormalizedValue.CreateNull());

        public static bool ValidateSavedImmediateMainAction(GameState state, EffectNodeRuntimeState node)
        {
            if (node?.EffectTypeId != LuaDomainEffectTypeIds.ExecuteMainAction) return true;
            if (node.DefinitionVersion != ImmediateMainActionVersion ||
                ValidateMainActionArguments(node.NormalizedArguments).Length > 0 ||
                state?.FindPlayer(node.PlayerId) == null)
                return false;
            string stage = node.FlowStage ?? string.Empty;
            if (!new[] { "", "choosing_action", "executing", "completed", "declined", "failed" }.Contains(stage))
                return false;
            if (node.ChildEffectIds.Distinct().Count() != node.ChildEffectIds.Count ||
                node.ChildEffectIds.Any(id => !state.EffectRuntime.EffectNodes.Any(n => n.EffectId == id && n.ParentEffectId == node.EffectId)))
                return false;
            var ownChildren = OwnImmediateMainActionChildren(state, node);
            if (stage == "executing" && ownChildren.Count == 0) return false;
            return true;
        }

        public static string ValidateMainActionArguments(NormalizedValue args)
        {
            string retired = ContentPrimitiveEffectExecutor.RetiredMarkerContractReason(LuaDomainEffectTypeIds.ExecuteMainAction, args);
            if (retired.Length > 0) return retired;
            if (args?.Kind != NormalizedValueKind.Object ||
                args.Properties.Any(p => !new[] { "kind", "effectTypeId", "player", "executionMode", "allowedActionTypes" }.Contains(p.Name)) ||
                ReadString(args, "executionMode", "") != "immediate" || ReadPlayerId(args, -1) < 1)
                return "main_action_arguments_invalid";
            var values = ItemTransferEffectExecutor.Value(args, "allowedActionTypes");
            if (values?.Kind != NormalizedValueKind.Array || values.Items.Count == 0 ||
                values.Items.Any(v => v.Kind != NormalizedValueKind.String ||
                    !new[] { "build", "explore", "move_city", "deploy", "dispatch", "special" }.Contains(v.StringValue)) ||
                values.Items.Select(v => v.StringValue).Distinct(StringComparer.Ordinal).Count() != values.Items.Count)
                return "main_action_restriction_invalid";
            return "";
        }

        private static EffectStepResult ExecuteLoseScore(EffectExecutionContext context)
        {
            if (context == null || context.Node == null || context.State == null)
            {
                return EffectStepResult.Failed("lua_lose_score_context_invalid");
            }

            int amount = ReadInteger(context.Node.NormalizedArguments, "amount", 0);
            if (amount <= 0)
            {
                return EffectStepResult.Failed("lua_lose_score_amount_invalid");
            }

            int playerId = ReadPlayerId(context.Node.NormalizedArguments, context.Node.PlayerId);
            PlayerState player = context.State.FindPlayer(playerId);
            if (player == null)
            {
                return EffectStepResult.Failed("lua_lose_score_player_invalid");
            }

            int previousScore = player.Score;
            int nextScore = checked(previousScore - amount);
            NormalizedValue minimumScore;
            if (TryGet(context.Node.NormalizedArguments, "minimumScore", out minimumScore))
            {
                if (minimumScore == null || minimumScore.Kind != NormalizedValueKind.Integer ||
                    minimumScore.IntegerValue < int.MinValue || minimumScore.IntegerValue > int.MaxValue)
                    return EffectStepResult.Failed("lua_lose_score_minimum_invalid");
                nextScore = Math.Max((int)minimumScore.IntegerValue, nextScore);
            }
            player.Score = nextScore;

            return EffectStepResult.Completed(NormalizedValue.CreateObject(new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry { Name = "playerId", Value = NormalizedValue.CreateInteger(playerId) },
                new NormalizedValueEntry { Name = "amount", Value = NormalizedValue.CreateInteger(amount) },
                new NormalizedValueEntry { Name = "previousScore", Value = NormalizedValue.CreateInteger(previousScore) },
                new NormalizedValueEntry { Name = "score", Value = NormalizedValue.CreateInteger(nextScore) }
            }));
        }

        private static List<string> ReadStringArray(NormalizedValue arguments, string name)
        {
            var result = new List<string>();
            NormalizedValue value;
            if (!TryGet(arguments, name, out value) || value == null || value.Kind != NormalizedValueKind.Array || value.Items == null)
            {
                return result;
            }

            for (int i = 0; i < value.Items.Count; i++)
            {
                NormalizedValue item = value.Items[i];
                if (item == null) continue;
                if (item.Kind == NormalizedValueKind.String && !string.IsNullOrEmpty(item.StringValue))
                {
                    result.Add(item.StringValue);
                }
                else if (item.Kind == NormalizedValueKind.StableReference && !string.IsNullOrEmpty(item.ReferenceId))
                {
                    result.Add(item.ReferenceId);
                }
            }

            return result;
        }

        internal static int ReadPlayerId(NormalizedValue arguments, int fallback)
        {
            NormalizedValue value;
            if (!TryGet(arguments, "player", out value))
            {
                TryGet(arguments, "executingPlayer", out value);
            }

            if (value != null)
            {
                if (value.Kind == NormalizedValueKind.Integer)
                {
                    return value.IntegerValue >= int.MinValue && value.IntegerValue <= int.MaxValue ? (int)value.IntegerValue : fallback;
                }
                if (value.Kind == NormalizedValueKind.StableReference && value.ReferenceType != "player") return fallback;

                string playerKey = value.Kind == NormalizedValueKind.String
                    ? value.StringValue
                    : value.Kind == NormalizedValueKind.StableReference ? value.ReferenceId : string.Empty;
                if (!string.IsNullOrEmpty(playerKey))
                {
                    if (playerKey.StartsWith("p", StringComparison.OrdinalIgnoreCase))
                    {
                        playerKey = playerKey.Substring(1);
                    }

                    int parsed;
                    if (int.TryParse(playerKey, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                    {
                        return parsed;
                    }
                }
            }

            return fallback;
        }

        private static int ReadInteger(NormalizedValue arguments, string name, int fallback)
        {
            NormalizedValue value;
            return TryGet(arguments, name, out value) && value != null && value.Kind == NormalizedValueKind.Integer
                ? (int)value.IntegerValue
                : fallback;
        }

        private static string ReadString(NormalizedValue arguments, string name, string fallback)
        {
            NormalizedValue value;
            return TryGet(arguments, name, out value) && value != null && value.Kind == NormalizedValueKind.String
                ? value.StringValue
                : fallback;
        }

        private static string ReadReference(NormalizedValue arguments, string name)
        {
            NormalizedValue value;
            if (!TryGet(arguments, name, out value) || value == null)
            {
                return string.Empty;
            }

            if (value.Kind == NormalizedValueKind.String)
            {
                return value.StringValue ?? string.Empty;
            }

            return value.Kind == NormalizedValueKind.StableReference
                ? value.ReferenceId ?? string.Empty
                : string.Empty;
        }

        private static bool HasNonTerminalChild(EffectExecutionContext context)
        {
            if (context == null || context.Node == null || context.Node.ChildEffectIds == null)
            {
                return false;
            }

            for (int i = 0; i < context.Node.ChildEffectIds.Count; i++)
            {
                EffectNodeRuntimeState child = context.State.EffectRuntime.EffectNodes.Find(
                    candidate => candidate != null && candidate.EffectId == context.Node.ChildEffectIds[i]);
                if (child != null && child.Status != EffectNodeStatus.Completed &&
                    child.Status != EffectNodeStatus.Failed)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasFailedChild(EffectExecutionContext context)
        {
            if (context == null || context.Node == null || context.Node.ChildEffectIds == null)
            {
                return false;
            }

            for (int i = 0; i < context.Node.ChildEffectIds.Count; i++)
            {
                EffectNodeRuntimeState child = context.State.EffectRuntime.EffectNodes.Find(
                    candidate => candidate != null && candidate.EffectId == context.Node.ChildEffectIds[i]);
                if (child != null && child.Status == EffectNodeStatus.Failed)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryGet(NormalizedValue value, string name, out NormalizedValue result)
        {
            result = null;
            if (value == null || value.Kind != NormalizedValueKind.Object || value.Properties == null)
            {
                return false;
            }

            for (int i = 0; i < value.Properties.Count; i++)
            {
                NormalizedValueEntry entry = value.Properties[i];
                if (entry != null && entry.Name == name)
                {
                    result = entry.Value;
                    return true;
                }
            }

            return false;
        }

        private static string Validate(EffectSpec spec)
        {
            if (spec?.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction) return ValidateMainActionArguments(spec.NormalizedArguments);
            if (spec?.EffectTypeId == LuaDomainEffectTypeIds.Choice) return ValidateChoiceArguments(spec.NormalizedArguments);
            return spec == null || spec.NormalizedArguments == null ||
                   spec.NormalizedArguments.Kind != NormalizedValueKind.Object
                ? "Lua 固有 Effect 参数必须是对象。"
                : string.Empty;
        }
    }
}
