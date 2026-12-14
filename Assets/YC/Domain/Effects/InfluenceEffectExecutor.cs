using System;
using System.Collections.Generic;
using System.Globalization;
using YC.Domain.Commands;
using YC.Domain.Influence;
using YC.Domain.State;
using YC.Domain.Presentation;
using System.Linq;
using YC.Domain.Items;
using YC.Domain.Cards;

namespace YC.Domain.Effects
{
    public static class InfluenceEffectTypeIds
    {
        public const string PlaceInfluence = "effect.influence.place";
        public const string RemoveInfluence = "effect.influence.remove";
        public const string MoveInfluence = "effect.influence.move";
        public const string ReplaceInfluence = "effect.influence.replace";
    }

    public static class InfluenceEventTypeIds
    {
        public const string InfluencePlaced = "InfluencePlaced";
        public const string InfluenceRemoved = "InfluenceRemoved";
        public const string InfluenceMoved = "InfluenceMoved";
        public const string InfluenceReplaced = "InfluenceReplaced";
    }

    public static class InfluenceCauseKinds
    {
        public const string Direct = "direct";
        public const string MoveCity = "move_city";
        public const string PlaceRoad = "place_road";
        public const string Replace = "replace";
        public const string OtherIntrinsicFlow = "other_intrinsic_flow";
    }

    /// <summary>
    /// 影响力四种 Effect 的可持久化参数构造器。调用方只写入稳定 ID 和归一化值，
    /// 不把运行时对象引用塞进 Effect 树。
    /// </summary>
    public static class InfluenceEffectSpecFactory
    {
        public static EffectSpec PlaceInfluence(
            int executingPlayerId,
            string targetSlotId,
            string sourceId = "",
            RuleSubjectReference ownerSubject = null,
            string causeKind = InfluenceCauseKinds.Direct,
            string replaceEffectId = "", string itemTypeId = "")
        {
            var owner = ownerSubject ?? InfluenceIdentity.CreatePlayerOwner(executingPlayerId);
            var source = SupplySource(owner, sourceId);
            var entries = new List<NormalizedValueEntry>
            {
                Entry("executingPlayer", PlayerReference(executingPlayerId)),
                Entry("influenceSource", SourceValue(source)),
                Entry("ownerSubject", SubjectValue(owner)),
                Entry("causeKind", String(causeKind))
            };
            // 不提供 targetSlotId 表示“由该基础放置 Effect 在执行时产生候选并等待回答”。
            // 这使一个放置 Effect 仍是一个原子规则动作，同时允许父 Effect 组合多个
            // 独立放置子节点，而不把多个位置编码成一个组合候选。
            if (!string.IsNullOrEmpty(targetSlotId))
            {
                entries.Add(Entry("targetSlotId", SlotReference(targetSlotId)));
            }
            if (!string.IsNullOrEmpty(replaceEffectId)) entries.Add(Entry("replaceEffectId", EffectReference(replaceEffectId)));
            if (itemTypeId.Length > 0) entries.Add(Entry("itemTypeId", String(itemTypeId)));
            return Create(
                InfluenceEffectTypeIds.PlaceInfluence,
                executingPlayerId,
                Object(entries));
        }

        public static EffectSpec RemoveInfluence(
            int executingPlayerId,
            string targetInfluenceId,
            string reasonId = "rule.unspecified",
            string causeKind = InfluenceCauseKinds.Direct,
            string replaceEffectId = "")
        {
            var entries = new List<NormalizedValueEntry>
            {
                Entry("executingPlayer", PlayerReference(executingPlayerId)),
                Entry("targetInfluence", InfluenceReference(targetInfluenceId)),
                Entry("destination", String(InfluenceIdentity.PlayerSupplySourceKind)),
                Entry("reasonId", String(reasonId)),
                Entry("causeKind", String(causeKind))
            };
            if (!string.IsNullOrEmpty(replaceEffectId))
            {
                entries.Add(Entry("replaceEffectId", EffectReference(replaceEffectId)));
            }

            return Create(InfluenceEffectTypeIds.RemoveInfluence, executingPlayerId, Object(entries));
        }

        public static EffectSpec MoveInfluence(
            int executingPlayerId,
            string targetInfluenceId,
            string targetSlotId,
            string causeKind = InfluenceCauseKinds.Direct)
        {
            var entries = new List<NormalizedValueEntry> { Entry("executingPlayer", PlayerReference(executingPlayerId)),
                Entry("targetInfluence", InfluenceReference(targetInfluenceId)), Entry("causeKind", String(causeKind)) };
            if (!string.IsNullOrEmpty(targetSlotId)) entries.Add(Entry("targetSlotId", SlotReference(targetSlotId)));
            return Create(InfluenceEffectTypeIds.MoveInfluence, executingPlayerId, Object(entries));
        }

        public static EffectSpec MoveInfluences(
            int executingPlayerId,
            IList<KeyValuePair<string, string>> moves,
            string causeKind = InfluenceCauseKinds.MoveCity)
        {
            var items = new List<NormalizedValue>();
            if (moves != null)
            {
                for (var i = 0; i < moves.Count; i++)
                {
                    items.Add(Object(
                        Entry("targetInfluence", InfluenceReference(moves[i].Key)),
                        Entry("targetSlotId", SlotReference(moves[i].Value))));
                }
            }

            return Create(
                InfluenceEffectTypeIds.MoveInfluence,
                executingPlayerId,
                Object(
                    Entry("executingPlayer", PlayerReference(executingPlayerId)),
                    Entry("moves", NormalizedValue.CreateArray(items)),
                    Entry("causeKind", String(causeKind))));
        }

        internal static EffectSpec ChooseDispatchInfluence(int executingPlayerId)
        {
            return Create(InfluenceEffectTypeIds.MoveInfluence, executingPlayerId,
                Object(Entry("executingPlayer", PlayerReference(executingPlayerId)),
                    Entry("subjectFilter", String("self")), Entry("causeKind", String(InfluenceCauseKinds.MoveCity))));
        }

        public static EffectSpec ReplaceInfluence(
            int executingPlayerId,
            string targetInfluenceId,
            string replacementSourceId = "",
            RuleSubjectReference replacementOwner = null,
            string causeKind = InfluenceCauseKinds.Replace)
        {
            var owner = replacementOwner ?? InfluenceIdentity.CreatePlayerOwner(executingPlayerId);
            var source = SupplySource(owner, replacementSourceId);
            return Create(
                InfluenceEffectTypeIds.ReplaceInfluence,
                executingPlayerId,
                Object(
                    Entry("executingPlayer", PlayerReference(executingPlayerId)),
                    Entry("targetInfluence", InfluenceReference(targetInfluenceId)),
                    Entry("replacementSource", SourceValue(source)),
                    Entry("replacementOwner", SubjectValue(owner)),
                    Entry("placementFailurePolicy", String("keep_removal")),
                    Entry("causeKind", String(causeKind))));
        }

        // 这些别名让迁移期调用方可以按动词命名，而不产生第二套参数合同。
        public static EffectSpec CreatePlaceInfluence(int playerId, string slotId, string sourceId = "")
        {
            return PlaceInfluence(playerId, slotId, sourceId);
        }

        public static EffectSpec CreateRemoveInfluence(int playerId, string influenceId, string reasonId = "rule.unspecified")
        {
            return RemoveInfluence(playerId, influenceId, reasonId);
        }

        public static EffectSpec CreateMoveInfluence(int playerId, string influenceId, string targetSlotId)
        {
            return MoveInfluence(playerId, influenceId, targetSlotId);
        }

        public static EffectSpec CreateReplaceInfluence(int playerId, string influenceId)
        {
            return ReplaceInfluence(playerId, influenceId);
        }

        private static EffectSpec Create(string typeId, int playerId, NormalizedValue arguments)
        {
            return new EffectSpec(typeId, arguments)
            {
                PlayerId = playerId,
                DefinitionVersion = InfluenceEffectExecutor.DefinitionVersion
            };
        }

        internal static NormalizedValue PlayerReference(int playerId)
        {
            return NormalizedValue.CreateStableReference("player", playerId.ToString(CultureInfo.InvariantCulture));
        }

        internal static NormalizedValue InfluenceReference(string influenceId)
        {
            return NormalizedValue.CreateStableReference("influence", influenceId ?? string.Empty);
        }

        internal static NormalizedValue SlotReference(string slotId)
        {
            return NormalizedValue.CreateStableReference("slot", slotId ?? string.Empty);
        }

        internal static NormalizedValue EffectReference(string effectId)
        {
            return NormalizedValue.CreateStableReference("effect", effectId ?? string.Empty);
        }

        internal static NormalizedValue String(string value)
        {
            return NormalizedValue.CreateString(value ?? string.Empty);
        }

        internal static NormalizedValue Object(params NormalizedValueEntry[] entries)
        {
            return Object(new List<NormalizedValueEntry>(entries ?? new NormalizedValueEntry[0]));
        }

        internal static NormalizedValue Object(IList<NormalizedValueEntry> entries)
        {
            return NormalizedValue.CreateObject(entries);
        }

        internal static NormalizedValueEntry Entry(string name, NormalizedValue value)
        {
            return new NormalizedValueEntry { Name = name, Value = value };
        }

        public static NormalizedValue SubjectValue(RuleSubjectReference subject)
        {
            return Object(
                Entry("subjectType", String(subject == null ? "" : subject.SubjectType)),
                Entry("instanceId", String(subject == null ? "" : subject.InstanceId)),
                Entry("definitionId", String(subject == null ? "" : subject.DefinitionId)),
                Entry("playerId", NormalizedValue.CreateInteger(subject == null ? -1 : subject.PlayerId)));
        }

        internal static NormalizedValue SourceValue(InfluenceSourceReference source)
        {
            return Object(
                Entry("kind", String(source == null ? "" : source.Kind)),
                Entry("sourceId", String(source == null ? "" : source.SourceId)),
                Entry("subject", SubjectValue(source == null ? null : source.Subject)));
        }

        private static InfluenceSourceReference SupplySource(RuleSubjectReference owner, string sourceId) =>
            new InfluenceSourceReference { Kind = owner.SubjectType == "company" ? "company_supply" : InfluenceIdentity.PlayerSupplySourceKind,
                SourceId = sourceId ?? "", Subject = InfluenceIdentity.CloneSubject(owner) };
    }

    public sealed partial class InfluenceEffectExecutor
    {
        public const string DefinitionVersion = "2.0.0";
        public const string PlaceEffectTypeId = InfluenceEffectTypeIds.PlaceInfluence;
        public const string RemoveEffectTypeId = InfluenceEffectTypeIds.RemoveInfluence;
        public const string MoveEffectTypeId = InfluenceEffectTypeIds.MoveInfluence;
        public const string ReplaceEffectTypeId = InfluenceEffectTypeIds.ReplaceInfluence;

        public static bool CanRestoreLegacy(GameState state, EffectNodeRuntimeState node) =>
            (node.DefinitionVersion == "v1" || node.DefinitionVersion == "1.0.0" && !ItemZoneLegacyProjection.IsActive(state)) &&
            new[] { PlaceEffectTypeId, RemoveEffectTypeId, MoveEffectTypeId, ReplaceEffectTypeId }.Contains(node.EffectTypeId) &&
            new[] { "", "awaiting_target", "remove_started", "place_started", "awaiting_destination", "placing_replacement" }.Contains(CharacterLifecycleService.GetResumableFlowStage(node) ?? "");

        private readonly InfluenceService influenceService;

        public InfluenceEffectExecutor(InfluenceService influenceService)
        {
            this.influenceService = influenceService ?? throw new ArgumentNullException(nameof(influenceService));
        }

        public static void Register(EffectRegistry registry, InfluenceService influenceService)
        {
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            if (influenceService == null) throw new ArgumentNullException(nameof(influenceService));
            registry.InfluenceService = influenceService;
            SettlementEntryService.Register(registry);
            foreach (string abilityId in registry.CharacterAbilityContracts.Keys.OrderBy(id => id, StringComparer.Ordinal))
                RegisterDeferredDestination(registry, abilityId);
            InfluenceDispatchActionEffectExecutor.Register(registry);
            var executor = new InfluenceEffectExecutor(influenceService);
            RegisterIfMissing(registry, executor, PlaceEffectTypeId, executor.ExecutePlace, ValidatePlace, EffectExecutorKind.IntrinsicFlow);
            RegisterIfMissing(registry, executor, RemoveEffectTypeId, executor.ExecuteRemove, ValidateRemove, EffectExecutorKind.IntrinsicFlow);
            RegisterIfMissing(registry, executor, MoveEffectTypeId, executor.ExecuteMove, ValidateMove, EffectExecutorKind.IntrinsicFlow);
            RegisterIfMissing(registry, executor, ReplaceEffectTypeId, executor.ExecuteReplace, ValidateReplace, EffectExecutorKind.IntrinsicFlow);
        }

        public static void Register(EffectRegistry registry, GameState state, YC.Domain.Maps.IMapQueryService mapQuery)
        {
            Register(registry, new InfluenceService(state, mapQuery));
        }

        public static void RegisterDeferredDestination(EffectRegistry registry, string abilityId)
        {
            var resolver = new InfluenceDestinationResolver();
            registry.RegisterDeferredResponseDestination(new DeferredResponseDestinationRegistration(
                InfluenceDestinationResolver.DestinationHandlerId(abilityId), abilityId, resolver.DescribeDeferredResponse,
                resolver.AdoptPendingDestination, resolver.CompleteDeferredDestination, resolver.TryValidateDeferredDestination));
        }

        private static void RegisterIfMissing(
            EffectRegistry registry,
            InfluenceEffectExecutor executor,
            string typeId,
            Func<EffectExecutionContext, EffectStepResult> handler,
            Func<EffectSpec, string> validator,
            EffectExecutorKind executorKind)
        {
            EffectRegistration ignored;
            if (registry.TryGet(typeId, out ignored)) return;
            registry.Register(new EffectRegistration(typeId, context => { if(executor.influenceService.HasExternalStateCallbacks)ExecutionWorkRetentionScope.Expose(context.State); CharacterLifecycleService.ResumeDeferredDependencies(context); return handler(context); }, executorKind, DefinitionVersion)
            {
                Validator = validator,
                ExecutionDoesNotRetainState = true
            });
        }

        private EffectStepResult ExecutePlace(EffectExecutionContext context)
        {
            if (context.Node.PendingOutcome != EffectPendingOutcome.None)
            {
                return EffectStepResult.Completed(context.Node.NormalizedResult.Clone());
            }

            int playerId;
            string slotId;
            string causeKind;
            string replaceEffectId;
            RuleSubjectReference owner;
            InfluenceSourceReference source;
            string diagnostic;
            if (!TryReadPlace(context.Node.NormalizedArguments, out playerId, out slotId, out owner, out source, out causeKind, out replaceEffectId, out diagnostic))
            {
                return Failed(context, "invalid_arguments", diagnostic, null);
            }
            if (playerId != context.Node.PlayerId || context.State.FindPlayer(playerId) == null) return EffectStepResult.Failed("invalid_player");
            if (ItemZoneLegacyProjection.IsActive(context.State) && !MatchesSubjectArguments(context, ItemOwner(owner))) return EffectStepResult.Failed("invalid_influence_subject");

            if (ItemZoneLegacyProjection.IsActive(context.State))
            {
                var subject = ItemOwner(owner);
                string itemType = ReadString(context.Node.NormalizedArguments, "itemTypeId", InfluenceService.DefaultSupplyType(subject));
                var supply = context.State.ItemZones.Zones.Find(zone => subject.Kind == ItemSubjectKind.Player
                    ? zone.TemplateId == "core.zone.player_supply" && zone.OwnerPlayerId == subject.PlayerId
                    : zone.TemplateId == "core.zone.reward_pool" && zone.LocalZoneId == "company_markers");
                if (supply == null) return EmptyResult("insufficient_supply");
                string subjectKey = InfluenceSubjectQuery.GetSubjectKey(subject);
                var first = context.State.ItemZones.Items.Where(item => item.TypeId == itemType && item.ZoneId == supply.ZoneId && InfluenceSubjectQuery.GetSubjectKey(item.OwnerSubject) == subjectKey)
                    .OrderBy(item => item.ItemId, StringComparer.Ordinal).FirstOrDefault();
                var pendingIds = context.State.EffectRuntime.DeferredResponses.Where(response => response.Status == DeferredResponseStatus.Pending && response.OriginalSupplyZoneId == supply.ZoneId)
                    .Select(response => context.State.ItemZones.Items.Find(item => item.ItemId == response.ReservedItemId))
                    .Where(item => item != null && item.TypeId == itemType && InfluenceSubjectQuery.GetSubjectKey(item.OwnerSubject) == subjectKey && (first == null || StringComparer.Ordinal.Compare(item.ItemId, first.ItemId) < 0))
                    .Select(item => item.ItemId).ToList();
                if (pendingIds.Count > 0 && CharacterLifecycleService.TryAwaitDeferredDependencies(context, new DeferredDependencyQuery {
                    DependencyKind = DeferredDependencyKind.SupplyRequirement, OriginalSupplyZoneId = supply.ZoneId, ItemIds = pendingIds, RequiredCount = 1 }))
                    return CharacterLifecycleService.DeferredDependencyWait();
                if (first == null) return EmptyResult("insufficient_supply");
            }
            else if (context.State.FindPlayer(playerId).InfluenceSupply <= 0)
                return EmptyResult("insufficient_supply");

            IReadOnlyList<string> placementCandidates = null;
            IReadOnlyList<string> PlacementCandidates() => placementCandidates ??= GetPlacementCandidates(context, playerId);
            string fixedLocation = ItemTransferEffectExecutor.Text(context.Node.NormalizedArguments, "targetLocationId");
            if (fixedLocation.Length > 0)
            {
                if (slotId.Length > 0) return EffectStepResult.Failed("conflicting_placement_target");
                var query = influenceService.MapQuery ?? new YC.Domain.Maps.MapQueryService(YC.Domain.Maps.StaticMapDefinitions.Resolve(context.State.MapId));
                slotId = PlacementCandidates().Where(id => InfluenceSlotReference.TryParse(query, id, out var slot, out _) && slot.Kind == InfluenceSlotKind.Location && slot.LocationId == fixedLocation).OrderBy(id => id, StringComparer.Ordinal).FirstOrDefault() ?? "";
                if (slotId.Length == 0) return EmptyResult();
            }
            if (string.IsNullOrEmpty(slotId))
            {
                if (context.Node.FlowStage == "")
                {
                    var candidates = PlacementCandidates();
                    if (candidates.Count == 0)
                    {
                        return EmptyResult();
                    }

                    if (PlacementParent(context)?.EffectTypeId == YC.Domain.Rules.ExpansionSetupFlow.InitialInfluenceTypeId)
                        return YC.Domain.Rules.ExpansionSetupFlow.ChooseInitialInfluenceSlot(context, candidates);
                    return EffectStepResult.Continue("awaiting_target").AddInteraction(
                        CreatePlacementInteraction(context, candidates));
                }

                if (context.Node.FlowStage != "awaiting_target")
                {
                    return Failed(context, "invalid_flow_stage", "影响力放置 Effect 阶段无效。", null);
                }

                slotId = ReadAnswer(context.GetLatestInteractionAnswer());
                var answer = context.GetLatestInteractionAnswer();
                if (string.IsNullOrEmpty(slotId) && PlacementParent(context)?.EffectTypeId == YC.Domain.Rules.ExpansionSetupFlow.InitialInfluenceTypeId)
                    return EmptyResult("declined");
                if (CanCancelPlacement(context) && answer != null &&
                    answer.Kind == NormalizedValueKind.Boolean && !answer.BooleanValue)
                    return EffectStepResult.Failed("player_cancelled");
                if (string.IsNullOrEmpty(slotId) ||
                    !ContainsCandidate(PlacementCandidates(), slotId))
                {
                    return Failed(context, "invalid_placement_target", "影响力放置目标已经不再合法。", null);
                }
            }

            NormalizedValue declaredScope;
            if ((TryGet(context.Node.NormalizedArguments, "candidateScope", out declaredScope) || context.Registry.OperationCandidates.Has(OperationCandidateQuery.Place)) &&
                !ContainsCandidate(PlacementCandidates(), slotId))
                return Failed(context, "invalid_placement_target", "目标不在当前影响力候选范围内。", null);

            string influenceId = StableIdFactory.Create("influence", context.Node.EffectId, "place", slotId, source.SourceId);
            InfluenceOperationResult result = ItemZoneLegacyProjection.IsActive(context.State)
                ? influenceService.Place(context, ItemOwner(owner), slotId, ReadString(context.Node.NormalizedArguments, "itemTypeId", ""))
                : influenceService.Place(context.State, playerId, slotId, influenceId, owner, source);
            if (!result.Succeeded)
            {
                return Failed(context, result.StableFailureCode, result.Reason, Result(result, "failed", result.Reason));
            }

            var step = EffectStepResult.Completed(Result(result, "placed", string.Empty));
            step.AddEvent(CreatePlacedEvent(context.Node, result, causeKind, context.Node.ParentEffectId, replaceEffectId, owner, source));
            step.AddLog(new EffectLogEntrySpec
            {
                PlayerId = playerId,
                Message = "影响力已放置到 " + result.SlotId + "。"
            });
            return step;
        }

        private IReadOnlyList<string> GetPlacementCandidates(EffectExecutionContext context, int playerId)
        {
            IReadOnlyList<string> legal;
            var args = context.Node.NormalizedArguments;
            if (ItemZoneLegacyProjection.IsActive(context.State) && TryGet(args, "ownerSubject", out var rawOwner) && TrySubject(rawOwner, out var owner))
            {
                var subject = ItemOwner(owner);
                if (context.Registry.OperationCandidates.Has(OperationCandidateQuery.Place) || TryGet(args, "itemTypeId", out _) && owner.SubjectType != "company")
                    legal = influenceService.GetLegalPlacementSlotIds(context.State, subject, ReadString(args, "itemTypeId", InfluenceService.DefaultSupplyType(subject)));
                else if (owner.SubjectType == "company")
                    legal = context.State.ItemZones.Zones.Where(zone => zone.TemplateId == "core.zone.influence_slots").SelectMany(zone => zone.LegalSlotIds)
                        .Where(slot => influenceService.ValidateItemPlacement(context.State, subject, slot).Succeeded).ToList();
                else legal = influenceService.GetLegalPlacementSlotIds(context.State, playerId);
            }
            else legal = influenceService.GetLegalPlacementSlotIds(context.State, playerId);
            NormalizedValue scope;
            if (!TryGet(context.Node.NormalizedArguments, "candidateScope", out scope))
                return context.Registry.OperationCandidates.Apply(context, OperationCandidateQuery.Place, legal);
            var result = new List<string>();
            if (scope == null || scope.Kind != NormalizedValueKind.Array) return result;
            foreach (var item in scope.Items)
            {
                string id = item.Kind == NormalizedValueKind.StableReference ? item.ReferenceId : item.StringValue;
                if (ContainsCandidate(legal, id) && !result.Contains(id)) result.Add(id);
            }
            return context.Registry.OperationCandidates.Apply(context, OperationCandidateQuery.Place, result);
        }

        private static EffectNodeRuntimeState PlacementParent(EffectExecutionContext context)
        {
            var mapped = context.State.EffectRuntime.InfluencePlaceMappings.SingleOrDefault(m => InfluenceDepartureProtocol.IsWithin(context.State, context.Node.EffectId, m.ActualRootEffectId));
            string parentId = mapped?.ParentEffectId ?? context.Node.ParentEffectId;
            return context.State.EffectRuntime.EffectNodes.Find(n => n.EffectId == parentId);
        }

        private static bool CanCancelPlacement(EffectExecutionContext context)
        {
            var parent = PlacementParent(context);
            if (parent == null || context.Node.ChildEffectIds.Count != 0) return false;
            if (parent.EffectTypeId == MainActionEffectExecutor.TypeId)
                return parent.ChildEffectIds.Count == 1;
            return parent.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction;
        }

        private static EffectInteractionSpec CreatePlacementInteraction(
            EffectExecutionContext context,
            IReadOnlyList<string> candidates)
        {
            bool moving = context.Node.EffectTypeId == InfluenceEffectTypeIds.MoveInfluence;
            var interaction = new EffectInteractionSpec
            {
                SourceNodeId = context.Node.EffectId,
                InteractionTypeId = moving ? "effect.influence.move.target" : "effect.influence.place.target",
                Visibility = GameStateVisibilityPolicy.Owner,
                PromptKey = moving ? "effect.influence.move.choose_target" : "effect.influence.place.choose_target",
                AnsweringPlayerId = context.Node.PlayerId,
                CandidateSetId = StableIdFactory.Create(
                    "influence-placement-candidate-set",
                    context.Node.EffectId,
                    context.State.EffectRuntime.StateRevision.ToString(CultureInfo.InvariantCulture)),
                CandidateSetVersion = 1,
                MinSelections = 1,
                MaxSelections = 1,
                AnswerSchema = "candidate_id"
            };
            interaction.AllowDecline = CanCancelPlacement(context);
            interaction.Presentation = new GameplayInteractionPresentation {
                Prompt = new GameplayTextRef(moving ? "core:interaction.map.influence.move.destination" : interaction.AllowDecline ? "core:interaction.map.influence.place.optional" : "core:interaction.map.influence.place") };
            if (candidates != null)
            {
                for (var i = 0; i < candidates.Count; i++)
                {
                    if (!string.IsNullOrEmpty(candidates[i])) interaction.CandidateIds.Add(candidates[i]);
                }
            }

            return interaction;
        }

        private static EffectInteractionSpec CreateRemovalInteraction(
            EffectExecutionContext context,
            IReadOnlyList<string> candidates)
        {
            var interaction = new EffectInteractionSpec
            {
                SourceNodeId = context.Node.EffectId,
                InteractionTypeId = "effect.influence.remove.target",
                Visibility = GameStateVisibilityPolicy.Owner,
                PromptKey = "effect.influence.remove.choose_target",
                AnsweringPlayerId = context.Node.PlayerId,
                CandidateSetId = StableIdFactory.Create(
                    "influence-removal-candidate-set",
                    context.Node.EffectId,
                    context.State.EffectRuntime.StateRevision.ToString(CultureInfo.InvariantCulture)),
                CandidateSetVersion = 1,
                MinSelections = 1,
                MaxSelections = 1,
                AnswerSchema = "candidate_id"
            };
            interaction.Presentation = new GameplayInteractionPresentation {
                Prompt = new GameplayTextRef(interaction.AllowDecline ? "core:interaction.map.influence.remove.optional" : "core:interaction.map.influence.remove") };
            if (candidates != null)
            {
                for (var i = 0; i < candidates.Count; i++)
                {
                    if (!string.IsNullOrEmpty(candidates[i])) interaction.CandidateIds.Add(candidates[i]);
                }
            }

            return interaction;
        }

        private static bool ContainsCandidate(IReadOnlyList<string> candidates, string candidate)
        {
            if (candidates == null || string.IsNullOrEmpty(candidate)) return false;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (candidates[i] == candidate) return true;
            }

            return false;
        }

        private EffectStepResult ExecuteRemove(EffectExecutionContext context)
        {
            if (InfluenceSelectionFlow.IsSelection(context.Node.EffectTypeId, context.Node.NormalizedArguments))
                return InfluenceSelectionFlow.Execute(context, influenceService);
            if (ItemZoneLegacyProjection.IsActive(context.State)) return ExecuteItemDeparture(context, false);
            if (context.Node.PendingOutcome != EffectPendingOutcome.None)
            {
                return EffectStepResult.Completed(context.Node.NormalizedResult.Clone());
            }

            int playerId;
            string influenceId;
            string reasonId;
            string causeKind;
            string replaceEffectId;
            List<string> candidateScope;
            string diagnostic;
            if (!TryReadRemove(context.Node.NormalizedArguments, out playerId, out influenceId, out reasonId, out causeKind, out replaceEffectId, out candidateScope, out diagnostic))
            {
                return Failed(context, "invalid_arguments", diagnostic, null);
            }

            if (string.IsNullOrEmpty(influenceId))
            {
                var candidates = FilterSubjectCandidates(context, GetExistingInfluenceCandidates(context.State, candidateScope));
                if (candidates.Count == 0)
                {
                    return Failed(context, "no_legal_removal_target", "当前没有仍然存在的影响力移除目标。", null);
                }

                if (context.Node.FlowStage == string.Empty)
                {
                    return EffectStepResult.Continue("awaiting_target").AddInteraction(
                        CreateRemovalInteraction(context, candidates));
                }

                if (context.Node.FlowStage != "awaiting_target")
                {
                    return Failed(context, "invalid_flow_stage", "影响力移除 Effect 阶段无效。", null);
                }

                influenceId = ReadAnswer(context.GetLatestInteractionAnswer());
                if (string.IsNullOrEmpty(influenceId) || !ContainsCandidate(candidates, influenceId))
                {
                    return Failed(context, "invalid_removal_target", "影响力移除目标已经不再属于候选范围。", null);
                }
            }

            if (context.Registry.OperationCandidates.Has(OperationCandidateQuery.Remove))
            {
                var legal = GetExistingInfluenceCandidates(context.State, candidateScope.Count > 0 ? candidateScope : null);
                if (legal.Contains(influenceId) && !FilterSubjectCandidates(context, legal).Contains(influenceId)) return EffectStepResult.Failed(TargetExcluded);
            }
            InfluenceOperationResult result = influenceService.Remove(context.State, influenceId);
            if (!result.Succeeded)
            {
                return Failed(context, result.StableFailureCode, result.Reason, Result(result, "failed", result.Reason));
            }

            var step = EffectStepResult.Completed(Result(result, "removed", string.Empty));
            step.AddEvent(CreateRemovedEvent(context.Node, result, reasonId, causeKind, replaceEffectId));
            step.AddLog(new EffectLogEntrySpec
            {
                PlayerId = playerId,
                Message = "影响力已移除并返回玩家供给区。"
            });
            return step;
        }

        private EffectStepResult ExecuteMove(EffectExecutionContext context)
        {
            if (InfluenceSelectionFlow.IsSelection(context.Node.EffectTypeId, context.Node.NormalizedArguments))
                return InfluenceSelectionFlow.Execute(context, influenceService);
            if (ReadStableId(context.Node.NormalizedArguments, "targetInfluence", "influence").Length == 0 &&
                !TryGet(context.Node.NormalizedArguments, "moves", out _)) return ExecuteDispatchMove(context);
            if (ItemZoneLegacyProjection.IsActive(context.State)) return ExecuteItemMove(context);
            if (context.Node.PendingOutcome != EffectPendingOutcome.None)
            {
                return EffectStepResult.Completed(context.Node.NormalizedResult.Clone());
            }

            int playerId;
            string causeKind;
            List<MoveItem> moves;
            string diagnostic;
            if (!TryReadMoves(context.Node.NormalizedArguments, out playerId, out moves, out causeKind, out diagnostic))
            {
                return Failed(context, "invalid_arguments", diagnostic, null);
            }

            var requests = new List<InfluenceMoveRequest>(moves.Count);
            for (var i = 0; i < moves.Count; i++)
            {
                InfluencePlacement placement = influenceService.FindInfluence(context.State, moves[i].InfluenceId);
                if (placement == null)
                {
                    var missing = InfluenceOperationResult.Failure(
                        InfluenceFailureCode.InfluenceNotFound,
                        "要移动的影响力不存在。",
                        playerId,
                        moves[i].InfluenceId,
                        false,
                        moves[i].InfluenceId);
                    return Failed(context, missing.StableFailureCode, missing.Reason, Result(missing, "failed", missing.Reason));
                }

                moves[i].FromSlotId = placement.SlotId;
                requests.Add(new InfluenceMoveRequest(placement.SlotId, moves[i].TargetSlotId));
            }

            var policies = context.Registry.OperationCandidates;
            if (policies.Has(OperationCandidateQuery.MoveSource))
            {
                var sources = FilterSubjectCandidates(context, GetExistingInfluenceCandidates(context.State, null));
                if (moves.Any(move => !sources.Contains(move.InfluenceId))) return EffectStepResult.Failed("invalid_influence_target");
            }
            if (policies.Has(OperationCandidateQuery.MoveDestination))
            {
                var preview = GameStateCloneService.DeepClone(context.State);
                var previewContext = new EffectExecutionContext(preview, preview.EffectRuntime.EffectNodes.Single(n => n.EffectId == context.Node.EffectId), context.Registry);
                foreach (var move in moves)
                {
                    if (DestinationExcluded(previewContext, move.InfluenceId, move.TargetSlotId)) return EffectStepResult.Failed("invalid_movement_destination");
                    var moved = influenceService.Move(preview, playerId, move.InfluenceId, move.TargetSlotId);
                    if (!moved.Succeeded) return EffectStepResult.Failed(moved.StableFailureCode);
                }
            }
            InfluenceOperationResult result = moves.Count == 1
                ? influenceService.Move(context.State, playerId, moves[0].InfluenceId, moves[0].TargetSlotId)
                : influenceService.MoveAtomically(context.State, playerId, requests);
            if (!result.Succeeded)
            {
                return Failed(context, result.StableFailureCode, result.Reason, Result(result, "failed", result.Reason));
            }

            for (var i = 0; i < moves.Count; i++)
            {
                var moved = influenceService.FindInfluence(context.State, moves[i].InfluenceId);
                if (moved != null) moves[i].TargetSlotId = moved.SlotId;
            }

            var step = EffectStepResult.Completed(CreateMoveResult(context.State, result, moves));
            step.AddEvent(CreateMovedEvent(context.Node, result, moves, causeKind));
            step.AddLog(new EffectLogEntrySpec
            {
                PlayerId = playerId,
                Message = "影响力移动已提交。"
            });
            return step;
        }

        private EffectStepResult ExecuteReplace(EffectExecutionContext context)
        {
            if (InfluenceSelectionFlow.IsSelection(context.Node.EffectTypeId, context.Node.NormalizedArguments))
                return InfluenceSelectionFlow.Execute(context, influenceService);
            if (ItemZoneLegacyProjection.IsActive(context.State)) return ExecuteItemDeparture(context, true);
            EffectNodeRuntimeState node = context.Node;
            if (node.PendingOutcome != EffectPendingOutcome.None)
            {
                return EffectStepResult.Completed(node.NormalizedResult.Clone());
            }

            int playerId;
            string targetInfluenceId;
            InfluenceSourceReference source;
            RuleSubjectReference owner;
            string causeKind;
            string diagnostic;
            if (!TryReadReplace(node.NormalizedArguments, out playerId, out targetInfluenceId, out source, out owner, out causeKind, out diagnostic))
            {
                return Failed(context, "invalid_arguments", diagnostic, null);
            }

            if (node.FlowStage == "")
            {
                InfluencePlacement target = influenceService.FindInfluence(context.State, targetInfluenceId);
                if (target == null)
                {
                    var missing = InfluenceOperationResult.Failure(
                        InfluenceFailureCode.InfluenceNotFound,
                        "替换目标影响力不存在。",
                        playerId,
                        targetInfluenceId,
                        false,
                        targetInfluenceId);
                    return Failed(context, missing.StableFailureCode, missing.Reason, Result(missing, "failed", missing.Reason));
                }

                if (context.Registry.OperationCandidates.Has(OperationCandidateQuery.Replace) &&
                    !FilterSubjectCandidates(context, GetExistingInfluenceCandidates(context.State, null)).Contains(targetInfluenceId)) return EffectStepResult.Failed("invalid_influence_target");
                return EffectStepResult.Continue("remove_started")
                    .AddChild(InfluenceEffectSpecFactory.RemoveInfluence(
                        playerId,
                        target.InfluenceId,
                        "replace",
                        InfluenceCauseKinds.Replace,
                        node.EffectId));
            }

            EffectNodeRuntimeState removalNode = GetOnlyChild(context, InfluenceEffectTypeIds.RemoveInfluence);
            if (removalNode == null || removalNode.Status == EffectNodeStatus.Failed)
            {
                NormalizedValue failedResult = removalNode == null
                    ? NormalizedValue.CreateNull()
                    : removalNode.NormalizedResult.Clone();
                string reason = removalNode == null ? "移除阶段未完成。" : removalNode.FailureReason;
                return EffectStepResult.Failed("remove_failed", failedResult)
                    .AddLog(new EffectLogEntrySpec { PlayerId = playerId, Message = "影响力替换的移除阶段失败：" + reason });
            }

            if (node.FlowStage == "remove_started")
            {
                string removedSlotId = ReadStableId(removalNode.NormalizedResult, "slotId", "slot");
                if (string.IsNullOrEmpty(removedSlotId))
                {
                    return EffectStepResult.Failed("remove_failed", removalNode.NormalizedResult.Clone());
                }

                return EffectStepResult.Continue("place_started")
                    .AddChild(InfluenceEffectSpecFactory.PlaceInfluence(
                        playerId,
                        removedSlotId,
                        source.SourceId,
                        owner,
                        causeKind,
                        node.EffectId));
            }

            EffectNodeRuntimeState placementNode = GetOnlyChild(context, InfluenceEffectTypeIds.PlaceInfluence);
            if (placementNode == null)
            {
                return EffectStepResult.Failed("place_failed", NormalizedValue.CreateNull());
            }

            if (placementNode.Status == EffectNodeStatus.Failed || ItemTransferEffectExecutor.Value(placementNode.NormalizedResult, "changed")?.BooleanValue != true)
            {
                var placementReason = ReadString(placementNode.NormalizedResult, "reasonCode", ReadString(placementNode.NormalizedResult, "reason", placementNode.FailureReason));
                return EffectStepResult.Completed(CreateReplaceResult(
                    "removed_only",
                    removalNode.NormalizedResult,
                    placementNode.NormalizedResult,
                    placementReason))
                    .AddLog(new EffectLogEntrySpec
                    {
                        PlayerId = playerId,
                        Message = "影响力替换完成了移除，但重新放置失败，未回滚。"
                    });
            }

            var result = EffectStepResult.Completed(CreateReplaceResult(
                "replaced",
                removalNode.NormalizedResult,
                placementNode.NormalizedResult,
                string.Empty));
            result.AddEvent(CreateReplacedEvent(node, removalNode, placementNode, causeKind));
            result.AddLog(new EffectLogEntrySpec
            {
                PlayerId = playerId,
                Message = "影响力替换已完成。"
            });
            return result;
        }

        private static EffectStepResult Failed(
            EffectExecutionContext context,
            string failureCode,
            string diagnostic,
            NormalizedValue result)
        {
            return EffectStepResult.Failed(
                    failureCode ?? "failed",
                    result ?? NormalizedValue.CreateObject(new List<NormalizedValueEntry>()))
                .AddLog(new EffectLogEntrySpec
                {
                    PlayerId = context.Node.PlayerId,
                    Message = "影响力 Effect 提交失败：" + (diagnostic ?? failureCode) + "。"
                });
        }

        private static ItemSubjectRef ItemOwner(RuleSubjectReference owner) => owner.SubjectType == "player"
            ? ItemSubjectRef.Player(owner.PlayerId) : owner.SubjectType == "company"
                ? ItemSubjectRef.Company(string.IsNullOrEmpty(owner.DefinitionId) ? owner.InstanceId : owner.DefinitionId)
                : throw new InvalidOperationException("unknown_subject");

        internal const string TargetExcluded = "influence_target_excluded";
        internal static List<string> SubjectCandidates(EffectExecutionContext context) =>
            FilterSubjectCandidates(context, LegalSubjectCandidates(context));

        private static List<string> LegalSubjectCandidates(EffectExecutionContext context)
        {
            using var diagnostic=GameStateCloneService.MeasureDiagnostic("influence.subject_candidates");
            var args = context.Node.NormalizedArguments;
            string filter = ItemTransferEffectExecutor.Text(args, "subjectFilter", ItemTransferEffectExecutor.Text(args, "ownerFilter", "any"));
            var excluded = ItemTransferEffectExecutor.Value(args, "excludedSubjectKeys")?.Items?.Select(value => value.StringValue).ToList();
            var candidates = new InfluenceSubjectQuery().GetCandidateItemIds(context.State, context.Node.PlayerId, filter, excluded).ToList();
            var scope = ItemTransferEffectExecutor.Value(args, "candidateScope");
            if (scope != null) candidates.RemoveAll(id => !scope.Items.Any(value => (value.Kind == NormalizedValueKind.StableReference ? value.ReferenceId : value.StringValue) == id));
            return InfluenceSelectionFlow.ApplyParentScope(context, candidates);
        }

        private static EffectStepResult FixedSubjectFailure(EffectExecutionContext context, string id, string kind) =>
            EffectStepResult.Failed(context.Registry.OperationCandidates.Has(kind) && LegalSubjectCandidates(context).Contains(id)
                ? TargetExcluded : "invalid_influence_target");

        internal static List<string> FilterSubjectCandidates(EffectExecutionContext context, IEnumerable<string> candidates)
        {
            string kind = context.Node.EffectTypeId == ReplaceEffectTypeId ? OperationCandidateQuery.Replace :
                context.Node.EffectTypeId == MoveEffectTypeId ? OperationCandidateQuery.MoveSource : OperationCandidateQuery.Remove;
            return context.Registry.OperationCandidates.Apply(context, kind, candidates);
        }

        private IReadOnlyList<string> MovementDestinations(EffectExecutionContext context, string itemId) =>
            context.Registry.OperationCandidates.Apply(context, OperationCandidateQuery.MoveDestination,
                influenceService.GetLegalMovementSlotIds(context.State, itemId), itemId);

        private bool DestinationExcluded(EffectExecutionContext context, string itemId, string slotId) =>
            context.Registry.OperationCandidates.Has(OperationCandidateQuery.MoveDestination) && !MovementDestinations(context, itemId).Contains(slotId);

        private EffectStepResult ExecuteItemDeparture(EffectExecutionContext context, bool replace)
        {
            if (context.Node.DefinitionVersion == DefinitionVersion) return ExecuteItemDepartureV2(context, replace);
            var node = context.Node;
            var args = node.NormalizedArguments;
            if (node.FlowStage == "awaiting_destination")
            {
                string id = ItemTransferEffectExecutor.Text(node.ContinuationData, "pendingItemId");
                string handoff = ItemTransferEffectExecutor.Text(node.ContinuationData, "destinationHandoffResponseId");
                if (handoff.Length > 0)
                {
                    var response = context.State.EffectRuntime.DeferredResponses.SingleOrDefault(value => value.DeferredResponseId == handoff);
                    if (response == null || response.SourceDepartureEffectId != node.EffectId || response.ReservedItemId != id ||
                        !new InfluenceDestinationResolver().TryValidateDeferredDestination(context.State, response, out _))
                        return EffectStepResult.Failed("deferred_destination_handoff_invalid");
                    InfluenceDestinationResolver.Set(node.NormalizedResult, "deferredResponseId", NormalizedValue.CreateString(handoff));
                    InfluenceDestinationResolver.Set(node.NormalizedResult, "destination", ItemTransferEffectExecutor.Object(
                        "zoneId", NormalizedValue.CreateString(response.Status == DeferredResponseStatus.Pending ? response.ReservationZoneId : response.ResolvedDestinationZoneId),
                        "slotId", NormalizedValue.CreateString(string.Empty)));
                    return EffectStepResult.Completed(node.NormalizedResult.Clone());
                }
                new InfluenceDestinationResolver().ReturnToSupply(context, id);
                var item = new ItemZoneQuery().FindItem(context.State, id);
                InfluenceDestinationResolver.Set(node.NormalizedResult, "destination", ItemTransferEffectExecutor.Object("zoneId", NormalizedValue.CreateString(item.ZoneId), "slotId", NormalizedValue.CreateString(item.SlotId)));
                return EffectStepResult.Completed(node.NormalizedResult.Clone());
            }
            if (node.FlowStage == "placing_replacement")
            {
                var placedRoot = context.ChildNodes.Single(child => child.EffectTypeId == PlaceEffectTypeId || context.State.EffectRuntime.InfluencePlaceMappings.Any(m => m.ActualRootEffectId == child.EffectId));
                var placed = InfluencePlaceAttachment.ResultNode(context.State, placedRoot.EffectId);
                bool success = placed.Status == EffectNodeStatus.Completed && ItemTransferEffectExecutor.Value(placed.NormalizedResult, "changed")?.BooleanValue == true;
                InfluenceDestinationResolver.Set(node.NormalizedResult, "outcome", NormalizedValue.CreateString(success ? "replaced" : "removed_only"));
                InfluenceDestinationResolver.Set(node.NormalizedResult, "placed", placed.NormalizedResult.Clone());
                var step = EffectStepResult.Continue("awaiting_destination");
                // 替换离场只有 Replaced；失败仅移除时才成为真正 Removed。
                if (!success)
                {
                    InfluenceDestinationResolver.Set(node.ContinuationData, "pendingDepartureKind", NormalizedValue.CreateString("remove"));
                    InfluenceDestinationResolver.Set(node.NormalizedResult, "removedItemIds", ItemTransferEffectExecutor.Value(node.NormalizedResult, "affectedItemIds").Clone());
                    InfluenceDestinationResolver.Set(node.NormalizedResult, "replacedItemIds", ItemTransferEffectExecutor.Strings(Array.Empty<string>()));
                }
                string eventType = success ? InfluenceEventTypeIds.InfluenceReplaced : InfluenceEventTypeIds.InfluenceRemoved;
                InfluenceDestinationResolver.Set(node.NormalizedResult, "actualEventTypes", ItemTransferEffectExecutor.Strings(success ? new[] { InfluenceEventTypeIds.InfluencePlaced, eventType } : new[] { eventType }));
                return step.AddEvent(Event(node, eventType, ItemTransferEffectExecutor.Text(node.ContinuationData, "pendingItemId"), "departure", DeparturePayload(context, eventType)));
            }
            if (node.FlowStage != "" && node.FlowStage != "awaiting_target") return EffectStepResult.Failed("invalid_flow_stage");
            if (!TryPlayer(args, "executingPlayer", out var playerId) || playerId != node.PlayerId || context.State.FindPlayer(playerId) == null) return EffectStepResult.Failed("invalid_player");
            string exactTarget = ReadStableId(args, "targetInfluence", "influence");
            if (exactTarget.Length > 0 && CharacterLifecycleService.TryAwaitDeferredDependencies(context, new DeferredDependencyQuery {
                DependencyKind = DeferredDependencyKind.ExactItemUse, ItemIds = new List<string> { exactTarget } })) return CharacterLifecycleService.DeferredDependencyWait();
            var candidates = SubjectCandidates(context);
            string target = ReadStableId(args, "targetInfluence", "influence");
            if (target.Length == 0)
            {
                if (candidates.Count == 0) return EmptyResult();
                if (node.FlowStage == "awaiting_target") target = ReadAnswer(context.GetLatestInteractionAnswer());
                if (target.Length == 0 || !candidates.Contains(target))
                    return EffectStepResult.Continue("awaiting_target").AddInteraction(ItemTransferEffectExecutor.PrepareInteraction(context, CreateRemovalInteraction(context, candidates)));
            }
            if (!candidates.Contains(target)) return EffectStepResult.Failed("invalid_influence_target");
            if (replace && !TryReadReplace(args, out _, out _, out _, out _, out _, out var diagnostic)) return Failed(context, "invalid_arguments", diagnostic, null);
            var fact = influenceService.Depart(context, target, replace ? "replace" : "remove");
            if (!fact.Succeeded) return EffectStepResult.Failed(fact.StableFailureCode);
            node.NormalizedResult = Result(fact, replace ? "replacement_pending" : "removed", "");
            if (replace)
            {
                TryReadReplace(args, out _, out _, out var source, out var owner, out var cause, out _);
                return EffectStepResult.Continue("placing_replacement").AddChild(InfluenceEffectSpecFactory.PlaceInfluence(playerId, fact.SlotId, source.SourceId, owner, cause, node.EffectId, ReadString(args, "itemTypeId", "")));
            }
            return EffectStepResult.Continue("awaiting_destination").AddEvent(Event(node, InfluenceEventTypeIds.InfluenceRemoved, target, "removed", DeparturePayload(context, InfluenceEventTypeIds.InfluenceRemoved)));
        }

        private EffectStepResult ExecuteItemMove(EffectExecutionContext context)
        {
            if (!TryPlayer(context.Node.NormalizedArguments, "executingPlayer", out var executingPlayer) || executingPlayer != context.Node.PlayerId || context.State.FindPlayer(executingPlayer) == null) return EffectStepResult.Failed("invalid_player");
            if (context.Node.FlowStage != "" && context.Node.FlowStage != "awaiting_destination_slot") return EffectStepResult.Failed("invalid_flow_stage");
            var candidates = SubjectCandidates(context);
            string directId = ReadStableId(context.Node.NormalizedArguments, "targetInfluence", "influence");
            if (directId.Length > 0 && CharacterLifecycleService.TryAwaitDeferredDependencies(context, new DeferredDependencyQuery {
                DependencyKind = DeferredDependencyKind.ExactItemUse, ItemIds = new List<string> { directId } })) return CharacterLifecycleService.DeferredDependencyWait();
            if (directId.Length > 0 && !candidates.Contains(directId)) return FixedSubjectFailure(context, directId, OperationCandidateQuery.MoveSource);
            if (directId.Length > 0 && ReadStableId(context.Node.NormalizedArguments, "targetSlotId", "slot").Length == 0)
            {
                if (context.Node.FlowStage != "" && context.Node.FlowStage != "awaiting_destination_slot") return EffectStepResult.Failed("invalid_flow_stage");
                var destinations = MovementDestinations(context, directId);
                if (destinations.Count == 0) return EffectStepResult.Failed("no_legal_movement_destination");
                string chosen = context.Node.FlowStage == "awaiting_destination_slot" ? ReadAnswer(context.GetLatestInteractionAnswer()) : "";
                if (!destinations.Contains(chosen)) return EffectStepResult.Continue("awaiting_destination_slot").AddInteraction(ItemTransferEffectExecutor.PrepareInteraction(context, CreatePlacementInteraction(context, destinations)));
                var fact = influenceService.Move(context, directId, chosen);
                if (!fact.Succeeded) return EffectStepResult.Failed(fact.StableFailureCode);
                return EffectStepResult.Completed(Result(fact, "moved", "")).AddEvent(Event(context.Node, InfluenceEventTypeIds.InfluenceMoved, directId, "moved", MovementPayload(context.Node, Result(fact, "moved", ""), new[] { new MoveItem { InfluenceId = directId, FromSlotId = fact.FromSlotId, TargetSlotId = chosen } })));
            }
            if (!TryReadMoves(context.Node.NormalizedArguments, out var player, out var moves, out var cause, out var diagnostic) || player != context.Node.PlayerId)
                return Failed(context, "invalid_arguments", diagnostic, null);
            if (moves.Select(move => move.InfluenceId).Distinct().Count() != moves.Count) return EffectStepResult.Failed("duplicate_item_id");
            if (CharacterLifecycleService.TryAwaitDeferredDependencies(context, new DeferredDependencyQuery {
                DependencyKind = DeferredDependencyKind.ExactItemUse, ItemIds = moves.Select(move => move.InfluenceId).ToList() })) return CharacterLifecycleService.DeferredDependencyWait();
            if (moves.Any(move => !candidates.Contains(move.InfluenceId))) return EffectStepResult.Failed("invalid_influence_target");
            // 先在隔离预览中按同一业务校验整组；任何失败不提交前半组。
            if (moves.Count > 1)
            {
                var preview = GameStateCloneService.DeepClone(context.State);
                var previewContext = new EffectExecutionContext(preview, preview.EffectRuntime.EffectNodes.Single(node => node.EffectId == context.Node.EffectId), context.Registry);
                foreach (var move in moves)
                {
                    if (DestinationExcluded(previewContext, move.InfluenceId, move.TargetSlotId)) return EffectStepResult.Failed("invalid_movement_destination");
                    var result = influenceService.Move(previewContext, move.InfluenceId, move.TargetSlotId);
                    if (!result.Succeeded) return EffectStepResult.Failed(result.StableFailureCode);
                }
            }
            if (moves.Count == 1 && DestinationExcluded(context, moves[0].InfluenceId, moves[0].TargetSlotId)) return EffectStepResult.Failed("invalid_movement_destination");
            var subjects = new List<string>();
            foreach (var move in moves)
            {
                var item = new ItemZoneQuery().FindItem(context.State, move.InfluenceId);
                move.FromSlotId = item.SlotId;
                var result = influenceService.Move(context, move.InfluenceId, move.TargetSlotId);
                if (!result.Succeeded) return EffectStepResult.Failed(result.StableFailureCode);
                if (moves.Count == 1) return EffectStepResult.Completed(Result(result, "moved", "")).AddEvent(Event(context.Node, InfluenceEventTypeIds.InfluenceMoved, move.InfluenceId, "moved", MovementPayload(context.Node, Result(result, "moved", ""), moves)));
                subjects.AddRange(result.OriginalSubjectKeys);
            }
            var batchResult = ItemTransferEffectExecutor.Object("changed", NormalizedValue.CreateBoolean(true), "operationKind", NormalizedValue.CreateString("move"),
                "moves", CreateMoveArray(moves), "affectedItemIds", ItemTransferEffectExecutor.Strings(moves.Select(move => move.InfluenceId)),
                "originalSubjectKeys", ItemTransferEffectExecutor.Strings(subjects), "removedItemIds", ItemTransferEffectExecutor.Strings(Array.Empty<string>()),
                "replacedItemIds", ItemTransferEffectExecutor.Strings(Array.Empty<string>()), "actualEventTypes", ItemTransferEffectExecutor.Strings(new[] { InfluenceEventTypeIds.InfluenceMoved }));
            return EffectStepResult.Completed(batchResult).AddEvent(Event(context.Node, InfluenceEventTypeIds.InfluenceMoved, "", "moved", MovementPayload(context.Node, batchResult, moves)));
        }

        private EffectStepResult ExecuteDispatchMove(EffectExecutionContext context)
        {
            var node = context.Node;
            var owner = context.State.EffectRuntime.EffectNodes.FindLast(candidate => candidate.EffectId == node.ParentEffectId);
            bool validDispatchChildCount = owner != null &&
                (owner.ChildEffectIds.Count == 2 ||
                 (owner.FlowStage == "first_move" && owner.ChildEffectIds.Count == 1 &&
                  ItemTransferEffectExecutor.Value(owner.NormalizedArguments, "consumeMainAction")?.BooleanValue == false));
            if (owner == null || owner.EffectTypeId != InfluenceDispatchActionEffectExecutor.TypeId ||
                owner.PlayerId != node.PlayerId || !validDispatchChildCount ||
                !TryPlayer(node.NormalizedArguments, "executingPlayer", out var playerId) || playerId != node.PlayerId ||
                ItemTransferEffectExecutor.Text(node.NormalizedArguments, "subjectFilter") != "self" ||
                !ItemZoneLegacyProjection.IsActive(context.State))
                return EffectStepResult.Failed("dispatch_owner_required");
            int index = owner.ChildEffectIds.IndexOf(node.EffectId);
            if (index < 0) return EffectStepResult.Failed("invalid_dispatch_children");
            if (index > 0)
            {
                var preceding = context.State.EffectRuntime.EffectNodes.FindLast(candidate => candidate.EffectId == owner.ChildEffectIds[index - 1]);
                if (preceding == null) return EffectStepResult.Failed("invalid_dispatch_children");
                if (preceding.Status == EffectNodeStatus.Failed)
                    return EffectStepResult.Failed(preceding.FailureReason,
                        ItemTransferEffectExecutor.Object("changed", NormalizedValue.CreateBoolean(false),
                            "blockedByEffectId", NormalizedValue.CreateStableReference("effect", preceding.EffectId)));
                if (preceding.Status != EffectNodeStatus.Completed) return EffectStepResult.Failed("dispatch_order_invalid");
            }
            if (node.PendingOutcome != EffectPendingOutcome.None) return EffectStepResult.Completed(node.NormalizedResult.Clone());
            if (node.FlowStage != string.Empty && node.FlowStage != "awaiting_source" && node.FlowStage != "awaiting_destination_slot")
                return EffectStepResult.Failed("invalid_flow_stage");
            var answer = node.FlowStage == string.Empty ? null : context.GetLatestInteractionAnswer();
            if (answer?.Kind == NormalizedValueKind.Boolean && !answer.BooleanValue)
                return EffectStepResult.Completed(ItemTransferEffectExecutor.Object("changed", NormalizedValue.CreateBoolean(false),
                    "outcome", NormalizedValue.CreateString("skipped"), "reasonCode", NormalizedValue.CreateString("player_skipped"),
                    "affectedItemIds", ItemTransferEffectExecutor.Strings(Array.Empty<string>()),
                    "actualEventTypes", ItemTransferEffectExecutor.Strings(Array.Empty<string>())));

            string sourceId;
            if (node.FlowStage == "awaiting_destination_slot")
            {
                sourceId = ReadStableId(node.ContinuationData, "selectedInfluenceId", "influence");
                var item = new ItemZoneQuery().FindItem(context.State, sourceId);
                if (item?.OwnerSubject.Kind != ItemSubjectKind.Player || item.OwnerSubject.PlayerId != playerId)
                    return EffectStepResult.Failed("invalid_influence_target");
                string target = ReadAnswer(answer);
                if (context.Registry.OperationCandidates.Has(OperationCandidateQuery.MoveSource) && !SubjectCandidates(context).Contains(sourceId))
                    return EffectStepResult.Failed("invalid_influence_target");
                if (DestinationExcluded(context, sourceId, target)) return EffectStepResult.Failed("invalid_movement_destination");
                var fact = influenceService.Move(context, sourceId, target);
                if (!fact.Succeeded) return EffectStepResult.Failed(fact.StableFailureCode);
                var result = Result(fact, "moved", string.Empty);
                return EffectStepResult.Completed(result).AddEvent(Event(node, InfluenceEventTypeIds.InfluenceMoved, sourceId, "moved",
                    MovementPayload(node, result, new[] { new MoveItem { InfluenceId = sourceId, FromSlotId = fact.FromSlotId, TargetSlotId = target } })));
            }

            var sources = SubjectCandidates(context);
            if (node.FlowStage == string.Empty)
            {
                // 本次来源均属本人，目标资格只依赖同一主体；不展开来源与目标的笛卡尔积。
                if (context.Registry.OperationCandidates.Has(OperationCandidateQuery.MoveDestination))
                    sources.RemoveAll(id => MovementDestinations(context, id).Count == 0);
                if (sources.Count == 0 || influenceService.GetLegalMovementSlotIds(context.State, sources[0]).Count == 0) return EmptyResult();
                return EffectStepResult.Continue("awaiting_source").AddInteraction(CreateDispatchMoveInteraction(context, sources, true));
            }
            sourceId = ReadAnswer(answer);
            if (!sources.Contains(sourceId)) return EffectStepResult.Failed("invalid_influence_target");
            var destinations = MovementDestinations(context, sourceId);
            if (destinations.Count == 0) return EffectStepResult.Failed("no_legal_movement_destination");
            ItemTransferEffectExecutor.Set(node, "selectedInfluenceId", InfluenceEffectSpecFactory.InfluenceReference(sourceId));
            return EffectStepResult.Continue("awaiting_destination_slot").AddInteraction(CreateDispatchMoveInteraction(context, destinations, false));
        }

        private static EffectInteractionSpec CreateDispatchMoveInteraction(EffectExecutionContext context, IReadOnlyList<string> candidates, bool source)
        {
            var request = new EffectInteractionSpec
            {
                SourceNodeId = context.Node.EffectId,
                InteractionTypeId = source ? InfluenceDispatchActionEffectExecutor.SourceInteractionTypeId : InfluenceDispatchActionEffectExecutor.TargetInteractionTypeId,
                PromptKey = source ? InfluenceDispatchActionEffectExecutor.SourcePromptKey : InfluenceDispatchActionEffectExecutor.TargetPromptKey,
                Visibility = GameStateVisibilityPolicy.Owner,
                AnsweringPlayerId = context.Node.PlayerId,
                AllowDecline = true,
                AnswerSchema = "candidate_id",
                MinSelections = 1,
                MaxSelections = 1
            };
            request.CandidateIds.AddRange(candidates);
            return ItemTransferEffectExecutor.PrepareInteraction(context, request);
        }

        private static NormalizedValue MovementPayload(EffectNodeRuntimeState node, NormalizedValue result, IList<MoveItem> moves)
        {
            var payload = result.Clone();
            InfluenceDestinationResolver.Set(payload, "causeKind", NormalizedValue.CreateString(ReadString(node.NormalizedArguments, "causeKind", InfluenceCauseKinds.Direct)));
            InfluenceDestinationResolver.Set(payload, "executingPlayerId", NormalizedValue.CreateInteger(node.PlayerId));
            InfluenceDestinationResolver.Set(payload, "moves", CreateMoveArray(moves));
            return payload;
        }

        internal static EffectStepResult EmptyResult(string reasonCode = "no_candidates") => EffectStepResult.Completed(ItemTransferEffectExecutor.Object("changed", NormalizedValue.CreateBoolean(false), "reasonCode", NormalizedValue.CreateString(reasonCode), "affectedItemIds", ItemTransferEffectExecutor.Strings(Array.Empty<string>()), "originalSubjectKeys", ItemTransferEffectExecutor.Strings(Array.Empty<string>()), "removedItemIds", ItemTransferEffectExecutor.Strings(Array.Empty<string>()), "replacedItemIds", ItemTransferEffectExecutor.Strings(Array.Empty<string>()), "actualEventTypes", ItemTransferEffectExecutor.Strings(Array.Empty<string>())));

        private static bool MatchesSubjectArguments(EffectExecutionContext context, ItemSubjectRef owner)
        {
            var key = InfluenceSubjectQuery.GetSubjectKey(owner);
            string filter = ItemTransferEffectExecutor.Text(context.Node.NormalizedArguments, "subjectFilter", "any");
            var excluded = ItemTransferEffectExecutor.Value(context.Node.NormalizedArguments, "excludedSubjectKeys");
            return InfluenceSubjectQuery.Matches(key, context.Node.PlayerId, filter) && (excluded == null || !excluded.Items.Any(value => value.StringValue == key));
        }

        private static NormalizedValue DeparturePayload(EffectExecutionContext context, string eventType)
        {
            var node = context.Node;
            var payload = node.NormalizedResult.Clone();
            var id = ItemTransferEffectExecutor.Text(node.ContinuationData, "pendingItemId");
            InfluenceDestinationResolver.Set(payload, "causeKind", NormalizedValue.CreateString(ReadString(node.NormalizedArguments, "causeKind", InfluenceCauseKinds.Direct)));
            InfluenceDestinationResolver.Set(payload, "executingPlayerId", NormalizedValue.CreateInteger(node.PlayerId));
            InfluenceDestinationResolver.Set(payload, "parentOperationEffectId", StringOrNull(node.ParentEffectId));
            InfluenceDestinationResolver.Set(payload, "fromSlot", GetResultReference(node.NormalizedResult, "fromSlotId", "slot"));
            if (eventType == InfluenceEventTypeIds.InfluenceRemoved)
            {
                InfluenceDestinationResolver.Set(payload, "removeEffectId", InfluenceEffectSpecFactory.EffectReference(node.EffectId));
                InfluenceDestinationResolver.Set(payload, "influenceRefBeforeRemoval", InfluenceEffectSpecFactory.InfluenceReference(id));
                InfluenceDestinationResolver.Set(payload, "reasonId", NormalizedValue.CreateString(ReadString(node.NormalizedArguments, "reasonId", "rule.unspecified")));
            }
            else
            {
                var placedRoot = context.ChildNodes.Single(child => child.EffectTypeId == PlaceEffectTypeId || context.State.EffectRuntime.InfluencePlaceMappings.Any(m => m.ActualRootEffectId == child.EffectId));
                var placed = InfluencePlaceAttachment.ResultNode(context.State, placedRoot.EffectId);
                InfluenceDestinationResolver.Set(payload, "replaceEffectId", InfluenceEffectSpecFactory.EffectReference(node.EffectId));
                InfluenceDestinationResolver.Set(payload, "placeEffectId", InfluenceEffectSpecFactory.EffectReference(placed.EffectId));
                InfluenceDestinationResolver.Set(payload, "placedInfluenceRef", GetResultReference(placed.NormalizedResult, "influenceId", "influence"));
                InfluenceDestinationResolver.Set(payload, "removedInfluenceRef", InfluenceEffectSpecFactory.InfluenceReference(id));
                InfluenceDestinationResolver.Set(payload, "slot", GetResultReference(node.NormalizedResult, "slotId", "slot"));
            }
            return payload;
        }

        private static EffectNodeRuntimeState GetOnlyChild(EffectExecutionContext context, string typeId)
        {
            for (var i = context.Node.ChildEffectIds.Count - 1; i >= 0; i--)
            {
                EffectNodeRuntimeState child = context.State.EffectRuntime.EffectNodes.Find(
                    candidate => candidate != null && candidate.EffectId == context.Node.ChildEffectIds[i]);
                if (child != null && child.EffectTypeId == typeId) return child;
            }

            return null;
        }

        private static NormalizedValue Result(InfluenceOperationResult result, string outcome, string reason)
        {
            var entries = new List<NormalizedValueEntry>
            {
                InfluenceEffectSpecFactory.Entry("changed", NormalizedValue.CreateBoolean(result?.Changed ?? false)),
                InfluenceEffectSpecFactory.Entry("operationKind", InfluenceEffectSpecFactory.String(result?.OperationKind ?? "")),
                InfluenceEffectSpecFactory.Entry("affectedItemIds", ItemTransferEffectExecutor.Strings(result?.AffectedItemIds ?? new List<string>())),
                InfluenceEffectSpecFactory.Entry("removedItemIds", ItemTransferEffectExecutor.Strings(result?.RemovedItemIds ?? new List<string>())),
                InfluenceEffectSpecFactory.Entry("replacedItemIds", ItemTransferEffectExecutor.Strings(result?.ReplacedItemIds ?? new List<string>())),
                InfluenceEffectSpecFactory.Entry("originalSubjectKeys", ItemTransferEffectExecutor.Strings(result?.OriginalSubjectKeys ?? new List<string>())),
                InfluenceEffectSpecFactory.Entry("actualEventTypes", ItemTransferEffectExecutor.Strings(result?.ActualEventTypes ?? new List<string>())),
                InfluenceEffectSpecFactory.Entry("positionChanges", NormalizedValue.CreateArray((result?.PositionChanges ?? new List<ItemPositionChange>()).Select(change => ItemTransferEffectExecutor.Object(
                    "itemId", NormalizedValue.CreateString(change.ItemId), "from", Position(change.From), "to", Position(change.To))).ToList())),
                InfluenceEffectSpecFactory.Entry("originalPosition", result?.PositionChanges.Count > 0 ? Position(result.PositionChanges[0].From) : NormalizedValue.CreateNull()),
                InfluenceEffectSpecFactory.Entry("destination", result?.PositionChanges.Count > 0 ? Position(result.PositionChanges[0].To) : NormalizedValue.CreateNull()),
                InfluenceEffectSpecFactory.Entry("outcome", InfluenceEffectSpecFactory.String(outcome)),
                InfluenceEffectSpecFactory.Entry("failureCode", InfluenceEffectSpecFactory.String(result == null ? "" : result.StableFailureCode)),
                InfluenceEffectSpecFactory.Entry("influenceId", string.IsNullOrEmpty(result == null ? "" : result.InfluenceId)
                    ? NormalizedValue.CreateNull()
                    : InfluenceEffectSpecFactory.InfluenceReference(result.InfluenceId)),
                InfluenceEffectSpecFactory.Entry("playerId", NormalizedValue.CreateInteger(result == null ? -1 : result.PlayerId)),
                InfluenceEffectSpecFactory.Entry("reason", InfluenceEffectSpecFactory.String(reason)),
                InfluenceEffectSpecFactory.Entry("slotId", string.IsNullOrEmpty(result == null ? "" : result.SlotId)
                    ? NormalizedValue.CreateNull()
                    : InfluenceEffectSpecFactory.SlotReference(result.SlotId)),
                InfluenceEffectSpecFactory.Entry("fromSlotId", string.IsNullOrEmpty(result == null ? "" : result.FromSlotId)
                    ? NormalizedValue.CreateNull()
                    : InfluenceEffectSpecFactory.SlotReference(result.FromSlotId))
            };
            return InfluenceEffectSpecFactory.Object(entries);
        }

        private static NormalizedValue Position(ItemPositionRef position) => ItemTransferEffectExecutor.Object("zoneId", NormalizedValue.CreateString(position.ZoneId), "slotId", NormalizedValue.CreateString(position.SlotId));

        private static NormalizedValue CreateMoveResult(GameState state, InfluenceOperationResult result, IList<MoveItem> moves)
        {
            var values = new List<NormalizedValue>();
            for (var i = 0; i < moves.Count; i++)
            {
                InfluencePlacement placement = state == null || state.Map == null || state.Map.Influences == null
                    ? null
                    : state.Map.Influences.Find(candidate => candidate != null && candidate.InfluenceId == moves[i].InfluenceId);
                values.Add(InfluenceEffectSpecFactory.Object(
                    InfluenceEffectSpecFactory.Entry("fromSlotId", InfluenceEffectSpecFactory.SlotReference(moves[i].FromSlotId)),
                    InfluenceEffectSpecFactory.Entry("influenceId", InfluenceEffectSpecFactory.InfluenceReference(moves[i].InfluenceId)),
                    InfluenceEffectSpecFactory.Entry("slotId", InfluenceEffectSpecFactory.SlotReference(placement == null ? moves[i].TargetSlotId : placement.SlotId))));
            }

            return InfluenceEffectSpecFactory.Object(
                InfluenceEffectSpecFactory.Entry("moves", NormalizedValue.CreateArray(values)),
                InfluenceEffectSpecFactory.Entry("outcome", InfluenceEffectSpecFactory.String("moved")));
        }

        private static NormalizedValue CreateReplaceResult(
            string outcome,
            NormalizedValue removalResult,
            NormalizedValue placementResult,
            string placementFailureReason)
        {
            return InfluenceEffectSpecFactory.Object(
                InfluenceEffectSpecFactory.Entry("outcome", InfluenceEffectSpecFactory.String(outcome)),
                InfluenceEffectSpecFactory.Entry("removedInfluenceRef", GetResultReference(removalResult, "influenceId", "influence")),
                InfluenceEffectSpecFactory.Entry("slot", GetResultReference(removalResult, "slotId", "slot")),
                InfluenceEffectSpecFactory.Entry("removed", removalResult == null ? NormalizedValue.CreateNull() : removalResult.Clone()),
                InfluenceEffectSpecFactory.Entry("placed", placementResult == null ? NormalizedValue.CreateNull() : placementResult.Clone()),
                InfluenceEffectSpecFactory.Entry("placeFailureReason", InfluenceEffectSpecFactory.String(placementFailureReason)));
        }

        private static NormalizedValue GetResultReference(NormalizedValue value, string name, string type)
        {
            var id = ReadStableId(value, name, type);
            return string.IsNullOrEmpty(id) ? NormalizedValue.CreateNull() : NormalizedValue.CreateStableReference(type, id);
        }

        private static EffectEventRequest CreatePlacedEvent(
            EffectNodeRuntimeState node,
            InfluenceOperationResult result,
            string causeKind,
            string parentOperationEffectId,
            string replaceEffectId,
            RuleSubjectReference owner,
            InfluenceSourceReference source)
        {
            return Event(
                node,
                InfluenceEventTypeIds.InfluencePlaced,
                result.InfluenceId,
                "placed",
                CreateEventObject(
                    InfluenceEffectSpecFactory.Entry("causeKind", InfluenceEffectSpecFactory.String(causeKind)),
                    InfluenceEffectSpecFactory.Entry("placeEffectId", InfluenceEffectSpecFactory.EffectReference(node.EffectId)),
                    InfluenceEffectSpecFactory.Entry("executingPlayerId", NormalizedValue.CreateInteger(node.PlayerId)),
                    InfluenceEffectSpecFactory.Entry("influenceRefAfterPlacement", InfluenceEffectSpecFactory.InfluenceReference(result.InfluenceId)),
                    InfluenceEffectSpecFactory.Entry("ownerSubject", InfluenceEffectSpecFactory.SubjectValue(owner)),
                    InfluenceEffectSpecFactory.Entry("parentOperationEffectId", StringOrNull(parentOperationEffectId)),
                    InfluenceEffectSpecFactory.Entry("replaceEffectId", StringOrNull(replaceEffectId)),
                    InfluenceEffectSpecFactory.Entry("source", InfluenceEffectSpecFactory.SourceValue(source)),
                    InfluenceEffectSpecFactory.Entry("toSlot", InfluenceEffectSpecFactory.SlotReference(result.SlotId))));
        }

        private static EffectEventRequest CreateRemovedEvent(
            EffectNodeRuntimeState node,
            InfluenceOperationResult result,
            string reasonId,
            string causeKind,
            string replaceEffectId)
        {
            return Event(
                node,
                InfluenceEventTypeIds.InfluenceRemoved,
                result.InfluenceId,
                "removed",
                CreateEventObject(
                    InfluenceEffectSpecFactory.Entry("causeKind", InfluenceEffectSpecFactory.String(causeKind)),
                    InfluenceEffectSpecFactory.Entry("destination", InfluenceEffectSpecFactory.String(InfluenceIdentity.PlayerSupplySourceKind)),
                    InfluenceEffectSpecFactory.Entry("removeEffectId", InfluenceEffectSpecFactory.EffectReference(node.EffectId)),
                    InfluenceEffectSpecFactory.Entry("executingPlayerId", NormalizedValue.CreateInteger(node.PlayerId)),
                    InfluenceEffectSpecFactory.Entry("fromSlot", InfluenceEffectSpecFactory.SlotReference(result.FromSlotId)),
                    InfluenceEffectSpecFactory.Entry("influenceRefBeforeRemoval", InfluenceEffectSpecFactory.InfluenceReference(result.InfluenceId)),
                    InfluenceEffectSpecFactory.Entry("parentOperationEffectId", StringOrNull(node.ParentEffectId)),
                    InfluenceEffectSpecFactory.Entry("reasonId", InfluenceEffectSpecFactory.String(reasonId)),
                    InfluenceEffectSpecFactory.Entry("replaceEffectId", StringOrNull(replaceEffectId))));
        }

        private static EffectEventRequest CreateMovedEvent(
            EffectNodeRuntimeState node,
            InfluenceOperationResult result,
            IList<MoveItem> moves,
            string causeKind)
        {
            return Event(
                node,
                InfluenceEventTypeIds.InfluenceMoved,
                result.InfluenceId,
                "moved",
                CreateEventObject(
                    InfluenceEffectSpecFactory.Entry("causeKind", InfluenceEffectSpecFactory.String(causeKind)),
                    InfluenceEffectSpecFactory.Entry("executingPlayerId", NormalizedValue.CreateInteger(node.PlayerId)),
                    InfluenceEffectSpecFactory.Entry("moves", CreateMoveArray(moves))));
        }

        private static NormalizedValue CreateMoveArray(IList<MoveItem> moves)
        {
            var values = new List<NormalizedValue>();
            if (moves != null)
            {
                for (var i = 0; i < moves.Count; i++)
                {
                    values.Add(InfluenceEffectSpecFactory.Object(
                        InfluenceEffectSpecFactory.Entry("fromSlotId", InfluenceEffectSpecFactory.SlotReference(moves[i].FromSlotId)),
                        InfluenceEffectSpecFactory.Entry("influenceId", InfluenceEffectSpecFactory.InfluenceReference(moves[i].InfluenceId)),
                        InfluenceEffectSpecFactory.Entry("slotId", InfluenceEffectSpecFactory.SlotReference(moves[i].TargetSlotId))));
                }
            }

            return NormalizedValue.CreateArray(values);
        }

        private static EffectEventRequest CreateReplacedEvent(
            EffectNodeRuntimeState node,
            EffectNodeRuntimeState removal,
            EffectNodeRuntimeState placement,
            string causeKind)
        {
            string removedId = ReadStableId(removal.NormalizedResult, "influenceId", "influence");
            string placedId = ReadStableId(placement.NormalizedResult, "influenceId", "influence");
            string slotId = ReadStableId(placement.NormalizedResult, "slotId", "slot");
            return Event(
                node,
                InfluenceEventTypeIds.InfluenceReplaced,
                slotId,
                "replaced",
                CreateEventObject(
                    InfluenceEffectSpecFactory.Entry("causeKind", InfluenceEffectSpecFactory.String(causeKind)),
                    InfluenceEffectSpecFactory.Entry("executingPlayerId", NormalizedValue.CreateInteger(node.PlayerId)),
                    InfluenceEffectSpecFactory.Entry("replaceEffectId", InfluenceEffectSpecFactory.EffectReference(node.EffectId)),
                    InfluenceEffectSpecFactory.Entry("placeEffectId", InfluenceEffectSpecFactory.EffectReference(placement.EffectId)),
                    InfluenceEffectSpecFactory.Entry("placedInfluenceRef", InfluenceEffectSpecFactory.InfluenceReference(placedId)),
                    InfluenceEffectSpecFactory.Entry("removeEffectId", InfluenceEffectSpecFactory.EffectReference(removal.EffectId)),
                    InfluenceEffectSpecFactory.Entry("removedInfluenceRef", InfluenceEffectSpecFactory.InfluenceReference(removedId)),
                    InfluenceEffectSpecFactory.Entry("slot", InfluenceEffectSpecFactory.SlotReference(slotId))));
        }

        private static EffectEventRequest Event(
            EffectNodeRuntimeState node,
            string eventType,
            string targetId,
            string semanticKey,
            NormalizedValue payload)
        {
            return new EffectEventRequest
            {
                EventId = StableIdFactory.Create("event", node.EffectId, eventType, targetId ?? ""),
                EventType = eventType,
                SourceEffectId = node.EffectId,
                OwnerNodeId = node.EffectId,
                TargetEntityId = targetId ?? "",
                PlayerId = node.PlayerId,
                Payload = payload,
                ResponseKind = RuleEventResponseKind.Effects,
                DefinitionVersion = node.DefinitionVersion,
                Visibility = "public",
                SemanticKey = semanticKey
            };
        }

        private static NormalizedValue CreateEventObject(params NormalizedValueEntry[] entries)
        {
            return InfluenceEffectSpecFactory.Object(entries);
        }

        private static NormalizedValue StringOrNull(string value)
        {
            return string.IsNullOrEmpty(value) ? NormalizedValue.CreateNull() : NormalizedValue.CreateStableReference("effect", value);
        }

        private sealed class MoveItem
        {
            public string InfluenceId = string.Empty;
            public string TargetSlotId = string.Empty;
            public string FromSlotId = string.Empty;
        }

        private static bool TryReadPlace(
            NormalizedValue args,
            out int playerId,
            out string slotId,
            out RuleSubjectReference owner,
            out InfluenceSourceReference source,
            out string causeKind,
            out string replaceEffectId,
            out string diagnostic)
        {
            playerId = -1;
            slotId = string.Empty;
            owner = null;
            source = null;
            causeKind = InfluenceCauseKinds.Direct;
            replaceEffectId = string.Empty;
            diagnostic = string.Empty;
            NormalizedValue ownerValue;
            NormalizedValue sourceValue;
            if (!TryPlayer(args, "executingPlayer", out playerId) ||
                !TryStableOrDeferredSlot(args, out slotId) ||
                !TryGet(args, "ownerSubject", out ownerValue) ||
                !TryGet(args, "influenceSource", out sourceValue) ||
                !TrySubject(ownerValue, out owner) ||
                !TrySource(sourceValue, out source))
            {
                diagnostic = "PlaceInfluence 参数必须包含 executingPlayer、influenceSource、ownerSubject 和 targetSlotId。";
                return false;
            }

            causeKind = ReadString(args, "causeKind", InfluenceCauseKinds.Direct);
            replaceEffectId = ReadStableId(args, "replaceEffectId", "effect");
            if (!IsCauseKind(causeKind))
            {
                diagnostic = "causeKind 不是已登记的影响力操作来源。";
                return false;
            }
            return true;
        }

        private static bool TryStableOrDeferredSlot(NormalizedValue value, out string id)
        {
            id = string.Empty;
            NormalizedValue candidate;
            if (!TryGet(value, "targetSlotId", out candidate) &&
                !TryGet(value, "targetSlot", out candidate) &&
                !TryGet(value, "slot", out candidate))
            {
                // 缺少目标字段就是延迟选点模式；其他必需字段仍由调用方校验。
                return true;
            }

            if (candidate == null || candidate.Kind != NormalizedValueKind.StableReference ||
                candidate.ReferenceType != "slot")
            {
                return false;
            }

            id = candidate.ReferenceId ?? string.Empty;
            return true;
        }

        private static string ReadAnswer(NormalizedValue value)
        {
            if (value == null) return string.Empty;
            if (value.Kind == NormalizedValueKind.String ||
                value.Kind == NormalizedValueKind.StableReference)
            {
                return value.Kind == NormalizedValueKind.String
                    ? value.StringValue ?? string.Empty
                    : value.ReferenceId ?? string.Empty;
            }

            if (value.Kind == NormalizedValueKind.Array && value.Items != null && value.Items.Count == 1)
            {
                return ReadAnswer(value.Items[0]);
            }

            return string.Empty;
        }

        private static bool TryReadRemove(
            NormalizedValue args,
            out int playerId,
            out string influenceId,
            out string reasonId,
            out string causeKind,
            out string replaceEffectId,
            out List<string> candidateScope,
            out string diagnostic)
        {
            playerId = -1;
            influenceId = string.Empty;
            reasonId = "rule.unspecified";
            causeKind = InfluenceCauseKinds.Direct;
            replaceEffectId = string.Empty;
            candidateScope = new List<string>();
            diagnostic = string.Empty;
            if (!TryPlayer(args, "executingPlayer", out playerId))
            {
                diagnostic = "RemoveInfluence 参数必须包含 executingPlayer。";
                return false;
            }

            if (!TryStable(args, "targetInfluence", "influence", out influenceId))
            {
                NormalizedValue rawScope;
                if (!TryGet(args, "candidateScope", out rawScope) ||
                    rawScope == null || rawScope.Kind != NormalizedValueKind.Array ||
                    rawScope.Items == null || rawScope.Items.Count == 0)
                {
                    diagnostic = "RemoveInfluence 参数必须包含 targetInfluence 或非空 candidateScope。";
                    return false;
                }

                for (var i = 0; i < rawScope.Items.Count; i++)
                {
                    string candidateId;
                    if (!TryStableValue(rawScope.Items[i], "influence", out candidateId) ||
                        candidateScope.Contains(candidateId))
                    {
                        diagnostic = "RemoveInfluence 的 candidateScope 必须是唯一影响力引用数组。";
                        return false;
                    }
                    candidateScope.Add(candidateId);
                }
                influenceId = string.Empty;
            }

            reasonId = ReadString(args, "reasonId", "rule.unspecified");
            causeKind = ReadString(args, "causeKind", InfluenceCauseKinds.Direct);
            NormalizedValue replace;
            if (TryGet(args, "replaceEffectId", out replace) && replace != null && replace.Kind == NormalizedValueKind.StableReference && replace.ReferenceType == "effect")
            {
                replaceEffectId = replace.ReferenceId;
            }

            if (!IsCauseKind(causeKind))
            {
                diagnostic = "causeKind 不是已登记的影响力操作来源。";
                return false;
            }
            return true;
        }

        private static List<string> GetExistingInfluenceCandidates(
            GameState state,
            IReadOnlyList<string> candidateScope)
        {
            var result = new List<string>();
            if (state?.Map?.Influences == null) return result;
            if (candidateScope == null) candidateScope = state.Map.Influences.Where(item => item != null).Select(item => InfluenceIdentity.GetStableId(state, item)).ToList();
            for (var i = 0; i < candidateScope.Count; i++)
            {
                var influenceId = candidateScope[i];
                if (string.IsNullOrEmpty(influenceId) || result.Contains(influenceId)) continue;
                if (state.Map != null && state.Map.Influences != null &&
                    state.Map.Influences.Exists(candidate => candidate != null && InfluenceIdentity.GetStableId(state, candidate) == influenceId))
                {
                    result.Add(influenceId);
                }
            }
            result.Sort(StringComparer.Ordinal);
            return result;
        }

        private static bool TryReadMoves(
            NormalizedValue args,
            out int playerId,
            out List<MoveItem> moves,
            out string causeKind,
            out string diagnostic)
        {
            playerId = -1;
            moves = new List<MoveItem>();
            causeKind = InfluenceCauseKinds.Direct;
            diagnostic = string.Empty;
            if (!TryPlayer(args, "executingPlayer", out playerId))
            {
                diagnostic = "MoveInfluence 参数必须包含 executingPlayer。";
                return false;
            }

            NormalizedValue batch;
            if (TryGet(args, "moves", out batch))
            {
                if (batch.Kind != NormalizedValueKind.Array || batch.Items == null || batch.Items.Count == 0)
                {
                    diagnostic = "moves 必须是非空数组。";
                    return false;
                }

                for (var i = 0; i < batch.Items.Count; i++)
                {
                    string influenceId;
                    string slotId;
                    if (!TryStable(batch.Items[i], "targetInfluence", "influence", out influenceId) ||
                        !TryStableEither(batch.Items[i], "targetSlotId", "targetSlot", "slot", out slotId))
                    {
                        diagnostic = "moves 的每一项必须包含影响力实例 ID 和目标槽位。";
                        return false;
                    }

                    moves.Add(new MoveItem { InfluenceId = influenceId, TargetSlotId = slotId });
                }
            }
            else
            {
                string influenceId;
                string slotId;
                if (!TryStable(args, "targetInfluence", "influence", out influenceId) || !TryStableEither(args, "targetSlotId", "targetSlot", "slot", out slotId))
                {
                    diagnostic = "MoveInfluence 参数必须包含 targetInfluence 和 targetSlot，或 moves 数组。";
                    return false;
                }

                moves.Add(new MoveItem { InfluenceId = influenceId, TargetSlotId = slotId });
            }

            causeKind = ReadString(args, "causeKind", InfluenceCauseKinds.Direct);
            if (!IsCauseKind(causeKind))
            {
                diagnostic = "causeKind 不是已登记的影响力操作来源。";
                return false;
            }
            return true;
        }

        private static bool TryReadReplace(
            NormalizedValue args,
            out int playerId,
            out string targetInfluenceId,
            out InfluenceSourceReference source,
            out RuleSubjectReference owner,
            out string causeKind,
            out string diagnostic)
        {
            playerId = -1;
            targetInfluenceId = string.Empty;
            source = null;
            owner = null;
            causeKind = InfluenceCauseKinds.Replace;
            diagnostic = string.Empty;
            NormalizedValue sourceValue;
            NormalizedValue ownerValue;
            if (!TryPlayer(args, "executingPlayer", out playerId) ||
                !TryStable(args, "targetInfluence", "influence", out targetInfluenceId) ||
                !TryGet(args, "replacementSource", out sourceValue) ||
                !TryGet(args, "replacementOwner", out ownerValue) ||
                !TrySource(sourceValue, out source) ||
                !TrySubject(ownerValue, out owner) ||
                !string.Equals(ReadString(args, "placementFailurePolicy", ""), "keep_removal", StringComparison.Ordinal))
            {
                diagnostic = "ReplaceInfluence 参数必须使用 keep_removal 并包含目标、替换来源和替换所有者。";
                return false;
            }

            causeKind = ReadString(args, "causeKind", InfluenceCauseKinds.Replace);
            if (!IsCauseKind(causeKind))
            {
                diagnostic = "causeKind 不是已登记的影响力操作来源。";
                return false;
            }
            return true;
        }

        private static bool IsCauseKind(string causeKind)
        {
            return causeKind == InfluenceCauseKinds.Direct ||
                   causeKind == InfluenceCauseKinds.MoveCity ||
                   causeKind == InfluenceCauseKinds.PlaceRoad ||
                   causeKind == InfluenceCauseKinds.Replace ||
                   causeKind == InfluenceCauseKinds.OtherIntrinsicFlow;
        }

        // 只认可这个固定静态函数本身，替换或多播委托仍按普通回调撤销历史证明。
        private static readonly Func<EffectSpec,string> NativeReadOnlyPlacementValidator = ValidatePlace;
        internal static bool IsNativeReadOnlyPlacementValidator(Func<EffectSpec,string> validator) => validator == NativeReadOnlyPlacementValidator;
        private static string ValidatePlace(EffectSpec spec) { return ValidateKeys(spec, new[] { "targetLocationId", "itemTypeId", "subjectFilter", "excludedSubjectKeys", "causeKind", "executingPlayer", "influenceSource", "ownerSubject", "replaceEffectId", "targetSlot", "targetSlotId", "candidateScope" }, new[] { "executingPlayer", "influenceSource", "ownerSubject" }); }
        public static string ValidateRemoveSpec(EffectSpec spec) => ValidateRemove(spec);
        private static string ValidateRemove(EffectSpec spec)
        {
            if (InfluenceSelectionFlow.IsSelection(spec.EffectTypeId, spec.NormalizedArguments)) return InfluenceSelectionFlow.ValidateSpec(spec);
            string result = ValidateKeys(
                spec,
                new[] { "apiVersion", "targets", "requiredCount", "departureBatchId", "subjectFilter", "excludedSubjectKeys", "causeKind", "candidateScope", "destination", "executingPlayer", "reasonId", "replaceEffectId", "targetInfluence" },
                new[] { "executingPlayer" });
            if (!string.IsNullOrEmpty(result)) return result;
            var targets = ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "targets");
            if (targets != null)
            {
                if (ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "destination") != null || ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "causeKind") != null)
                    return "strict_remove_field_not_supported";
                if (ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "reasonId") != null && ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "reasonId").Kind != NormalizedValueKind.String)
                    return "strict_remove_reason_invalid";
                var version = ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "apiVersion");
                var count = ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "requiredCount");
                if (version?.Kind != NormalizedValueKind.Integer || version.IntegerValue != 2 || count?.Kind != NormalizedValueKind.Integer || count.IntegerValue < 1 || count.IntegerValue > 16 ||
                    targets.Kind != NormalizedValueKind.Array || targets.Items.Count > count.IntegerValue || targets.Items.Any(v => v.Kind != NormalizedValueKind.String && v.Kind != NormalizedValueKind.StableReference) ||
                    ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "targetInfluence") != null || ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "candidateScope") != null) return "strict_remove_arguments_invalid";
                return "";
            }
            if (ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "apiVersion") != null || ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "requiredCount") != null) return "strict_remove_arguments_invalid";
            NormalizedValue target;
            NormalizedValue scope;
            if (!TryGet(spec.NormalizedArguments, "targetInfluence", out target) &&
                (!TryGet(spec.NormalizedArguments, "candidateScope", out scope) ||
                 scope == null || scope.Kind != NormalizedValueKind.Array || scope.Items == null || scope.Items.Count == 0))
            {
                return "RemoveInfluence 必须提供 targetInfluence 或 candidateScope。";
            }
            return string.Empty;
        }
        private static string ValidateMove(EffectSpec spec) { if (InfluenceSelectionFlow.IsSelection(spec.EffectTypeId, spec.NormalizedArguments)) return InfluenceSelectionFlow.ValidateSpec(spec); return ValidateKeys(spec, new[] { "subjectFilter", "excludedSubjectKeys", "causeKind", "executingPlayer", "moves", "targetInfluence", "targetSlot", "targetSlotId" }, new[] { "executingPlayer" }); }
        private static string ValidateReplace(EffectSpec spec) { if (InfluenceSelectionFlow.IsSelection(spec.EffectTypeId, spec.NormalizedArguments)) return InfluenceSelectionFlow.ValidateSpec(spec); return ValidateKeys(spec, new[] { "itemTypeId", "subjectFilter", "excludedSubjectKeys", "causeKind", "executingPlayer", "placementFailurePolicy", "replacementOwner", "replacementSource", "targetInfluence" }, new[] { "executingPlayer", "targetInfluence", "replacementOwner", "replacementSource", "placementFailurePolicy" }); }

        private static string ValidateKeys(EffectSpec spec, IList<string> allowed, IList<string> required)
        {
            if (spec == null || spec.NormalizedArguments == null || spec.NormalizedArguments.Kind != NormalizedValueKind.Object) return "影响力 Effect 参数必须是对象。";
            if (spec.NormalizedArguments.Properties == null) return "影响力 Effect 参数字段无效。";
            for (var i = 0; i < spec.NormalizedArguments.Properties.Count; i++)
            {
                NormalizedValueEntry entry = spec.NormalizedArguments.Properties[i];
                if (entry == null || !allowed.Contains(entry.Name)) return "影响力 Effect 参数包含未登记字段。";
            }
            for (var i = 0; i < required.Count; i++)
            {
                NormalizedValue ignored;
                if (!TryGet(spec.NormalizedArguments, required[i], out ignored)) return "影响力 Effect 缺少必需字段：" + required[i] + "。";
            }
            if (TryGet(spec.NormalizedArguments, "subjectFilter", out var filter) && (filter.Kind != NormalizedValueKind.String || !new[] { "self", "player", "opponent", "any" }.Contains(filter.StringValue))) return "subject_filter_rejected";
            if (TryGet(spec.NormalizedArguments, "causeKind", out var cause) && (cause.Kind != NormalizedValueKind.String || !IsCauseKind(cause.StringValue))) return "cause_kind_rejected";
            if (TryGet(spec.NormalizedArguments, "excludedSubjectKeys", out var excluded) && (excluded.Kind != NormalizedValueKind.Array || excluded.Items.Any(value => value.Kind != NormalizedValueKind.String || !value.StringValue.StartsWith("player:", StringComparison.Ordinal) && value.StringValue != "company:stonehoove_security"))) return "excluded_subject_keys_rejected";
            return string.Empty;
        }

        private static bool TryPlayer(NormalizedValue value, string name, out int playerId)
        {
            playerId = -1;
            NormalizedValue player;
            if (!TryGet(value, name, out player) || player == null) return false;
            if (player.Kind == NormalizedValueKind.Integer)
            {
                playerId = (int)player.IntegerValue;
                return player.IntegerValue >= 0;
            }
            if (player.Kind == NormalizedValueKind.StableReference && player.ReferenceType == "player")
            {
                var referenceId = player.ReferenceId ?? string.Empty;
                if (referenceId.StartsWith("p", StringComparison.OrdinalIgnoreCase)) referenceId = referenceId.Substring(1);
                return int.TryParse(referenceId, NumberStyles.Integer, CultureInfo.InvariantCulture, out playerId) && playerId >= 0;
            }
            return false;
        }

        private static bool TryStable(NormalizedValue value, string name, string referenceType, out string id)
        {
            id = string.Empty;
            NormalizedValue candidate;
            return TryGet(value, name, out candidate) && TryStableValue(candidate, referenceType, out id);
        }

        private static bool TryStableValue(NormalizedValue candidate, string referenceType, out string id)
        {
            id = string.Empty;
            if (candidate == null || candidate.Kind != NormalizedValueKind.StableReference ||
                candidate.ReferenceType != referenceType || string.IsNullOrEmpty(candidate.ReferenceId))
            {
                return false;
            }

            id = candidate.ReferenceId;
            return true;
        }

        private static bool TryStableEither(
            NormalizedValue value,
            string primaryName,
            string fallbackName,
            string referenceType,
            out string id)
        {
            if (TryStable(value, primaryName, referenceType, out id)) return true;
            return TryStable(value, fallbackName, referenceType, out id);
        }

        private static bool TrySubject(NormalizedValue value, out RuleSubjectReference subject)
        {
            subject = null;
            string subjectType = ReadString(value, "subjectType", "");
            string instanceId = ReadString(value, "instanceId", "");
            string definitionId = ReadString(value, "definitionId", "");
            long playerId = ReadInteger(value, "playerId", -1);
            if (string.IsNullOrEmpty(subjectType)) return false;
            subject = new RuleSubjectReference { SubjectType = subjectType, InstanceId = instanceId, DefinitionId = definitionId, PlayerId = (int)playerId };
            return true;
        }

        private static bool TrySource(NormalizedValue value, out InfluenceSourceReference source)
        {
            source = null;
            if (value == null || value.Kind != NormalizedValueKind.Object) return false;
            string kind = ReadString(value, "kind", "");
            string sourceId = ReadString(value, "sourceId", "");
            NormalizedValue subjectValue;
            RuleSubjectReference subject = null;
            if (TryGet(value, "subject", out subjectValue) && !TrySubject(subjectValue, out subject)) return false;
            if (string.IsNullOrEmpty(kind)) return false;
            source = new InfluenceSourceReference { Kind = kind, SourceId = sourceId, Subject = subject ?? new RuleSubjectReference() };
            return true;
        }

        private static string ReadString(NormalizedValue value, string name, string fallback)
        {
            NormalizedValue candidate;
            return TryGet(value, name, out candidate) && candidate != null && candidate.Kind == NormalizedValueKind.String ? candidate.StringValue : fallback;
        }

        private static long ReadInteger(NormalizedValue value, string name, long fallback)
        {
            NormalizedValue candidate;
            return TryGet(value, name, out candidate) && candidate != null && candidate.Kind == NormalizedValueKind.Integer ? candidate.IntegerValue : fallback;
        }

        private static string ReadStableId(NormalizedValue value, string name, string type)
        {
            string result;
            return TryStable(value, name, type, out result) ? result : string.Empty;
        }

        private static bool TryGet(NormalizedValue value, string name, out NormalizedValue result)
        {
            if (value != null && value.Kind == NormalizedValueKind.Object && value.Properties != null)
            {
                for (var i = 0; i < value.Properties.Count; i++)
                {
                    NormalizedValueEntry entry = value.Properties[i];
                    if (entry != null && entry.Name == name)
                    {
                        result = entry.Value;
                        return true;
                    }
                }
            }
            result = null;
            return false;
        }
    }

    public static class InfluenceEffectRunner
    {
        public static EffectNodeRuntimeState Run(
            GameState state,
            InfluenceService influenceService,
            EffectSpec spec,
            out EffectRunReport report)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (influenceService == null) throw new ArgumentNullException(nameof(influenceService));
            if (spec == null) throw new ArgumentNullException(nameof(spec));

            var registry = new EffectRegistry();
            InfluenceEffectExecutor.Register(registry, influenceService);
            var executor = new EffectTreeExecutor(state, registry);
            string effectId = executor.CreateRoot(spec, sourceId: spec.SourceId);
            report = executor.RunUntilQuiescent();
            return executor.GetNode(effectId);
        }
    }
}
