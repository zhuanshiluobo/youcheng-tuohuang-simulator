using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Items;
using YC.Domain.Rules;

namespace YC.Domain.State
{
    [Serializable]
    public sealed class RuntimeCompactionWatermark
    {
        public int ProtocolVersion = 1;
        public int CompactedThroughRound;
        public int CompactedJournalSequence;
        public int CompactedJournalRevision;
        public string CompactedJournalCommitId = string.Empty;
    }

    /// <summary>
    /// 回合切换安全边界的确定性历史裁剪服务。
    /// 仅在已完结回合且无在途响应/离场/角色使用/终局会话时执行，保留当前回合及所有跨回合恢复引用根集。
    /// </summary>
    public static class EffectRuntimeCompactionService
    {
        internal static bool CompactCompletedRounds(GameState state, int completedThroughRound)
        {
            var runtime = state?.EffectRuntime;
            if (state == null || runtime == null || completedThroughRound <= 0) return false;
            if (runtime.Status != EffectRuntimeStatus.Active || state.FinalScoring?.Session != null) return false;
            if (runtime.DeferredResponses.Any(r => r != null && (r.Status == DeferredResponseStatus.Pending || r.Status == DeferredResponseStatus.Queued)))
                return false;
            if (runtime.InfluenceDepartures.Any(d => d != null && d.Status == "open")) return false;
            if (runtime.InfluenceDepartureBatches.Any(b => b != null && !b.Sealed)) return false;
            if (state.CharacterUses.Any(u => u != null && !u.Finished)) return false;
            if (runtime.MainNodes.Any(m => m != null && m.RoundNumber <= completedThroughRound &&
                m.Status != EffectNodeStatus.Completed && m.Status != EffectNodeStatus.Failed))
                return false;

            static bool IsEntranceMainNode(MainlineNodeRuntimeState main) =>
                main != null && (main.NodeTypeId == RoundMainlineNodeTypeIds.PlayerEntranceSetup ||
                                 main.NodeTypeId == RoundMainlineNodeTypeIds.PlayerEntrance);

            bool hasOldMainNodes = runtime.MainNodes.Any(m => m != null && m.RoundNumber <= completedThroughRound &&
                m.RoundExecutionId != runtime.CurrentRoundExecutionId &&
                !IsEntranceMainNode(m));
            if (!hasOldMainNodes && (runtime.Compaction?.CompactedThroughRound ?? 0) >= completedThroughRound)
                return false;

            var keptResets = runtime.UsageTrackResets
                .Where(r => r != null && (r.RoundNumber > completedThroughRound || r.Phase != "completed"))
                .ToList();
            var keptResetRoundIds = new HashSet<string>(keptResets.Select(r => r.RoundId).Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);

            var mainNodesById = new Dictionary<string, MainlineNodeRuntimeState>(StringComparer.Ordinal);
            var keptMainNodeIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var main in runtime.MainNodes)
            {
                if (main == null || string.IsNullOrEmpty(main.NodeId)) continue;
                mainNodesById[main.NodeId] = main;
                bool keep = main.RoundExecutionId == runtime.CurrentRoundExecutionId ||
                    main.RoundNumber > completedThroughRound ||
                    (main.Status != EffectNodeStatus.Completed && main.Status != EffectNodeStatus.Failed) ||
                    IsEntranceMainNode(main) ||
                    keptResetRoundIds.Contains(main.RoundExecutionId);
                if (keep) keptMainNodeIds.Add(main.NodeId);
            }

            var nodesById = new Dictionary<string, EffectNodeRuntimeState>(StringComparer.Ordinal);
            var groupOwnersByGroupId = new Dictionary<string, (string OwnerId, List<string> ChildIds)>(StringComparer.Ordinal);
            foreach (var node in runtime.EffectNodes)
            {
                if (node == null || string.IsNullOrEmpty(node.EffectId)) continue;
                nodesById[node.EffectId] = node;
                if (node.ChildSchedulingGroups != null)
                {
                    foreach (var group in node.ChildSchedulingGroups)
                    {
                        if (group != null && !string.IsNullOrEmpty(group.GroupId))
                        {
                            groupOwnersByGroupId[group.GroupId] = (
                                string.IsNullOrEmpty(group.OwnerEffectId) ? node.EffectId : group.OwnerEffectId,
                                group.ChildEffectIds ?? new List<string>());
                        }
                    }
                }
            }

            var blockersByOwner = new Dictionary<string, List<EffectBlockerRuntimeState>>(StringComparer.Ordinal);
            foreach (var blocker in runtime.Blockers)
            {
                if (blocker == null || string.IsNullOrEmpty(blocker.OwnerEffectId)) continue;
                if (!blockersByOwner.TryGetValue(blocker.OwnerEffectId, out var list))
                    blockersByOwner[blocker.OwnerEffectId] = list = new List<EffectBlockerRuntimeState>();
                list.Add(blocker);
            }

            var requestsByOwner = new Dictionary<string, List<InteractionRequest>>(StringComparer.Ordinal);
            var requestsById = new Dictionary<string, InteractionRequest>(StringComparer.Ordinal);
            foreach (var req in runtime.InteractionRequests)
            {
                if (req == null) continue;
                string id = req.GetStableInteractionId();
                if (!string.IsNullOrEmpty(id)) requestsById[id] = req;
                if (!string.IsNullOrEmpty(req.OwnerEffectId))
                {
                    if (!requestsByOwner.TryGetValue(req.OwnerEffectId, out var list))
                        requestsByOwner[req.OwnerEffectId] = list = new List<InteractionRequest>();
                    list.Add(req);
                }
            }

            var eventsById = new Dictionary<string, RuleEvent>(StringComparer.Ordinal);
            foreach (var ev in runtime.RuleEvents)
                if (ev != null && !string.IsNullOrEmpty(ev.EventId)) eventsById[ev.EventId] = ev;

            var deferredById = new Dictionary<string, DeferredResponseState>(StringComparer.Ordinal);
            foreach (var resp in runtime.DeferredResponses)
                if (resp != null && !string.IsNullOrEmpty(resp.DeferredResponseId)) deferredById[resp.DeferredResponseId] = resp;

            var keptNodeIds = new HashSet<string>(StringComparer.Ordinal);
            var keptRequestIds = new HashSet<string>(StringComparer.Ordinal);
            var keptEventIds = new HashSet<string>(StringComparer.Ordinal);
            var keptDeferredResponseIds = new HashSet<string>(StringComparer.Ordinal);

            void AddNode(string id) { if (!string.IsNullOrEmpty(id) && nodesById.ContainsKey(id)) keptNodeIds.Add(id); }
            void AddEvent(string id) { if (!string.IsNullOrEmpty(id)) keptEventIds.Add(id); }
            void AddRequest(string id) { if (!string.IsNullOrEmpty(id)) keptRequestIds.Add(id); }
            void AddDeferred(string id) { if (!string.IsNullOrEmpty(id) && deferredById.ContainsKey(id)) keptDeferredResponseIds.Add(id); }
            void AddAncestors(string startId, string stopId = null)
            {
                var seenAnc = new HashSet<string>(StringComparer.Ordinal);
                string cur = startId;
                while (!string.IsNullOrEmpty(cur) && seenAnc.Add(cur) && nodesById.TryGetValue(cur, out var anc))
                {
                    AddNode(cur);
                    if (cur == stopId) break;
                    cur = anc.ParentEffectId;
                }
            }
            bool IsDescendantNode(string startId, string ancestorId)
            {
                var seenAnc = new HashSet<string>(StringComparer.Ordinal);
                string cur = startId;
                while (!string.IsNullOrEmpty(cur) && seenAnc.Add(cur))
                {
                    if (cur == ancestorId) return true;
                    cur = nodesById.TryGetValue(cur, out var anc) ? anc.ParentEffectId : null;
                }
                return false;
            }
            void AddMainNode(string mainNodeId)
            {
                if (string.IsNullOrEmpty(mainNodeId) || !mainNodesById.TryGetValue(mainNodeId, out var main)) return;
                keptMainNodeIds.Add(mainNodeId);
                AddNode(main.ExecutionEffectId);
                if (main.OrderedChildEffectIds != null)
                    foreach (var cid in main.OrderedChildEffectIds) AddNode(cid);
            }
            void PinNodeAndOwnerMainline(string effectId)
            {
                if (string.IsNullOrEmpty(effectId)) return;
                AddAncestors(effectId);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string cur = effectId;
                while (!string.IsNullOrEmpty(cur) && seen.Add(cur) && nodesById.TryGetValue(cur, out var anc))
                {
                    if (anc.EffectTypeId == RoundExecutionService.MainlineEffectTypeId)
                    {
                        string mainNodeId = anc.NormalizedArguments?.Properties?
                            .FirstOrDefault(p => p.Name == "mainNodeId")?.Value?.StringValue;
                        if (!string.IsNullOrEmpty(mainNodeId))
                            AddMainNode(mainNodeId);
                    }
                    cur = anc.ParentEffectId;
                }
            }
            bool IsPrunableCompletedWindow(OperationWindowState facts)
            {
                if (facts == null) return true;
                if (runtime.OperationWindows.Any(w => w != null &&
                    w.OperationWindowId == facts.OperationWindowId &&
                    w.Lifecycle == OperationWindowLifecycle.Open))
                {
                    return false;
                }
                if (!string.IsNullOrEmpty(facts.SourceMainNodeId) &&
                    mainNodesById.TryGetValue(facts.SourceMainNodeId, out var main) &&
                    !keptMainNodeIds.Contains(facts.SourceMainNodeId) &&
                    main.RoundNumber <= completedThroughRound &&
                    main.RoundExecutionId != runtime.CurrentRoundExecutionId &&
                    !IsEntranceMainNode(main) &&
                    (main.Status == EffectNodeStatus.Completed || main.Status == EffectNodeStatus.Failed) &&
                    !keptResetRoundIds.Contains(main.RoundExecutionId))
                {
                    return true;
                }
                return false;
            }
            void PinWindowFacts(OperationWindowState facts, bool forceKeep = false)
            {
                if (facts == null || (!forceKeep && IsPrunableCompletedWindow(facts))) return;
                AddAncestors(facts.SourceEffectId);
                if (!string.IsNullOrEmpty(facts.SourceMainNodeId))
                    AddMainNode(facts.SourceMainNodeId);
                if (!string.IsNullOrEmpty(facts.SourceSchedulingGroupId) &&
                    groupOwnersByGroupId.TryGetValue(facts.SourceSchedulingGroupId, out var groupOwner))
                {
                    AddNode(groupOwner.OwnerId);
                    foreach (var cid in groupOwner.ChildIds) AddNode(cid);
                }
                if (facts.WindowKind == OperationWindowService.RequiredResponse &&
                    facts.AuthorizedPlayerIds != null && facts.AuthorizedPlayerIds.Count == 1)
                {
                    int answeringPlayer = facts.AuthorizedPlayerIds[0];
                    foreach (var req in runtime.InteractionRequests)
                    {
                        if (req != null && req.AnsweringPlayerId == answeringPlayer && IsDescendantNode(req.OwnerEffectId, facts.SourceEffectId))
                        {
                            AddRequest(req.GetStableInteractionId());
                            AddAncestors(req.OwnerEffectId, facts.SourceEffectId);
                            break;
                        }
                    }
                }
            }
            void PinOperationContext(OperationCommandContext ctx, bool forceKeep = false)
            {
                if (ctx == null || (!forceKeep && IsPrunableCompletedWindow(ctx.WindowFacts))) return;
                AddAncestors(ctx.SourceEffectId);
                PinWindowFacts(ctx.WindowFacts, forceKeep);
            }

            // 1. 种子集合
            foreach (var mainId in keptMainNodeIds.ToArray())
                AddMainNode(mainId);
            PinOperationContext(runtime.CurrentOperationContext);

            foreach (var node in runtime.EffectNodes)
            {
                if (node == null) continue;
                if (node.Status != EffectNodeStatus.Completed && node.Status != EffectNodeStatus.Failed)
                    AddNode(node.EffectId);
                if (node.SettlementWindow != null && (!node.SettlementWindow.IsClosed ||
                    (!string.IsNullOrEmpty(runtime.ActiveSettlementWindowId) &&
                     node.SettlementWindow.Context?.Id == runtime.ActiveSettlementWindowId)))
                    AddNode(node.EffectId);
                if (node.EffectTypeId == ExpansionSetupFlow.RetentionTypeId ||
                    node.RewardGrant != null ||
                    RewardGrantEffectExecutor.IsAcquisition(node.EffectTypeId) ||
                    node.EffectTypeId == RewardGrantEffectExecutor.ReceiveTypeId)
                    AddNode(node.EffectId);
            }

            if (state.PreparationRuntime != null) PinNodeAndOwnerMainline(state.PreparationRuntime.OwnerEffectId);
            if (state.EntrepreneurSetup != null)
            {
                PinNodeAndOwnerMainline(state.EntrepreneurSetup.OwnerEffectId);
                foreach (var player in state.EntrepreneurSetup.Players)
                {
                    if (player == null) continue;
                    AddNode(player.OwnerEffectId);
                    foreach (var group in player.RoundGroups)
                        if (group != null) AddNode(group.OwnerEffectId);
                }
            }

            foreach (var binding in runtime.UsageTrackBindings)
                if (binding != null) AddNode(binding.InitializationEffectId);

            foreach (var reset in keptResets)
            {
                AddNode(reset.OwnerEffectId);
                if (reset.RequiredObligationIds != null)
                    foreach (var id in reset.RequiredObligationIds) AddNode(id);
            }

            foreach (var req in runtime.InteractionRequests)
                if (req != null && req.Status == "open") AddRequest(req.GetStableInteractionId());

            foreach (var ev in runtime.RuleEvents)
                if (ev != null && ev.EventType == "FinalScoringStarted") AddEvent(ev.EventId);

            // 清理已完结回合的过期行动轮权限，并为保留权限固定来源节点
            int completedActionRoundSequence = checked(completedThroughRound * 2);
            state.CharacterActionRoundPermissions.RemoveAll(p => p != null && p.ExpiresActionRoundSequence <= completedActionRoundSequence);
            foreach (var perm in state.CharacterActionRoundPermissions)
                if (perm != null) AddNode(perm.SourceEffectId);

            // 固定已离位城市风格宣告的 ItemMovementV4 移动收据
            PinDepartedCityStyleReceiptNodes(state, runtime.EffectNodes, AddNode);

            // 固定 ItemZones 跨区引用根集（占用中的 effect_staging 与物品已选来源收据）
            var occupiedZoneIds = new HashSet<string>(StringComparer.Ordinal);
            var parentZoneIds = new HashSet<string>(StringComparer.Ordinal);
            var orderedZoneIds = new HashSet<string>(StringComparer.Ordinal);
            if (state.ItemZones != null)
            {
                if (state.ItemZones.Items != null)
                {
                    foreach (var item in state.ItemZones.Items)
                    {
                        if (item == null) continue;
                        if (!string.IsNullOrEmpty(item.ZoneId)) occupiedZoneIds.Add(item.ZoneId);
                        if (!string.IsNullOrEmpty(item.OriginalSupplyZoneId)) occupiedZoneIds.Add(item.OriginalSupplyZoneId);
                        if (item.LocalState == null) continue;
                        var receipt = ItemTransferEffectExecutor.Value(item.LocalState, "sourceSelectionReceipt");
                        if (receipt != null)
                        {
                            AddRequest(ItemTransferEffectExecutor.Text(receipt, "requestId"));
                            AddNode(ItemTransferEffectExecutor.Text(receipt, "ownerEffectId"));
                        }
                    }
                }
                if (state.ItemZones.Orders != null)
                {
                    foreach (var order in state.ItemZones.Orders)
                        if (order != null && !string.IsNullOrEmpty(order.ZoneId)) orderedZoneIds.Add(order.ZoneId);
                }
                if (state.ItemZones.Zones != null)
                {
                    foreach (var z in state.ItemZones.Zones)
                        if (z != null && z.ParentKind == ZoneParentKind.Zone && !string.IsNullOrEmpty(z.ParentId))
                            parentZoneIds.Add(z.ParentId);
                    foreach (var z in state.ItemZones.Zones)
                    {
                        if (z != null && z.TemplateId == "core.zone.effect_staging" &&
                            (occupiedZoneIds.Contains(z.ZoneId) || parentZoneIds.Contains(z.ZoneId) || orderedZoneIds.Contains(z.ZoneId)))
                        {
                            AddNode(z.OwnerEffectId);
                        }
                    }
                }
            }

            // 保留未完结或当回合以后的 CleanupObligations
            var keptObligations = runtime.CleanupObligations
                .Where(o => o != null && (o.Status != "completed" || o.DueRound > completedThroughRound))
                .ToList();
            foreach (var o in keptObligations)
            {
                AddNode(o.ScheduleEffectId);
                AddNode(o.OriginOwnerEffectId);
                AddNode(o.InvokeEffectId);
                AddEvent(o.DueEventId);
                if (o.BodyEffectIds != null)
                    foreach (var id in o.BodyEffectIds) AddNode(id);
            }

            // 跨回合持久 AbilitySourceUses（非旧回合 cleanup:<r> 且非旧事件作用域）
            foreach (var use in runtime.AbilitySourceUses)
            {
                if (use == null || string.IsNullOrEmpty(use.ScopeKey)) continue;
                if (use.ScopeKey.StartsWith("event:", StringComparison.Ordinal)) continue;
                if (use.ScopeKey.StartsWith("cleanup:", StringComparison.Ordinal) &&
                    int.TryParse(use.ScopeKey.Substring(8), out int cleanupRound) &&
                    cleanupRound <= completedThroughRound)
                    continue;
                AddNode(use.OwnerEffectId);
            }

            // 2. 不动点闭包展开
            var processedNodes = new HashSet<string>(StringComparer.Ordinal);
            var processedRequests = new HashSet<string>(StringComparer.Ordinal);
            var processedEvents = new HashSet<string>(StringComparer.Ordinal);
            var processedDeferred = new HashSet<string>(StringComparer.Ordinal);
            var pinnedDeferredRootIds = new HashSet<string>(StringComparer.Ordinal);

            bool changed = true;
            while (changed)
            {
                changed = false;

                foreach (var nodeId in keptNodeIds.ToArray())
                {
                    if (!processedNodes.Add(nodeId) || !nodesById.TryGetValue(nodeId, out var node)) continue;
                    changed = true;

                    if (node.ChildEffectIds != null)
                        foreach (var cid in node.ChildEffectIds) AddNode(cid);

                    if (!string.IsNullOrEmpty(node.ContinuationScopeRootEffectId))
                        AddNode(node.ContinuationScopeRootEffectId);

                    if (node.Status != EffectNodeStatus.Completed && node.Status != EffectNodeStatus.Failed)
                        AddNode(node.ParentEffectId);

                    if (node.RewardGrant != null)
                    {
                        AddNode(node.RewardGrant.AuthorityEffectId);
                        var cursor = node;
                        var seenUp = new HashSet<string>(StringComparer.Ordinal);
                        while (cursor != null && seenUp.Add(cursor.EffectId))
                        {
                            AddNode(cursor.EffectId);
                            if (cursor.EffectId == node.RewardGrant.AuthorityEffectId || string.IsNullOrEmpty(cursor.ParentEffectId)) break;
                            nodesById.TryGetValue(cursor.ParentEffectId, out cursor);
                        }
                    }

                    if (node.ExecutionBinding != null)
                    {
                        AddNode(node.ExecutionBinding.ParentBuildId);
                        AddRequest(node.ExecutionBinding.ChoiceInteractionId);
                    }
                    if (node.NestedEffects != null)
                        CollectNestedBindings(node.NestedEffects, AddNode, AddRequest);

                    if (node.EffectTypeId == FacilityEntryEffectTypeIds.Build)
                    {
                        var buildFacts = FacilityBuildJournal.Read(node);
                        if (buildFacts != null)
                        {
                            AddEvent(buildFacts.PlacedEventId);
                            AddNode(buildFacts.EntryEffectId);
                            AddNode(buildFacts.ObligationEffectId);
                        }
                    }

                    if (node.SettlementWindow != null)
                    {
                        AddEvent(node.SettlementWindow.Context?.TriggerId);
                        if (node.SettlementWindow.Entries != null)
                        {
                            foreach (var entry in node.SettlementWindow.Entries)
                            {
                                if (entry == null) continue;
                                AddNode(entry.SourceEffectId);
                                AddNode(entry.TargetEffectId);
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(node.CompletedEventId))
                        AddEvent(node.CompletedEventId);
                    if (node.EffectTypeId == PlayerEntranceEffectExecutor.TypeId)
                        AddEvent(StableIdFactory.Create("event", node.EffectId, PlayerEntranceEffectExecutor.EventType));

                    if (node.Payment != null)
                    {
                        AddEvent(node.Payment.BeforePaymentEventId);
                        if (node.Payment.BeforePaymentReceipts != null)
                            foreach (var b in node.Payment.BeforePaymentReceipts)
                                if (b != null) AddEvent(b.EventId);
                        if (node.Payment.Preparation != null)
                        {
                            AddEvent(node.Payment.Preparation.BusinessBeforeEventId);
                            AddNode(node.Payment.Preparation.PromotedActionEffectId);
                        }
                    }

                    if (node.CharacterCoverMovementV4 != null)
                    {
                        AddNode(node.CharacterCoverMovementV4.MainTaskEffectId);
                        if (node.CharacterCoverMovementV4.Receipt?.EventIds != null)
                            foreach (var eid in node.CharacterCoverMovementV4.Receipt.EventIds) AddEvent(eid);
                    }
                    if (node.ItemMovementV4?.Receipt?.EventIds != null)
                        foreach (var eid in node.ItemMovementV4.Receipt.EventIds) AddEvent(eid);
                    if (node.CommonItemMovementV4 != null)
                    {
                        if (node.CommonItemMovementV4.FacilityPlacement != null)
                            AddNode(node.ParentEffectId);
                        if (node.CommonItemMovementV4.Receipt?.EventIds != null)
                            foreach (var eid in node.CommonItemMovementV4.Receipt.EventIds) AddEvent(eid);
                    }

                    PinOperationContext(node.OperationContext);
                    PinOperationContext(node.ContinuationOperationContext);

                    if (blockersByOwner.TryGetValue(nodeId, out var ownedBlockers))
                    {
                        foreach (var blocker in ownedBlockers)
                        {
                            AddNode(blocker.TargetEffectId);
                            AddRequest(blocker.InteractionRequestId);
                        }
                    }

                    if (requestsByOwner.TryGetValue(nodeId, out var ownedRequests))
                    {
                        foreach (var req in ownedRequests)
                            AddRequest(req.GetStableInteractionId());
                    }
                }

                // 同步检查 CleanupObligations：任何已保留 Schedule/Invoke 节点均绑定其义务
                foreach (var o in runtime.CleanupObligations)
                {
                    if (o == null) continue;
                    if (keptNodeIds.Contains(o.ScheduleEffectId) || keptNodeIds.Contains(o.InvokeEffectId))
                    {
                        if (!keptObligations.Contains(o)) keptObligations.Add(o);
                        int before = keptNodeIds.Count + keptEventIds.Count;
                        AddNode(o.ScheduleEffectId);
                        AddNode(o.OriginOwnerEffectId);
                        AddNode(o.InvokeEffectId);
                        AddEvent(o.DueEventId);
                        if (o.BodyEffectIds != null)
                            foreach (var id in o.BodyEffectIds) AddNode(id);
                        if (keptNodeIds.Count + keptEventIds.Count != before) changed = true;
                    }
                }

                foreach (var invocation in runtime.AbilityActionInvocations)
                {
                    if (invocation == null || !keptNodeIds.Contains(invocation.OwnerEffectId)) continue;
                    int before = keptNodeIds.Count;
                    AddNode(invocation.ParentEffectId);
                    if (invocation.PaymentEffectIds != null)
                        foreach (var id in invocation.PaymentEffectIds) AddNode(id);
                    if (invocation.BodyEffectIds != null)
                        foreach (var id in invocation.BodyEffectIds) AddNode(id);
                    if (keptNodeIds.Count != before) changed = true;
                }

                foreach (var receipt in runtime.UsageGroupReceipts)
                {
                    if (receipt == null || receipt.RoundNumber <= completedThroughRound) continue;
                    int before = keptNodeIds.Count;
                    AddNode(receipt.OwnerEffectId);
                    if (keptNodeIds.Count != before) changed = true;
                }

                foreach (var sourceUse in runtime.AbilitySourceUses)
                {
                    if (sourceUse == null || !keptNodeIds.Contains(sourceUse.OwnerEffectId)) continue;
                    int before = keptEventIds.Count;
                    AddEvent(sourceUse.TriggerEventId);
                    if (keptEventIds.Count != before) changed = true;
                }

                foreach (var mapping in runtime.InfluencePlaceMappings)
                {
                    if (mapping == null) continue;
                    if (keptNodeIds.Contains(mapping.ActualRootEffectId) || keptNodeIds.Contains(mapping.ParentEffectId))
                    {
                        int before = keptNodeIds.Count;
                        AddNode(mapping.ActualRootEffectId);
                        AddNode(mapping.SelectedLeafEffectId);
                        if (keptNodeIds.Count != before) changed = true;
                    }
                }

                foreach (var dep in runtime.InfluenceDepartures)
                {
                    if (dep == null) continue;
                    if (keptNodeIds.Contains(dep.SourceEffectId) || keptNodeIds.Contains(dep.CustodyRootId))
                    {
                        int before = keptNodeIds.Count + keptEventIds.Count;
                        AddNode(dep.SourceEffectId);
                        AddNode(dep.CustodyRootId);
                        if (dep.EventIds != null)
                            foreach (var eid in dep.EventIds) AddEvent(eid);
                        if (keptNodeIds.Count + keptEventIds.Count != before) changed = true;
                    }
                }

                foreach (var batch in runtime.InfluenceDepartureBatches)
                {
                    if (batch == null || !keptNodeIds.Contains(batch.OwnerEffectId)) continue;
                    int before = keptEventIds.Count;
                    if (batch.Offers != null)
                    {
                        foreach (var offer in batch.Offers)
                        {
                            if (offer == null) continue;
                            AddEvent(offer.EventId);
                            if (offer.EventIds != null)
                                foreach (var eid in offer.EventIds) AddEvent(eid);
                        }
                    }
                    if (keptEventIds.Count != before) changed = true;
                }

                foreach (var reqId in keptRequestIds.ToArray())
                {
                    if (!processedRequests.Add(reqId) || !requestsById.TryGetValue(reqId, out var req)) continue;
                    changed = true;
                    AddNode(req.OwnerEffectId);
                    PinOperationContext(req.OperationContext);
                }

                foreach (var evId in keptEventIds.ToArray())
                {
                    if (!processedEvents.Add(evId) || !eventsById.TryGetValue(evId, out var ev)) continue;
                    changed = true;
                    PinOperationContext(ev.OperationContext);
                }

                foreach (var w in runtime.OperationWindows)
                {
                    if (w == null || (w.Lifecycle != OperationWindowLifecycle.Open && !keptNodeIds.Contains(w.SourceEffectId))) continue;
                    int before = keptNodeIds.Count + keptMainNodeIds.Count + keptRequestIds.Count;
                    PinWindowFacts(w);
                    if (keptNodeIds.Count + keptMainNodeIds.Count + keptRequestIds.Count != before) changed = true;
                }

                foreach (var receipt in runtime.DispatchReceipts)
                {
                    if (receipt == null || !keptEventIds.Contains(receipt.EventId) || receipt.DeferredResponseIds == null) continue;
                    int before = keptDeferredResponseIds.Count;
                    foreach (var did in receipt.DeferredResponseIds) AddDeferred(did);
                    if (keptDeferredResponseIds.Count != before) changed = true;
                }

                foreach (var did in keptDeferredResponseIds.ToArray())
                {
                    if (!processedDeferred.Add(did) || !deferredById.TryGetValue(did, out var resp)) continue;
                    changed = true;
                    AddNode(resp.ResponseRootEffectId);
                    AddNode(resp.SourceDepartureEffectId);
                    AddEvent(resp.SourceEventId);
                    if (resp.SourceEventIds != null)
                        foreach (var seId in resp.SourceEventIds) AddEvent(seId);
                    if (!string.IsNullOrEmpty(resp.ResponseRootEffectId))
                    {
                        pinnedDeferredRootIds.Add(resp.ResponseRootEffectId);
                        if (nodesById.TryGetValue(resp.ResponseRootEffectId, out var respRoot))
                            PinOperationContext(respRoot.OperationContext, forceKeep: true);
                    }
                }
            }

            // 3. 过滤各集合并修复孤立历史叶节点 ParentEffectId
            var keptMainNodes = new List<MainlineNodeRuntimeState>();
            foreach (var main in runtime.MainNodes)
            {
                if (main == null || !keptMainNodeIds.Contains(main.NodeId)) continue;
                if (!string.IsNullOrEmpty(main.PreviousNodeId) && !keptMainNodeIds.Contains(main.PreviousNodeId))
                    main.PreviousNodeId = string.Empty;
                if (!string.IsNullOrEmpty(main.NextNodeId) && !keptMainNodeIds.Contains(main.NextNodeId))
                    main.NextNodeId = string.Empty;
                keptMainNodes.Add(main);
            }
            if (string.IsNullOrEmpty(runtime.FirstMainNodeId) || !keptMainNodeIds.Contains(runtime.FirstMainNodeId))
            {
                runtime.FirstMainNodeId = keptMainNodes.FirstOrDefault(m => m.RoundExecutionId == runtime.CurrentRoundExecutionId)?.NodeId
                    ?? keptMainNodes.FirstOrDefault()?.NodeId ?? string.Empty;
            }

            var keptNodes = new List<EffectNodeRuntimeState>();
            foreach (var node in runtime.EffectNodes)
            {
                if (node == null || !keptNodeIds.Contains(node.EffectId)) continue;
                if (!string.IsNullOrEmpty(node.ParentEffectId) && !keptNodeIds.Contains(node.ParentEffectId))
                    node.ParentEffectId = string.Empty;
                keptNodes.Add(node);
            }

            var keptBlockers = new List<EffectBlockerRuntimeState>();
            var keptBlockerIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var blocker in runtime.Blockers)
            {
                if (blocker == null || !keptNodeIds.Contains(blocker.OwnerEffectId)) continue;
                if (!string.IsNullOrEmpty(blocker.TargetEffectId) && !keptNodeIds.Contains(blocker.TargetEffectId)) continue;
                keptBlockers.Add(blocker);
                if (!string.IsNullOrEmpty(blocker.BlockerId)) keptBlockerIds.Add(blocker.BlockerId);
            }
            foreach (var node in keptNodes)
                node.BlockerIds?.RemoveAll(id => !keptBlockerIds.Contains(id));

            var keptRequests = runtime.InteractionRequests
                .Where(r => r != null && (r.Status == "open" || keptRequestIds.Contains(r.GetStableInteractionId())))
                .ToList();

            var keptCandidateResolutionIds = new HashSet<string>(StringComparer.Ordinal);
            var keptCandidateSetIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var req in keptRequests)
            {
                if (!string.IsNullOrEmpty(req.CandidateResolutionId)) keptCandidateResolutionIds.Add(req.CandidateResolutionId);
                if (!string.IsNullOrEmpty(req.CandidateSetId)) keptCandidateSetIds.Add(req.CandidateSetId);
            }
            foreach (var node in keptNodes)
            {
                string cSetId = ItemTransferEffectExecutor.Text(node.ContinuationData, "candidateSetId");
                if (!string.IsNullOrEmpty(cSetId)) keptCandidateSetIds.Add(cSetId);
            }
            var keptCandidates = runtime.CandidateResolutions
                .Where(c => c != null && (
                    keptCandidateSetIds.Contains(c.CandidateSetId) ||
                    keptCandidateResolutionIds.Contains(c.CandidateSetId) ||
                    (!string.IsNullOrEmpty(c.SourceEffectId) && keptNodeIds.Contains(c.SourceEffectId))))
                .ToList();

            var keptReceipts = runtime.DispatchReceipts
                .Where(r => r != null && keptEventIds.Contains(r.EventId))
                .ToList();
            foreach (var r in keptReceipts)
                AddEvent(r.EventId);

            var keptEvents = runtime.RuleEvents
                .Where(e => e != null && keptEventIds.Contains(e.EventId))
                .ToList();

            runtime.MainNodes = keptMainNodes;
            runtime.EffectNodes = keptNodes;
            runtime.Blockers = keptBlockers;
            runtime.InteractionRequests = keptRequests;
            runtime.CandidateResolutions = keptCandidates;
            runtime.RuleEvents = keptEvents;
            runtime.DispatchReceipts = keptReceipts;
            runtime.DeferredResponses = runtime.DeferredResponses
                .Where(r => r != null && !string.IsNullOrEmpty(r.DeferredResponseId) && keptDeferredResponseIds.Contains(r.DeferredResponseId))
                .ToList();
            if (state.ItemZones?.Zones != null)
            {
                var keptReservationZoneIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var resp in runtime.DeferredResponses)
                    if (!string.IsNullOrEmpty(resp?.ReservationZoneId)) keptReservationZoneIds.Add(resp.ReservationZoneId);
                state.ItemZones.Zones.RemoveAll(zone =>
                    zone != null &&
                    zone.TemplateId == "core.zone.effect_staging" &&
                    !keptNodeIds.Contains(zone.OwnerEffectId) &&
                    !occupiedZoneIds.Contains(zone.ZoneId) &&
                    !parentZoneIds.Contains(zone.ZoneId) &&
                    !orderedZoneIds.Contains(zone.ZoneId) &&
                    !keptReservationZoneIds.Contains(zone.ZoneId));
            }
            runtime.ContinuationBindings = runtime.ContinuationBindings
                .Where(b => b != null && keptNodeIds.Contains(b.SourceEffectId))
                .ToList();
            runtime.CleanupObligations = keptObligations;
            runtime.AbilityActionInvocations = runtime.AbilityActionInvocations
                .Where(i => i != null && keptNodeIds.Contains(i.OwnerEffectId))
                .ToList();
            var keptInvocationIds = new HashSet<string>(runtime.AbilityActionInvocations.Select(i => i.InvocationId), StringComparer.Ordinal);
            runtime.UsageGroupReceipts = runtime.UsageGroupReceipts
                .Where(r => r != null && r.RoundNumber > completedThroughRound && keptInvocationIds.Contains(r.InvocationId))
                .ToList();
            runtime.UsageTrackResets = keptResets;
            runtime.AbilitySourceUses = runtime.AbilitySourceUses
                .Where(u => u != null && keptNodeIds.Contains(u.OwnerEffectId) && keptEventIds.Contains(u.TriggerEventId) &&
                    keptReceipts.Any(r => r.EventId == u.TriggerEventId && r.AttachedEffectIds.Contains(u.OwnerEffectId)))
                .ToList();
            runtime.InfluenceDepartures = runtime.InfluenceDepartures
                .Where(d => d != null && (d.Status == "open" || keptNodeIds.Contains(d.SourceEffectId) || keptNodeIds.Contains(d.CustodyRootId)))
                .ToList();
            runtime.InfluenceDepartureBatches = runtime.InfluenceDepartureBatches
                .Where(b => b != null && (!b.Sealed || keptNodeIds.Contains(b.OwnerEffectId)))
                .ToList();
            runtime.InfluencePlaceMappings = runtime.InfluencePlaceMappings
                .Where(m => m != null && keptNodeIds.Contains(m.ActualRootEffectId))
                .ToList();
            var keptGroupsById = new Dictionary<string, EffectChildSchedulingGroup>(StringComparer.Ordinal);
            var keptNodesById = new Dictionary<string, EffectNodeRuntimeState>(keptNodes.Count, StringComparer.Ordinal);
            foreach (var node in keptNodes)
            {
                keptNodesById[node.EffectId] = node;
                if (node.ChildSchedulingGroups == null) continue;
                foreach (var g in node.ChildSchedulingGroups)
                    if (g != null && !string.IsNullOrEmpty(g.GroupId)) keptGroupsById[g.GroupId] = g;
            }
            var keptMainNodesById = new Dictionary<string, MainlineNodeRuntimeState>(keptMainNodes.Count, StringComparer.Ordinal);
            foreach (var main in keptMainNodes)
                keptMainNodesById[main.NodeId] = main;
            bool IsDescendantInKept(string startId, string ancestorId)
            {
                if (string.IsNullOrEmpty(startId) || string.IsNullOrEmpty(ancestorId)) return false;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string cur = startId;
                while (!string.IsNullOrEmpty(cur) && seen.Add(cur))
                {
                    if (cur == ancestorId) return true;
                    cur = keptNodesById.TryGetValue(cur, out var node) ? node.ParentEffectId : null;
                }
                return false;
            }
            bool WindowSourcePruned(OperationWindowState facts)
            {
                if (facts == null) return true;
                if (!keptNodeIds.Contains(facts.SourceEffectId)) return true;
                if (pinnedDeferredRootIds.Contains(facts.SourceEffectId)) return false;
                if (!string.IsNullOrEmpty(facts.SourceMainNodeId) &&
                    (!keptMainNodesById.TryGetValue(facts.SourceMainNodeId, out var main) ||
                     !IsDescendantInKept(facts.SourceEffectId, main.ExecutionEffectId)))
                    return true;
                if (!string.IsNullOrEmpty(facts.SourceSchedulingGroupId))
                {
                    if (!keptGroupsById.TryGetValue(facts.SourceSchedulingGroupId, out var grp)) return true;
                    if ((facts.WindowKind == "enterprise_selection" ||
                         facts.WindowKind == RoundMainlineNodeTypeIds.CharacterCover ||
                         facts.WindowKind == RoundMainlineNodeTypeIds.Collection) &&
                        grp.ChildEffectIds != null &&
                        grp.ChildEffectIds.Any(cid => !keptNodeIds.Contains(cid)))
                        return true;
                }
                if (facts.WindowKind == OperationWindowService.RequiredResponse)
                {
                    if (facts.AuthorizedPlayerIds == null || facts.AuthorizedPlayerIds.Count != 1) return true;
                    int ansPlayer = facts.AuthorizedPlayerIds[0];
                    if (!keptRequests.Any(r => r.AnsweringPlayerId == ansPlayer && IsDescendantInKept(r.OwnerEffectId, facts.SourceEffectId)))
                        return true;
                }
                return false;
            }
            bool ContextSourcePruned(OperationCommandContext ctx)
            {
                if (ctx == null) return false;
                if (!keptNodeIds.Contains(ctx.SourceEffectId) || WindowSourcePruned(ctx.WindowFacts)) return true;
                return false;
            }
            foreach (var node in keptNodes)
            {
                if (pinnedDeferredRootIds.Contains(node.EffectId)) continue;
                if (ContextSourcePruned(node.OperationContext)) node.OperationContext = null;
                if (ContextSourcePruned(node.ContinuationOperationContext)) node.ContinuationOperationContext = null;
            }
            foreach (var ev in keptEvents)
            {
                if (ContextSourcePruned(ev.OperationContext)) ev.OperationContext = null;
            }
            foreach (var req in keptRequests)
            {
                if (ContextSourcePruned(req.OperationContext)) req.OperationContext = null;
            }
            if (ContextSourcePruned(runtime.CurrentOperationContext))
            {
                runtime.CurrentOperationContext = null;
            }

            runtime.OperationWindows = runtime.OperationWindows
                .Where(w => w != null && (w.Lifecycle == OperationWindowLifecycle.Open || !WindowSourcePruned(w)))
                .ToList();

            state.CharacterUses = state.CharacterUses
                .Where(u => u != null && (!u.Finished || keptNodeIds.Contains(u.OwnerEffectId)))
                .ToList();

            // 4. 推进日志裁剪水位并清空历史 Journal 条目
            bool journalPinned = state.CharacterUses.Any(u => u != null && u.SkippedModes != null && u.SkippedModes.Count == 1);
            if (!journalPinned)
            {
                var entries = runtime.RuleJournalEntries;
                int seq = runtime.Compaction?.CompactedJournalSequence ?? 0;
                int rev = runtime.Compaction?.CompactedJournalRevision ?? 0;
                string commitId = runtime.Compaction?.CompactedJournalCommitId ?? string.Empty;
                if (entries != null && entries.Count > 0)
                {
                    var last = entries[entries.Count - 1];
                    seq = last.CommitSequence;
                    rev = last.StateRevision;
                    commitId = last.CommitId ?? string.Empty;
                }
                if (seq > 0 || runtime.Compaction != null)
                {
                    runtime.Compaction = new RuntimeCompactionWatermark
                    {
                        ProtocolVersion = 1,
                        CompactedThroughRound = Math.Max(runtime.Compaction?.CompactedThroughRound ?? 0, completedThroughRound),
                        CompactedJournalSequence = seq,
                        CompactedJournalRevision = rev,
                        CompactedJournalCommitId = commitId
                    };
                    runtime.ResetCompactedJournal(runtime.Compaction);
                }
            }
            ExecutionWorkRetentionScope.InvalidateAllJournalProofs();
            ExecutionWorkRetentionScope.InvalidateEventPrefixProofs();
            return true;
        }

        private static void CollectNestedBindings(List<EffectSpecRuntimeState> nested, Action<string> addNode, Action<string> addRequest)
        {
            foreach (var spec in nested)
            {
                if (spec == null) continue;
                if (spec.ExecutionBinding != null)
                {
                    addNode(spec.ExecutionBinding.ParentBuildId);
                    addRequest(spec.ExecutionBinding.ChoiceInteractionId);
                }
                if (spec.NestedEffects != null && spec.NestedEffects.Count > 0)
                    CollectNestedBindings(spec.NestedEffects, addNode, addRequest);
            }
        }

        private static void PinDepartedCityStyleReceiptNodes(GameState state, List<EffectNodeRuntimeState> nodes, Action<string> addNode)
        {
            if (state.Players == null || state.ItemZones == null) return;
            foreach (var player in state.Players)
            {
                if (player?.DeclaredCityStyles == null) continue;
                foreach (var declaration in player.DeclaredCityStyles)
                {
                    if (declaration == null) continue;
                    var styleItem = state.ItemZones.Items.Find(i => i.ItemId == declaration.CityStyleItemId);
                    var marker = state.ItemZones.Items.Find(i => i.ItemId == declaration.InfluenceMarkerId);
                    int ordinal = player.DeclaredCityStyles.Where(d => d.CityStyleId == declaration.CityStyleId).ToList().IndexOf(declaration);
                    var track = state.ItemZones.Zones.Find(z => z.ParentKind == ZoneParentKind.Item &&
                        z.ParentId == styleItem?.ItemId && z.LocalZoneId == "declaration_" + player.PlayerId + "_" + ordinal);
                    if (track == null || marker == null || marker.ZoneId == track.ZoneId) continue;
                    foreach (var n in nodes)
                    {
                        if (n == null || !ItemMovementV4.IsV4(n.EffectTypeId, n.NormalizedArguments)) continue;
                        var receipt = n.ItemMovementV4?.Receipt ?? n.CommonItemMovementV4?.Receipt;
                        if (receipt?.Result?.Changed == true &&
                            receipt.Items.Any(f => f.ItemId == declaration.InfluenceMarkerId && f.From.ZoneId == track.ZoneId) &&
                            n.PositionChanges.Any(c => c.ItemId == declaration.InfluenceMarkerId && c.From.ZoneId == track.ZoneId))
                        {
                            addNode(n.EffectId);
                            break;
                        }
                    }
                }
            }
        }
    }
}
