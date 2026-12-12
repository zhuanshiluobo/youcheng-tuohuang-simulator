using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.Domain.Effects;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Domain.Enterprises
{
    public static class EnterpriseSpecialSelectionExecutor
    {
        public const string UpgradeThenActivateTypeId = "effect.enterprise.upgrade_then_activate";
        public const string ActivateAllTypeId = "effect.enterprise.activate_all_specials";
        public static void Register(EffectRegistry registry)
        {
            foreach (string typeId in new[] { LuaDomainEffectTypeIds.ActivateEnterpriseSpecial, UpgradeThenActivateTypeId, ActivateAllTypeId })
                if (!registry.TryGet(typeId, out _)) registry.Register(new EffectRegistration(typeId, Execute, EffectExecutorKind.IntrinsicFlow) { ExecutionDoesNotRetainState = true });
        }
        public static EffectSpec ActivateSpec(int playerId, int unlockedByPlayerId, string enterpriseItemId, string specialId) => EffectSpec.Create(LuaDomainEffectTypeIds.ActivateEnterpriseSpecial,
            Object("apiVersion", NormalizedValue.CreateInteger(1), "player", NormalizedValue.CreateString(playerId.ToString(CultureInfo.InvariantCulture)),
                "unlockedByPlayer", NormalizedValue.CreateString(unlockedByPlayerId.ToString(CultureInfo.InvariantCulture)), "enterpriseItemIds", Strings(new[] { enterpriseItemId }), "specialId", NormalizedValue.CreateString(specialId)), playerId);

        private static EffectStepResult Execute(EffectExecutionContext context)
        {
            var invalid = EnterpriseEffectExecutor.CheckArguments(context); if (invalid != null) return invalid;
            var node = context.Node; bool upgrade = node.EffectTypeId == UpgradeThenActivateTypeId, all = node.EffectTypeId == ActivateAllTypeId;
            int actorPlayerId = EnterpriseEffectExecutor.SpecialActorPlayer(node);
            if (context.State.FindPlayer(actorPlayerId) == null) return EffectStepResult.Failed("invalid_player");
            int unlockedByPlayerId = upgrade ? actorPlayerId : int.Parse(Text(node.NormalizedArguments, "unlockedByPlayer"), CultureInfo.InvariantCulture);
            if (context.State.FindPlayer(unlockedByPlayerId) == null) throw new InvalidOperationException("invalid_unlocking_player");
            var query = new EnterpriseStateQuery(context.Registry.EnterpriseDefinitions);
            if (node.FlowStage.Length == 0)
            {
                Freeze(context, query, unlockedByPlayerId, upgrade ? Number(node.NormalizedArguments, "levels") : 0);
                if (node.FrozenEnterpriseSpecials.Count == 0)
                    return Text(node.NormalizedArguments, "specialId").Length > 0 && context.Registry.OperationCandidates.Has(OperationCandidateQuery.Special)
                        ? EffectStepResult.Failed("enterprise_special_not_unlocked") : Finish(node, false, "no_candidates");
                if (all)
                {
                    var groups = node.FrozenEnterpriseSpecials.Select(value => value.Candidate.EnterpriseItemId).Distinct().ToList();
                    if (groups.Count > 1) return Request(context, "choose_group", "enterprise.special.group", groups, 1);
                    SelectGroup(node, groups[0]);
                    return RequestOrder(context);
                }
                string specialId = Text(node.NormalizedArguments, "specialId");
                if (specialId.Length > 0)
                {
                    var selected = node.FrozenEnterpriseSpecials.SingleOrDefault(value => value.Candidate.SpecialId == specialId);
                    if (selected == null) return EffectStepResult.Failed("enterprise_special_not_unlocked");
                    return Select(context, selected, upgrade);
                }
                return Request(context, "choose_special", "enterprise.special", node.FrozenEnterpriseSpecials.Select(value => value.Candidate.CandidateId), 1);
            }
            if (node.FlowStage == "choose_special")
            {
                string answer = Answer(context);
                var selected = node.FrozenEnterpriseSpecials.SingleOrDefault(value => value.Candidate.CandidateId == answer);
                if (selected == null) throw new InvalidOperationException("enterprise_special_answer_invalid");
                if (!StillLegal(context, query, selected, upgrade ? Number(node.NormalizedArguments, "levels") : 0, false))
                {
                    Freeze(context, query, unlockedByPlayerId, upgrade ? Number(node.NormalizedArguments, "levels") : 0);
                    if (node.FrozenEnterpriseSpecials.Count == 0) return Finish(node, false, "no_candidates");
                    return Request(context, "choose_special", "enterprise.special", node.FrozenEnterpriseSpecials.Select(value => value.Candidate.CandidateId), 1);
                }
                return Select(context, selected, upgrade);
            }
            if (node.FlowStage == "choose_group")
            {
                string selectedEnterpriseItemId = Answer(context);
                if (!node.FrozenEnterpriseSpecials.Any(value => value.Candidate.EnterpriseItemId == selectedEnterpriseItemId)) throw new InvalidOperationException("enterprise_special_group_invalid");
                node.FrozenEnterpriseSpecials = RemainingFrozen(context, query, unlockedByPlayerId);
                if (node.FrozenEnterpriseSpecials.Count == 0) return Finish(node, false, "no_candidates");
                var groups = node.FrozenEnterpriseSpecials.Select(value => value.Candidate.EnterpriseItemId).Distinct().ToList();
                if (!groups.Contains(selectedEnterpriseItemId))
                    return Request(context, "choose_group", "enterprise.special.group", groups, 1);
                SelectGroup(node, selectedEnterpriseItemId); return RequestOrder(context);
            }
            if (node.FlowStage == "choose_order")
            {
                var answer = context.GetLatestInteractionAnswer();
                var values = answer?.Kind == NormalizedValueKind.Array ? answer.Items : new List<NormalizedValue> { answer };
                var order = values.Select(value => value?.Kind == NormalizedValueKind.StableReference ? value.ReferenceId : value?.StringValue ?? "").ToList();
                if (order.Count != node.FrozenEnterpriseSpecials.Count || order.Distinct().Count() != order.Count || order.Any(id => !node.FrozenEnterpriseSpecials.Any(value => value.Candidate.CandidateId == id)))
                    throw new InvalidOperationException("enterprise_special_order_invalid");
                var allowed = RemainingFrozen(context, query, unlockedByPlayerId);
                if (allowed.Count < node.FrozenEnterpriseSpecials.Count)
                {
                    node.FrozenEnterpriseSpecials = allowed;
                    Set(node, "frozenSpecialIds", Strings(allowed.Select(value => value.Candidate.SpecialId)));
                    return allowed.Count == 0 ? Finish(node, false, "no_candidates") : RequestOrder(context);
                }
                node.FrozenEnterpriseSpecials = order.Select(id => node.FrozenEnterpriseSpecials.Single(value => value.Candidate.CandidateId == id)).ToList();
                Set(node, "frozenSpecialIds", Strings(node.FrozenEnterpriseSpecials.Select(value => value.Candidate.SpecialId)));
                return EffectStepResult.Continue("resolve_frozen");
            }
            if (node.FlowStage == "resolve_frozen")
            {
                int nextIndex = Number(node.ContinuationData, "nextIndex", -1);
                if (nextIndex < 0 || nextIndex > node.FrozenEnterpriseSpecials.Count || node.ChildEffectIds.Count != nextIndex) throw new InvalidOperationException("enterprise_frozen_state_invalid");
                if (nextIndex == node.FrozenEnterpriseSpecials.Count) return Finish(node, context.ChildNodes.Any(child => Flag(child.NormalizedResult, "changed")));
                var selected = node.FrozenEnterpriseSpecials[nextIndex];
                if (!StillLegal(context, query, selected, 0, true)) return EffectStepResult.Failed("enterprise_special_no_longer_legal");
                // 借用范围属于快照的玩家；基础子式的 player 仍是发动者。
                var spec = ActivateSpec(node.PlayerId, selected.UnlockedByPlayerId, selected.Candidate.EnterpriseItemId, selected.Candidate.SpecialId);
                spec.StableKey = node.EffectId + ":frozen:" + nextIndex;
                Set(node, "nextIndex", NormalizedValue.CreateInteger(nextIndex + 1));
                return EffectStepResult.Continue("resolve_frozen").AddChild(spec);
            }
            if (node.FlowStage == "upgrade")
            {
                if (context.ChildNodes.Count != 1 || context.ChildNodes[0].Status != EffectNodeStatus.Completed) return EffectStepResult.Failed("enterprise_upgrade_failed");
                var selected = RequireSelection(node);
                if (!StillLegal(context, query, selected, 0, false)) return EffectStepResult.Failed("enterprise_special_no_longer_legal");
                return Activate(context, selected);
            }
            if (node.FlowStage == "activate")
            {
                var selected = RequireSelection(node);
                var failed = context.ChildNodes.FirstOrDefault(child => child.Status == EffectNodeStatus.Failed);
                var completed = Finish(node, failed == null, failed?.FailureReason ?? "");
                if (failed != null) completed = EffectStepResult.Failed(failed.FailureReason, completed.NormalizedResult).WithFlowStage("finished");
                return completed.AddEvent(new EffectEventRequest { EventId = StableIdFactory.Create("event", node.EffectId, "special_completed"),
                    EventType = "EnterpriseSpecialEffectCompleted", SourceEffectId = node.EffectId, PlayerId = actorPlayerId, TargetEntityId = selected.Candidate.EnterpriseItemId,
                    Payload = SelectionPayload(selected, actorPlayerId) });
            }
            if (node.FlowStage == "finished") return EffectStepResult.Completed(node.NormalizedResult);
            throw new InvalidOperationException("enterprise_special_stage_invalid");
        }
        private static FrozenEnterpriseSpecial RequireSelection(EffectNodeRuntimeState node)
        {
            if (node.FrozenEnterpriseSpecials.Count != 1 || Text(node.ContinuationData, "selectedEnterpriseItemId") != node.FrozenEnterpriseSpecials[0].Candidate.EnterpriseItemId ||
                Text(node.ContinuationData, "selectedSpecialId") != node.FrozenEnterpriseSpecials[0].Candidate.SpecialId) throw new InvalidOperationException("enterprise_selection_state_invalid");
            return node.FrozenEnterpriseSpecials[0];
        }
        private static void Freeze(EffectExecutionContext context, EnterpriseStateQuery query, int unlockedByPlayerId, int levelDelta)
        {
            context.Node.FrozenEnterpriseSpecials = ReadCandidates(context, query, unlockedByPlayerId, levelDelta);
        }

        private static List<FrozenEnterpriseSpecial> ReadCandidates(EffectExecutionContext context, EnterpriseStateQuery query, int unlockedByPlayerId, int levelDelta)
        {
            var args = context.Node.NormalizedArguments;
            int actorPlayerId = EnterpriseEffectExecutor.SpecialActorPlayer(context.Node);
            var requested = Value(args, "enterpriseItemIds")?.Items.Select(value => value.StringValue).ToList();
            int minLv = Number(args, "minLevel", 1), maxLv = Number(args, "maxLevel", 5);
            var candidates = query.GetSpecialCandidates(context.State, actorPlayerId, unlockedByPlayerId,
                Value(args, "candidateIds") == null ? levelDelta : 5, requested)
                .Where(candidate => { var definition = query.RequireDefinition(context.State, candidate.EnterpriseItemId); int level = definition.Levels.Single(entry => entry.AbilityId == candidate.SpecialId).Level;
                    return level >= minLv && level <= maxLv && IsInCandidateScope(args, candidate.CandidateId); });
            var options = candidates.Select(candidate => new FrozenEnterpriseSpecial { Candidate = candidate, UnlockedByPlayerId = unlockedByPlayerId,
                EnterpriseDefinitionId = context.State.ItemZones.Items.Single(item => item.ItemId == candidate.EnterpriseItemId).DefinitionId }).ToList();
            // 已有 all 父节点的基础子式沿冻结范围，不用中途下降或上升重新判定解锁。
            var parent = context.State.EffectRuntime.EffectNodes.Find(value => value.EffectId == context.Node.ParentEffectId);
            if (parent?.EffectTypeId == ActivateAllTypeId)
            {
                var frozen = parent.FrozenEnterpriseSpecials.Single(value => value.Candidate.EnterpriseItemId == requested.Single() && value.Candidate.SpecialId == Text(args, "specialId"));
                var group = new EffectExecutionContext(context.State, parent, context.Registry);
                return RemainingFrozen(group, query, unlockedByPlayerId).Where(value => value.Candidate.CandidateId == frozen.Candidate.CandidateId)
                    .Select(value => GameStateCloneService.DeepClone(value)).ToList();
            }
            List<string> allowedUpgradeEnterprises = null;
            if (context.Node.EffectTypeId == UpgradeThenActivateTypeId && context.Registry.OperationCandidates.Has(OperationCandidateQuery.Upgrade))
            {
                allowedUpgradeEnterprises = context.Registry.OperationCandidates.Apply(context, OperationCandidateQuery.Upgrade,
                    query.GetEnterpriseItemIds(context.State, requested));
                options.RemoveAll(value => !allowedUpgradeEnterprises.Contains(value.Candidate.EnterpriseItemId));
            }
            if (context.Node.EffectTypeId == ActivateAllTypeId && context.Registry.OperationCandidates.Has(OperationCandidateQuery.Special))
            {
                // 已冻结的解锁资格会跨越组内其他特效引起的降级，仍属于策略的合法池。
                var liveIds = new HashSet<string>(options.Select(value => value.Candidate.CandidateId), StringComparer.Ordinal);
                options.AddRange(context.Node.FrozenEnterpriseSpecials.Where(value => liveIds.Add(value.Candidate.CandidateId)));
            }
            return FilterSpecials(context, query, options, unlockedByPlayerId, actorPlayerId, requested, minLv, maxLv, allowedUpgradeEnterprises);
        }

        private static List<FrozenEnterpriseSpecial> RemainingFrozen(EffectExecutionContext context, EnterpriseStateQuery query, int unlockedByPlayerId)
        {
            var frozen = context.Node.FrozenEnterpriseSpecials;
            if (!context.Registry.OperationCandidates.Has(OperationCandidateQuery.Special)) return frozen;
            var allowed = new HashSet<string>(ReadCandidates(context, query, unlockedByPlayerId, 0).Select(value => value.Candidate.CandidateId));
            return frozen.Where(value => allowed.Contains(value.Candidate.CandidateId)).ToList();
        }

        private static List<FrozenEnterpriseSpecial> FilterSpecials(EffectExecutionContext context, EnterpriseStateQuery query,
            List<FrozenEnterpriseSpecial> options, int unlockedByPlayerId, int actorPlayerId, IReadOnlyList<string> requested,
            int minLv, int maxLv, List<string> allowedUpgradeEnterprises)
        {
            if (!context.Registry.OperationCandidates.Has(OperationCandidateQuery.Special)) return options;
            var universe = new List<FrozenEnterpriseSpecial>(options);
            var existingIds = new HashSet<string>(options.Select(v => v.Candidate.CandidateId), StringComparer.Ordinal);
            if (Value(context.Node.NormalizedArguments, "candidateIds") == null)
            {
                foreach (string enterpriseItemId in query.GetEnterpriseItemIds(context.State, requested))
                {
                    if (allowedUpgradeEnterprises != null && !allowedUpgradeEnterprises.Contains(enterpriseItemId)) continue;
                    var item = context.State.ItemZones.Items.Single(value => value.ItemId == enterpriseItemId);
                    var definition = query.RequireDefinition(context.State, enterpriseItemId);
                    int rawLevel = query.GetLevel(context.State, unlockedByPlayerId, enterpriseItemId);
                    int displayCurrent = rawLevel == EnterpriseStateQuery.MissingCooperationLevel ? 0 : rawLevel;
                    foreach (var lv in definition.Levels.Where(l => l.Kind == "special" && l.Level >= minLv && l.Level <= maxLv).OrderBy(l => l.Level))
                    {
                        string cid = StableIdFactory.Create("candidate", enterpriseItemId, lv.AbilityId);
                        if (existingIds.Add(cid))
                        {
                            universe.Add(new FrozenEnterpriseSpecial
                            {
                                Candidate = new EnterpriseSpecialCandidate
                                {
                                    CandidateId = cid,
                                    EnterpriseItemId = enterpriseItemId,
                                    SpecialId = lv.AbilityId,
                                    CurrentLevel = displayCurrent,
                                    EffectiveLevelCeiling = 5,
                                    DisplayNameKey = lv.AbilityId
                                },
                                UnlockedByPlayerId = unlockedByPlayerId,
                                EnterpriseDefinitionId = item.DefinitionId
                            });
                        }
                    }
                }
            }
            if (universe.Count == 0) return options;
            var facts = universe.Select(value =>
            {
                var def = query.RequireDefinition(context.State, value.Candidate.EnterpriseItemId);
                int reqLv = def.Levels.FirstOrDefault(l => l.Kind == "special" && l.AbilityId == value.Candidate.SpecialId)?.Level ?? 1;
                return Object("candidateId", NormalizedValue.CreateString(value.Candidate.CandidateId),
                    "enterpriseItemId", NormalizedValue.CreateString(value.Candidate.EnterpriseItemId),
                    "specialId", NormalizedValue.CreateString(value.Candidate.SpecialId),
                    "level", NormalizedValue.CreateInteger(reqLv));
            }).ToList();
            var allowed = context.Registry.OperationCandidates.Apply(context, OperationCandidateQuery.Special,
                universe.Select(value => value.Candidate.CandidateId), targetPlayerId: unlockedByPlayerId, specialOptions: facts,
                defaultCandidates: options.Select(value => value.Candidate.CandidateId), executingPlayerOverride: actorPlayerId);
            return universe.Where(value => allowed.Contains(value.Candidate.CandidateId)).ToList();
        }
        private static bool StillLegal(EffectExecutionContext context, EnterpriseStateQuery query, FrozenEnterpriseSpecial selected, int levelDelta, bool frozenRange)
        {
            if (!IsInCandidateScope(context.Node.NormalizedArguments, selected.Candidate.CandidateId)) return false;
            var item = context.State.ItemZones.Items.SingleOrDefault(value => value.ItemId == selected.Candidate.EnterpriseItemId);
            if (item?.DefinitionId != selected.EnterpriseDefinitionId || !query.GetEnterpriseItemIds(context.State).Contains(item.ItemId)) return false;
            var definition = query.RequireDefinition(context.State, item.ItemId);
            var special = definition.Levels.SingleOrDefault(level => level.Kind == "special" && level.AbilityId == selected.Candidate.SpecialId);
            if (special == null || special.Level > selected.Candidate.EffectiveLevelCeiling) return false;
            if (context.Registry.OperationCandidates.Has(OperationCandidateQuery.Special) ||
                levelDelta > 0 && context.Registry.OperationCandidates.Has(OperationCandidateQuery.Upgrade))
            {
                var eligible = ReadCandidates(context, query, selected.UnlockedByPlayerId, levelDelta);
                if (!eligible.Any(value => value.Candidate.CandidateId == selected.Candidate.CandidateId)) return false;
            }
            return frozenRange || Value(context.Node.NormalizedArguments, "candidateIds") != null ||
                context.Registry.OperationCandidates.Has(OperationCandidateQuery.Special) ||
                query.GetSpecialCandidates(context.State, EnterpriseEffectExecutor.SpecialActorPlayer(context.Node), selected.UnlockedByPlayerId, levelDelta, new[] { item.ItemId }).Any(candidate => candidate.CandidateId == selected.Candidate.CandidateId);
        }
        internal static bool IsInCandidateScope(NormalizedValue args, string candidateId) => Value(args, "candidateIds") == null ||
            Value(args, "candidateIds").Items.Any(value => value.StringValue == candidateId);

        // 沿Host既有企业交互恢复入口复核来源传入的候选集合；缺省调用沿原合同。
        public static bool TryValidateCandidateScopes(GameState state, out string reason)
        {
            reason = "enterprise_special_candidate_scope_restore_invalid";
            foreach (var node in state.EffectRuntime.EffectNodes.Where(value => value.EffectTypeId == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial &&
                Value(value.NormalizedArguments, "candidateIds") != null))
            {
                var args = node.NormalizedArguments;
                if (EnterpriseEffectExecutor.ValidateArguments(node.EffectTypeId, args).Length > 0 ||
                    EnterpriseEffectExecutor.MissingFields(node.EffectTypeId, args).Count > 0 ||
                    node.FrozenEnterpriseSpecials.Any(value => value?.Candidate == null || !IsInCandidateScope(args, value.Candidate.CandidateId))) return false;
                foreach (var selected in new[] { node.ContinuationData, node.NormalizedResult })
                    if (Text(selected, "selectedSpecialId").Length > 0 && !IsInCandidateScope(args, StableIdFactory.Create("candidate",
                        Text(selected, "selectedEnterpriseItemId"), Text(selected, "selectedSpecialId")))) return false;
                foreach (var request in state.EffectRuntime.InteractionRequests.Where(value => value.OwnerEffectId == node.EffectId && value.InteractionTypeId == "enterprise.special"))
                {
                    var enterprises = Value(request.PromptParameters, "candidateEnterpriseItemIds");
                    var specials = Value(request.PromptParameters, "candidateSpecialIds");
                    if (enterprises?.Kind != NormalizedValueKind.Array || specials?.Kind != NormalizedValueKind.Array ||
                        enterprises.Items.Count != request.CandidateIds.Count || specials.Items.Count != request.CandidateIds.Count) return false;
                    for (int index = 0; index < request.CandidateIds.Count; index++)
                        if (enterprises.Items[index].Kind != NormalizedValueKind.String || specials.Items[index].Kind != NormalizedValueKind.String ||
                            !IsInCandidateScope(args, request.CandidateIds[index]) || request.CandidateIds[index] != StableIdFactory.Create("candidate",
                                enterprises.Items[index].StringValue, specials.Items[index].StringValue)) return false;
                }
            }
            reason = string.Empty; return true;
        }
        private static EffectStepResult Select(EffectExecutionContext context, FrozenEnterpriseSpecial selected, bool upgrade)
        {
            var node = context.Node; node.FrozenEnterpriseSpecials = new List<FrozenEnterpriseSpecial> { selected };
            string selectedEnterpriseItemId = selected.Candidate.EnterpriseItemId, selectedSpecialId = selected.Candidate.SpecialId;
            Set(node, "selectedEnterpriseItemId", NormalizedValue.CreateString(selectedEnterpriseItemId)); Set(node, "selectedSpecialId", NormalizedValue.CreateString(selectedSpecialId));
            Set(node, "candidateLevelCeiling", NormalizedValue.CreateInteger(selected.Candidate.EffectiveLevelCeiling));
            if (upgrade) return EffectStepResult.Continue("upgrade").AddChild(EnterpriseEffectExecutor.UpgradeSpec(node.PlayerId, selectedEnterpriseItemId, Number(node.NormalizedArguments, "levels")));
            var parent = context.State.EffectRuntime.EffectNodes.Find(value => value.EffectId == node.ParentEffectId);
            if (!StillLegal(context, new EnterpriseStateQuery(context.Registry.EnterpriseDefinitions), selected, 0, parent?.EffectTypeId == ActivateAllTypeId)) return EffectStepResult.Failed("enterprise_special_no_longer_legal");
            return Activate(context, selected);
        }
        private static EffectStepResult Activate(EffectExecutionContext context, FrozenEnterpriseSpecial selected)
        {
            int actorPlayerId = EnterpriseEffectExecutor.SpecialActorPlayer(context.Node);
            return EffectStepResult.Continue("activate").AddEvent(new EffectEventRequest
            {
                EventId = StableIdFactory.Create("event", context.Node.EffectId, "special_activated"), EventType = "EnterpriseSpecialEffectActivated", SourceEffectId = context.Node.EffectId,
                TargetEntityId = selected.Candidate.EnterpriseItemId, PlayerId = actorPlayerId, Payload = SelectionPayload(selected, actorPlayerId)
            });
        }
        private static NormalizedValue SelectionPayload(FrozenEnterpriseSpecial selected, int playerId) => Object("enterpriseItemId", NormalizedValue.CreateString(selected.Candidate.EnterpriseItemId),
            "specialId", NormalizedValue.CreateString(selected.Candidate.SpecialId), "abilityId", NormalizedValue.CreateString(selected.Candidate.SpecialId), "unlockedByPlayerId", NormalizedValue.CreateInteger(selected.UnlockedByPlayerId),
            "executingPlayerId", NormalizedValue.CreateInteger(playerId), "beneficiaryPlayerId", NormalizedValue.CreateInteger(playerId));
        private static void SelectGroup(EffectNodeRuntimeState node, string selectedEnterpriseItemId)
        {
            node.FrozenEnterpriseSpecials = node.FrozenEnterpriseSpecials.Where(value => value.Candidate.EnterpriseItemId == selectedEnterpriseItemId).ToList();
            Set(node, "selectedEnterpriseItemId", NormalizedValue.CreateString(selectedEnterpriseItemId)); Set(node, "nextIndex", NormalizedValue.CreateInteger(0));
            Set(node, "frozenSpecialIds", Strings(node.FrozenEnterpriseSpecials.Select(value => value.Candidate.SpecialId)));
        }
        private static EffectStepResult RequestOrder(EffectExecutionContext context)
        {
            if (context.Node.FrozenEnterpriseSpecials.Count == 1) return EffectStepResult.Continue("resolve_frozen");
            return Request(context, "choose_order", "enterprise.special.order", context.Node.FrozenEnterpriseSpecials.Select(value => value.Candidate.CandidateId), context.Node.FrozenEnterpriseSpecials.Count);
        }
        private static EffectStepResult Request(EffectExecutionContext context, string stage, string kind, IEnumerable<string> ids, int count)
        {
            int actorPlayerId = EnterpriseEffectExecutor.SpecialActorPlayer(context.Node);
            var interaction = PrepareInteraction(context, new EffectInteractionSpec { InteractionTypeId = kind, AnsweringPlayerId = actorPlayerId, Visibility = "owner", PromptKey = kind + ".choose",
                AnswerSchema = "candidate_id", MinSelections = count, MaxSelections = count }.WithCandidates(ids));
            var snapshots = interaction.CandidateIds.Select(id => context.Node.FrozenEnterpriseSpecials.First(value => kind == "enterprise.special.group" ? value.Candidate.EnterpriseItemId == id : value.Candidate.CandidateId == id)).ToList();
            interaction.PromptParameters = Object("candidateEnterpriseItemIds", Strings(snapshots.Select(value => value.Candidate.EnterpriseItemId)), "candidateSpecialIds", Strings(snapshots.Select(value => value.Candidate.SpecialId)),
                "candidateLevelCeilings", NormalizedValue.CreateArray(snapshots.Select(value => NormalizedValue.CreateInteger(value.Candidate.EffectiveLevelCeiling)).ToList()),
                "candidateCurrentLevels", NormalizedValue.CreateArray(snapshots.Select(value => NormalizedValue.CreateInteger(value.Candidate.CurrentLevel)).ToList()),
                "candidateDisplayNameKeys", Strings(snapshots.Select(value => value.Candidate.DisplayNameKey)));
            return EffectStepResult.Continue(stage).AddInteraction(interaction);
        }
        private static EffectStepResult Finish(EffectNodeRuntimeState node, bool changed, string reason = "")
        {
            var result = Object("changed", NormalizedValue.CreateBoolean(changed), "selectedEnterpriseItemId", NormalizedValue.CreateString(Text(node.ContinuationData, "selectedEnterpriseItemId")),
                "selectedSpecialId", NormalizedValue.CreateString(Text(node.ContinuationData, "selectedSpecialId")));
            if (reason.Length > 0) result.Properties.Add(new NormalizedValueEntry { Name = "reasonCode", Value = NormalizedValue.CreateString(reason) });
            result.Properties.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
            return EffectStepResult.Completed(result).WithFlowStage("finished");
        }
    }
}
