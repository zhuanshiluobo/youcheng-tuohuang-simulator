using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.AI.Contracts;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.SpecialActions;
using YC.Domain.State;
using YC.Domain.Travel;

namespace YC.AI.Adapters
{
    /// <summary>
    /// 将本人观察快照映射为全部当前合法命令候选（绝不绕过规则或访问隐藏状态）。
    /// </summary>
    public sealed class BotCandidateAdapter
    {
        private readonly IMapQueryService mapQuery;
        private readonly GameContentDefinitions publicDefinitions;

        public BotCandidateAdapter(IMapQueryService mapQuery, GameContentDefinitions publicDefinitions = null)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.publicDefinitions = publicDefinitions ?? new GameContentDefinitions();
        }

        private GameState CreateClientState(GameStateView view)
        {
            var s = GameStateViewProjector.ToClientState(view);
            if (s.ContentDefinitions == null) s.ContentDefinitions = publicDefinitions;
            if (s.EffectRuntime == null) s.EffectRuntime = new EffectRuntimeState();
            return s;
        }

        public List<BotCandidate> EnumerateCandidates(
            BotObservation observation,
            CurrentOperationIntent intent = null,
            bool allowOptionalInsertions = true)
        {
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            var view = observation.View;
            int playerId = observation.SeatPlayerId;
            var result = new List<BotCandidate>();

            // 1. 若存在可回答的开放交互请求（必答或局部流程），优先枚举其合法回答与可选插入。
            if (observation.OpenRequests.Count > 0)
            {
                if (observation.OpenRequests.Count == 1)
                {
                    EnumerateSingleOpenRequest(view, observation, observation.OpenRequests[0], playerId, allowOptionalInsertions, result);
                    return result;
                }

                string endInterId = view.SettlementEndAction?.InteractionId ?? string.Empty;
                string endNodeId = view.SettlementEndAction?.CurrentNodeEffectId ?? string.Empty;
                var ordered = observation.OpenRequests
                    .Select((req, idx) => new { req, idx })
                    .OrderByDescending(x =>
                        (!string.IsNullOrEmpty(endInterId) && x.req.InteractionId == endInterId) ||
                        (!string.IsNullOrEmpty(endNodeId) && x.req.OwnerEffectId == endNodeId)
                            ? 1
                            : 0)
                    .ThenByDescending(x => x.idx)
                    .ToList();

                foreach (var entry in ordered)
                {
                    var reqCandidates = new List<BotCandidate>();
                    EnumerateSingleOpenRequest(view, observation, entry.req, playerId, allowOptionalInsertions, reqCandidates);
                    string prefix = $"r{entry.idx}:";
                    foreach (var cand in reqCandidates)
                    {
                        cand.CandidateId = prefix + cand.CandidateId;
                        result.Add(cand);
                    }
                }
                return result;
            }

            // 2. 其他玩家回合等待中且不在收集资源阶段
            if (view.WaitingForPlayerIds != null && view.WaitingForPlayerIds.Count > 0 && view.Phase != GamePhase.ResourceCollection)
            {
                return result;
            }

            // 3. 资源收集阶段（各玩家可并行收集）
            if (view.Phase == GamePhase.ResourceCollection)
            {
                if (!observation.Self.HasCollectedResourcesThisRound)
                {
                    var cmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.CollectResource };
                    if (!string.IsNullOrEmpty(observation.Self.CityLocationId))
                    {
                        cmd.OptionIds.Add(observation.Self.CityLocationId);
                    }
                    TagBotActor(cmd);
                    result.Add(new BotCandidate
                    {
                        CandidateId = "collect:" + observation.Self.CityLocationId,
                        Category = "collect_resource",
                        CommandKind = GameCommandKind.CollectResource,
                        Command = cmd,
                        TargetId = observation.Self.CityLocationId,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "collect_resource",
                            TargetLocationId = observation.Self.CityLocationId,
                            CoverageLevel = ValuationCoverageLevel.Full
                        }
                    });
                }
                return result;
            }

            // 以下操作均要求当前操作玩家为自己
            if (view.CurrentPlayerId != playerId)
            {
                return result;
            }

            // 4. 活跃结算/收尾窗口
            if (!string.IsNullOrEmpty(view.ActiveSettlementWindowId))
            {
                foreach (var opt in observation.SettlementOptions.Where(o => o.EntryKind != "optional_insertion"))
                {
                    var cmd = EffectInteractionCommands.InvokeSettlementOption(playerId, opt.OptionId, opt.TargetUseId, opt.StateRevision);
                    TagBotActor(cmd);
                    result.Add(new BotCandidate
                    {
                        CandidateId = "settlement:" + opt.OptionId,
                        Category = "settlement.option",
                        CommandKind = cmd.Kind,
                        Command = cmd,
                        SourceId = opt.SourceDefinitionId ?? string.Empty,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "settlement_option",
                            SourceDefinitionId = opt.SourceDefinitionId ?? string.Empty,
                            IsOptional = opt.CanDeclineWholeEffect,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { "settlement_option:" + opt.LocalId }
                        }
                    });
                }

                var ending = view.SettlementEndAction;
                if (ending != null && ending.WindowId == view.ActiveSettlementWindowId && ending.StateRevision == view.StateRevision)
                {
                    bool hasCurrentNode = !string.IsNullOrEmpty(ending.CurrentNodeEffectId);
                    if (hasCurrentNode ? ending.CanStopCurrentNode : ending.CanCloseCleanupWindow)
                    {
                        var cmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.EndAction };
                        cmd.Parameters["windowId"] = ending.WindowId;
                        cmd.Parameters["currentNodeEffectId"] = ending.CurrentNodeEffectId ?? string.Empty;
                        cmd.Parameters["interactionId"] = ending.InteractionId ?? string.Empty;
                        cmd.Parameters["expectedRevision"] = ending.StateRevision.ToString(CultureInfo.InvariantCulture);
                        TagBotActor(cmd);
                        result.Add(new BotCandidate
                        {
                            CandidateId = "end_action:settlement_window",
                            Category = "end_action",
                            CommandKind = GameCommandKind.EndAction,
                            Command = cmd,
                            EffectSummary = new CandidateEffectSummary
                            {
                                IsDeclineOrEnd = true,
                                SourceCategory = "settlement_end",
                                CoverageLevel = ValuationCoverageLevel.Full
                            }
                        });
                    }
                }
                return result;
            }

            // 5. 入场阶段空窗结束
            if (view.Phase == GamePhase.Entrance)
            {
                var endCmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.EndAction };
                TagBotActor(endCmd);
                result.Add(new BotCandidate
                {
                    CandidateId = "end_action:entrance",
                    Category = "end_action",
                    CommandKind = GameCommandKind.EndAction,
                    Command = endCmd,
                    EffectSummary = new CandidateEffectSummary { IsDeclineOrEnd = true, SourceCategory = "end_action" }
                });
                return result;
            }

            // 6. 行动阶段（ActionRound1 / ActionRound2）
            if (view.Phase == GamePhase.ActionRound1 || view.Phase == GamePhase.ActionRound2)
            {
                if (observation.Self.ActedMainActionThisTurn)
                {
                    var endCmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.EndAction };
                    TagBotActor(endCmd);
                    result.Add(new BotCandidate
                    {
                        CandidateId = "end_action:turn",
                        Category = "end_action",
                        CommandKind = GameCommandKind.EndAction,
                        Command = endCmd,
                        EffectSummary = new CandidateEffectSummary { IsDeclineOrEnd = true, SourceCategory = "end_action" }
                    });
                    return result;
                }

                EnumerateActionRoundCandidates(view, observation, playerId, result);
            }

            return result;
        }

        private void EnumerateSingleOpenRequest(
            GameStateView view,
            BotObservation observation,
            InteractionView request,
            int playerId,
            bool allowOptionalInsertions,
            List<BotCandidate> result)
        {
            if (allowOptionalInsertions)
            {
                foreach (var ins in observation.SettlementOptions.Where(o =>
                    o.EntryKind == "optional_insertion" && o.InteractionId == request.InteractionId))
                {
                    var cmd = EffectInteractionCommands.InvokeSettlementOption(playerId, ins.OptionId, ins.TargetUseId, ins.StateRevision);
                    TagBotActor(cmd);
                    result.Add(new BotCandidate
                    {
                        CandidateId = "insertion:" + ins.OptionId,
                        Category = "settlement.optional_insertion",
                        CommandKind = cmd.Kind,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        SourceId = ins.SourceDefinitionId ?? string.Empty,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "settlement_insertion",
                            SourceDefinitionId = ins.SourceDefinitionId ?? string.Empty,
                            IsOptional = true,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { "settlement_insertion_option:" + ins.LocalId }
                        }
                    });
                }
            }

            EnumerateInteractionCandidates(view, request, playerId, result);
        }

        private void EnumerateInteractionCandidates(
            GameStateView view,
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            // 特例 1：航道资源/探索选路协议
            if (request.Kind == "route_resource.selection")
            {
                EnumerateRouteSelectionCandidates(view, request, playerId, output);
                return;
            }

            // 特例 2：支付草稿选项（effect.resource.payment_choice）
            if (request.Kind == ResourcePaymentChoiceEffectExecutor.InteractionTypeId)
            {
                foreach (string candidateId in request.CandidateIds)
                {
                    var cmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.PreparePaymentDraft };
                    cmd.Parameters["operation"] = "select_option";
                    cmd.Parameters["ownerEffectId"] = request.OwnerEffectId;
                    cmd.Parameters["interactionId"] = request.InteractionId;
                    cmd.Parameters["candidateId"] = candidateId;
                    cmd.Parameters["expectedRevision"] = request.StateRevision.ToString(CultureInfo.InvariantCulture);
                    TagBotActor(cmd);

                    var costDelta = TryParsePaymentChoiceDelta(candidateId);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "payment_choice:" + candidateId,
                        Category = "payment.choice",
                        CommandKind = GameCommandKind.PreparePaymentDraft,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        OptionIds = new List<string> { candidateId },
                        KnownCost = costDelta,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "payment_choice",
                            SelfDelta = NegateDelta(costDelta),
                            CoverageLevel = costDelta.IsZero() ? ValuationCoverageLevel.Partial : ValuationCoverageLevel.Full
                        }
                    });
                }

                if (request.AllowDecline)
                {
                    AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                }
                return;
            }

            // 特例 3：布尔确认（含条件式确认、二次使用、清理询问、支付确认）
            if (request.AnswerSchema == "boolean" || request.AnswerSchema == "boolean_accept" || request.AnswerSchema == "bool")
            {
                AddBooleanOrDeclineAnswer(request, playerId, "true", "accept", output);
                if (request.AllowDecline)
                {
                    AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                }
                return;
            }

            // 特例 4：有界数量 bounded_amount
            if (request.AnswerSchema == "bounded_amount")
            {
                long minVal = ReadParamInt(request, "minAmount", 0);
                long maxVal = ReadParamInt(request, "maxAmount", minVal);
                var amounts = new HashSet<long> { minVal, maxVal };
                if (maxVal > minVal + 1) amounts.Add((minVal + maxVal) / 2);
                foreach (long amount in amounts.OrderBy(a => a))
                {
                    var cmd = CreateBaseAnswerCommand(request, playerId);
                    cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = amount.ToString(CultureInfo.InvariantCulture);
                    output.Add(new BotCandidate
                    {
                        CandidateId = $"amount:{amount}",
                        Category = "interaction.bounded_amount",
                        CommandKind = GameCommandKind.AnswerInteraction,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = request.Kind,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { "bounded_amount:" + request.Kind }
                        }
                    });
                }
                if (request.AllowDecline) AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            // 特例 4b：有序次数分配（effect.effects.allocate / allocation_sequence_v1）
            if (request.AnswerSchema == AllocationEffects.AnswerSchema || request.Kind == AllocationEffects.InteractionType)
            {
                EnumerateAllocationSequenceCandidates(request, playerId, output);
                return;
            }

            // 特例 5：有界资源替代分配 bounded_resource_allocation
            if (request.AnswerSchema == ResourceAllocationAnswer.BoundedAnswerSchema)
            {
                EnumerateBoundedResourceAllocations(request, playerId, output);
                if (request.AllowDecline) AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            // 特例 6：固定总量资源分配 resource_allocation
            if (request.AnswerSchema == "resource_allocation")
            {
                EnumerateFixedResourceAllocations(request, playerId, output);
                if (request.AllowDecline) AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            // 特例 7：候选 ID / 候选数组选择（单选或固定数量组合）
            if (request.AnswerSchema == "candidate_id" ||
                request.AnswerSchema == "candidate_ids" ||
                request.AnswerSchema == "candidate_id_array")
            {
                EnumerateCandidateIdSelections(view, request, playerId, output);
                return;
            }

            // 未知 schema 兜底（若允许放弃则提供 decline，否则尝试直接提交第一个候选并打上未覆盖诊断）
            if (request.AllowDecline)
            {
                AddBooleanOrDeclineAnswer(request, playerId, "false", "decline_unknown", output);
            }
            if (request.CandidateIds != null && request.CandidateIds.Count > 0)
            {
                var cmd = CreateBaseAnswerCommand(request, playerId);
                cmd.OptionIds.Add(request.CandidateIds[0]);
                output.Add(new BotCandidate
                {
                    CandidateId = "fallback:" + request.CandidateIds[0],
                    Category = "interaction.unknown_schema",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    OptionIds = new List<string> { request.CandidateIds[0] },
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        CoverageLevel = ValuationCoverageLevel.Uncovered,
                        CoverageGaps = { $"unknown_schema:{request.Kind}/{request.AnswerSchema}" }
                    }
                });
            }
        }

        private void EnumerateRouteSelectionCandidates(
            GameStateView view,
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            var clientState = CreateClientState(view);
            var authority = new RouteSelectionSessionAuthority(mapQuery);
            var readRes = authority.TryRead(view, request, out var session, out var binding);
            if (!readRes.IsValid)
            {
                return;
            }

            var service = new RouteResourceSelectionService(mapQuery);
            var eligible = RouteResourceSelectionEffectExecutor.GetSelectableLocations(clientState, session, mapQuery)
                .Where(id => session.SelectableLocationUpperBound.Contains(id)).ToArray();

            string commit = RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Commit);
            if (request.CandidateIds.Contains(commit))
            {
                var seenLocations = new HashSet<string>(StringComparer.Ordinal);
                var routes = new List<string>();
                var recipients = new List<RouteRecipientChoice>();

                // 从当前直达边逐步扩展航道（最多扩展 4 步控制组合规模）
                for (int expansion = 0; expansion <= Math.Min(4, request.CandidateIds.Count); expansion++)
                {
                    var draft = new RouteSelectionDraft(session.SessionId, expansion, routes, Array.Empty<string>(), recipients);
                    var projection = service.Query(clientState, session, draft, eligible);

                    foreach (var loc in projection.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                    {
                        if ((!loc.IsReachableInOriginalDraft && !loc.IsFreeCollection) || !seenLocations.Add(loc.LocationId)) continue;
                        string locCandidate = RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, loc.LocationId);
                        if (!request.CandidateIds.Contains(locCandidate)) continue;

                        var selected = new RouteSelectionDraft(session.SessionId, expansion, routes, new[] { loc.LocationId }, recipients);
                        var selectedProj = service.Query(clientState, session, selected, eligible);
                        if (!selectedProj.Validation.IsValid || selectedProj.Preview == null || !selectedProj.Preview.FinalizationValidation.IsValid)
                            continue;

                        var answer = new List<string> { commit, locCandidate };
                        foreach (var r in recipients)
                        {
                            answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r.RouteId, r.ReceiverSubjectKey));
                        }
                        if (answer.Count < request.MinSelections || answer.Count > request.MaxSelections ||
                            answer.Any(id => !request.CandidateIds.Contains(id)))
                            continue;

                        var cmd = CreateBaseAnswerCommand(request, playerId);
                        cmd.OptionIds.AddRange(answer);

                        var summary = BuildRouteSelectionSummary(view, clientState, session, loc.LocationId, recipients, playerId);
                        output.Add(new BotCandidate
                        {
                            CandidateId = "route:" + loc.LocationId,
                            Category = session.Purpose == RouteSelectionPurpose.Exploration ? "explore.route_select" : "collect.route_select",
                            CommandKind = GameCommandKind.AnswerInteraction,
                            Command = cmd,
                            RequestId = request.InteractionId,
                            RequestKind = request.Kind,
                            TargetId = loc.LocationId,
                            OptionIds = answer,
                            EffectSummary = summary
                        });
                    }

                    // 扩展下一条可达航道
                    RouteSelectionRouteOption next = null;
                    RouteRecipientChoice nextRecipient = null;
                    foreach (var route in projection.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                    {
                        if (!route.IsFrontier || route.FreeReason != RouteFreeReason.None || !route.CanAffordIfCharged || routes.Contains(route.RouteId))
                            continue;
                        var rec = route.EligibleRecipients.FirstOrDefault(r => request.CandidateIds.Contains(
                            RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, route.RouteId, r.SubjectKey)));
                        if (rec == null) continue;
                        next = route;
                        nextRecipient = new RouteRecipientChoice(route.RouteId, rec.SubjectKey);
                        break;
                    }
                    if (next == null) break;
                    routes.Add(next.RouteId);
                    recipients.Add(nextRecipient);
                }

                // 0 点采集
                if (session.MinimumLocations == 0)
                {
                    var empty = new RouteSelectionDraft(session.SessionId, 0, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<RouteRecipientChoice>(), "", true);
                    var emptyProj = service.Query(clientState, session, empty, eligible);
                    if (emptyProj.Validation.IsValid && emptyProj.Preview != null && emptyProj.Preview.FinalizationValidation.IsValid)
                    {
                        var cmd = CreateBaseAnswerCommand(request, playerId);
                        cmd.OptionIds.Add(commit);
                        output.Add(new BotCandidate
                        {
                            CandidateId = "route:empty_commit",
                            Category = "collect.route_select",
                            CommandKind = GameCommandKind.AnswerInteraction,
                            Command = cmd,
                            RequestId = request.InteractionId,
                            RequestKind = request.Kind,
                            OptionIds = new List<string> { commit },
                            EffectSummary = new CandidateEffectSummary
                            {
                                IsDeclineOrEnd = true,
                                SourceCategory = "collect_empty",
                                CoverageLevel = ValuationCoverageLevel.Full
                            }
                        });
                    }
                }
            }

            string cancel = RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Cancel);
            if (session.AllowCancelBeforeCommit && request.CandidateIds.Contains(cancel))
            {
                var cmd = CreateBaseAnswerCommand(request, playerId);
                cmd.OptionIds.Add(cancel);
                output.Add(new BotCandidate
                {
                    CandidateId = "route:cancel",
                    Category = "route_select.cancel",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    OptionIds = new List<string> { cancel },
                    EffectSummary = new CandidateEffectSummary
                    {
                        IsDeclineOrEnd = true,
                        IsOptional = true,
                        SourceCategory = "route_cancel",
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }
        }

        private CandidateEffectSummary BuildRouteSelectionSummary(
            GameStateView view,
            GameState clientState,
            RouteSelectionSession session,
            string locationId,
            List<RouteRecipientChoice> recipients,
            int selfPlayerId)
        {
            var summary = new CandidateEffectSummary
            {
                SourceCategory = session.Purpose == RouteSelectionPurpose.Exploration ? "explore_location" : "collect_resource",
                TargetLocationId = locationId,
                CoverageLevel = ValuationCoverageLevel.Full
            };

            if (view.Map?.ResourceTokens != null)
            {
                foreach (var token in view.Map.ResourceTokens.Where(t => t.LocationId == locationId))
                {
                    summary.SelfDelta.AddResource(token.ResourceType, token.Amount);
                }
            }

            // 过路费支出与对应收款方收益
            foreach (var rec in recipients)
            {
                summary.SelfDelta.GoldVoucher -= 1;
                if (int.TryParse(rec.ReceiverSubjectKey.Replace("player:", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetPid) &&
                    targetPid > 0 && targetPid != selfPlayerId)
                {
                    var impact = new DirectPlayerImpact { TargetPlayerId = targetPid };
                    impact.TargetDelta.GoldVoucher += 1;
                    summary.DirectPlayerImpacts.Add(impact);
                }
            }

            if (session.Purpose == RouteSelectionPurpose.Exploration)
            {
                summary.SelfDelta.PlaceInfluenceCount += 1;
            }
            return summary;
        }

        private void EnumerateCandidateIdSelections(
            GameStateView view,
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            var ids = request.CandidateIds ?? new List<string>();
            if (ids.Count == 0 && request.MinSelections == 0)
            {
                if (request.AllowDecline) AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            // 处理 choice.skip / decline 等显式跳过项与正常单选/多选
            int minSel = Math.Max(0, request.MinSelections);
            int maxSel = Math.Max(minSel, request.MaxSelections);

            if (minSel == 1 && maxSel == 1)
            {
                foreach (string cid in ids)
                {
                    var cmd = CreateBaseAnswerCommand(request, playerId);
                    cmd.OptionIds.Add(cid);
                    string defId = ResolveCandidateDefinitionId(view, request, cid);
                    bool isSkip = cid == "choice.skip" || cid == "decline";
                    output.Add(new BotCandidate
                    {
                        CandidateId = "answer:" + cid,
                        Category = "interaction." + request.Kind,
                        CommandKind = GameCommandKind.AnswerInteraction,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        SourceId = defId,
                        TargetId = cid,
                        OptionIds = new List<string> { cid },
                        MinSelections = 1,
                        MaxSelections = 1,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = request.Kind,
                            SourceDefinitionId = defId,
                            TargetLocationId = LooksLikeLocationId(cid) ? cid : string.Empty,
                            TargetSlotId = cid.Contains(":") ? cid : string.Empty,
                            IsDeclineOrEnd = isSkip,
                            IsOptional = request.AllowDecline || isSkip,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { isSkip ? string.Empty : "candidate:" + request.Kind + ":" + defId }
                        }
                    });
                }
            }
            else
            {
                int count = Math.Min(ids.Count, Math.Max(1, minSel));
                if (count == 0)
                {
                    var emptyCmd = CreateBaseAnswerCommand(request, playerId);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "answer:empty",
                        Category = "interaction." + request.Kind,
                        CommandKind = GameCommandKind.AnswerInteraction,
                        Command = emptyCmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        EffectSummary = new CandidateEffectSummary { IsDeclineOrEnd = true, SourceCategory = request.Kind }
                    });
                }
                else
                {
                    if (minSel == 0)
                    {
                        var emptyCmd = CreateBaseAnswerCommand(request, playerId);
                        output.Add(new BotCandidate
                        {
                            CandidateId = "answer:empty",
                            Category = "interaction." + request.Kind,
                            CommandKind = GameCommandKind.AnswerInteraction,
                            Command = emptyCmd,
                            RequestId = request.InteractionId,
                            RequestKind = request.Kind,
                            MinSelections = minSel,
                            MaxSelections = maxSel,
                            EffectSummary = new CandidateEffectSummary
                            {
                                IsDeclineOrEnd = true,
                                IsOptional = true,
                                SourceCategory = request.Kind,
                                CoverageLevel = ValuationCoverageLevel.Full
                            }
                        });
                    }

                    // 为防止组合爆炸，枚举单个/贪心代表组合（最多 16 个代表性组合，保证涵盖所有单元素与常见组合）
                    var selectable = ids.Where(id => id != "choice.skip" && id != "decline").ToList();
                    if (selectable.Count < count) selectable = new List<string>(ids);

                    var combinations = BuildRepresentativeCombinations(selectable, count, maxCombinations: 16);
                    for (int idx = 0; idx < combinations.Count; idx++)
                    {
                        var combo = combinations[idx];
                        var cmd = CreateBaseAnswerCommand(request, playerId);
                        cmd.OptionIds.AddRange(combo);
                        output.Add(new BotCandidate
                        {
                            CandidateId = $"combo:{idx}:{string.Join(",", combo)}",
                            Category = "interaction." + request.Kind,
                            CommandKind = GameCommandKind.AnswerInteraction,
                            Command = cmd,
                            RequestId = request.InteractionId,
                            RequestKind = request.Kind,
                            OptionIds = combo,
                            MinSelections = minSel,
                            MaxSelections = maxSel,
                            EffectSummary = new CandidateEffectSummary
                            {
                                SourceCategory = request.Kind,
                                SourceDefinitionId = ResolveCandidateDefinitionId(view, request, combo[0]),
                                CoverageLevel = ValuationCoverageLevel.Partial,
                                CoverageGaps = { "multi_select:" + request.Kind }
                            }
                        });
                    }
                }
            }

            if (request.AllowDecline && !ids.Contains("decline"))
            {
                AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
            }
        }

        private static void EnumerateAllocationSequenceCandidates(
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            int total = Math.Max(1, (int)ReadParamInt(request, "totalExecutions", 1));
            var allowEndVal = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "allowEndAction")?.Value;
            bool allowEnd = allowEndVal?.Kind == NormalizedValueKind.Boolean && allowEndVal.BooleanValue;
            var rowsVal = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "rowMaximums")?.Value;

            var rowMax = new Dictionary<string, int>(StringComparer.Ordinal);
            if (rowsVal?.Kind == NormalizedValueKind.Object && rowsVal.Properties != null)
            {
                foreach (var p in rowsVal.Properties)
                {
                    if (p.Value?.Kind == NormalizedValueKind.Integer)
                        rowMax[p.Name] = Math.Max(0, checked((int)p.Value.IntegerValue));
                }
            }

            var optionIds = request.CandidateIds ?? new List<string>();
            var emittedJson = new HashSet<string>(StringComparer.Ordinal);

            void TryEmit(List<string> seq, string submitKind, string label)
            {
                var nv = ItemTransferEffectExecutor.Object(
                    "sequence", ItemTransferEffectExecutor.Strings(seq),
                    "submitKind", NormalizedValue.CreateString(submitKind),
                    "candidateSetId", NormalizedValue.CreateString(request.CandidateSetId ?? string.Empty),
                    "candidateSetVersion", NormalizedValue.CreateInteger(Math.Max(1, request.CandidateSetVersion)));
                string json = AllocationSequenceAnswerJson.Encode(nv);
                if (!emittedJson.Add(json)) return;

                var cmd = CreateBaseAnswerCommand(request, playerId);
                cmd.Parameters[AllocationSequenceAnswerJson.Parameter] = json;
                bool isEnd = submitKind == "end_action" && seq.Count == 0;
                output.Add(new BotCandidate
                {
                    CandidateId = "alloc_seq:" + label,
                    Category = isEnd ? "interaction.decline" : "interaction." + request.Kind,
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    TargetId = seq.Count > 0 ? seq[0] : string.Empty,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        SourceDefinitionId = seq.Count > 0 ? seq[0] : string.Empty,
                        IsDeclineOrEnd = isEnd,
                        IsOptional = allowEnd,
                        CoverageLevel = isEnd ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial,
                        CoverageGaps = isEnd ? new List<string>() : new List<string> { "alloc_seq:" + string.Join(",", seq) }
                    }
                });
            }

            // 为每个有余量的选项生成优先填满策略
            foreach (string primary in optionIds)
            {
                int primaryCap = rowMax.TryGetValue(primary, out int pc) ? pc : total;
                if (primaryCap <= 0) continue;

                var seq = new List<string>(total);
                for (int k = 0; k < primaryCap && seq.Count < total; k++) seq.Add(primary);
                foreach (string other in optionIds)
                {
                    if (other == primary || seq.Count >= total) continue;
                    int otherCap = rowMax.TryGetValue(other, out int oc) ? oc : total;
                    for (int k = 0; k < otherCap && seq.Count < total; k++) seq.Add(other);
                }

                if (seq.Count == total)
                {
                    TryEmit(seq, "confirm", "confirm_" + primary);
                }
                else if (allowEnd && seq.Count > 0)
                {
                    TryEmit(seq, "end_action", "partial_end_" + primary);
                }
            }

            // 轮转交替执行方案
            if (optionIds.Count > 1)
            {
                var used = new Dictionary<string, int>(StringComparer.Ordinal);
                var alt = new List<string>(total);
                bool added = true;
                while (alt.Count < total && added)
                {
                    added = false;
                    foreach (string opt in optionIds)
                    {
                        if (alt.Count >= total) break;
                        int cap = rowMax.TryGetValue(opt, out int c) ? c : total;
                        used.TryGetValue(opt, out int cur);
                        if (cur < cap)
                        {
                            alt.Add(opt);
                            used[opt] = cur + 1;
                            added = true;
                        }
                    }
                }
                if (alt.Count == total) TryEmit(alt, "confirm", "confirm_interleaved");
                else if (allowEnd && alt.Count > 0) TryEmit(alt, "end_action", "partial_end_interleaved");
            }

            if (allowEnd)
            {
                TryEmit(new List<string>(), "end_action", "end_empty");
            }
        }

        private static void EnumerateBoundedResourceAllocations(
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            var min = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "minAmount")?.Value;
            var max = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "maxAmount")?.Value;
            var rows = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "rowMaximums")?.Value;
            if (min?.Kind != NormalizedValueKind.Integer || max?.Kind != NormalizedValueKind.Integer || rows?.Kind != NormalizedValueKind.Object)
                return;

            var limits = rows.Properties
                .Where(p => p.Value?.Kind == NormalizedValueKind.Integer)
                .ToDictionary(p => p.Name, p => checked((int)p.Value.IntegerValue), StringComparer.Ordinal);

            int minAmt = checked((int)min.IntegerValue);
            int maxAmt = checked((int)max.IntegerValue);

            var targets = new HashSet<int> { minAmt, maxAmt };
            foreach (int total in targets.OrderBy(t => t))
            {
                // 生成两种偏好分配：优先高价/低价或按行顺序
                foreach (bool reverse in new[] { false, true })
                {
                    var order = reverse ? request.CandidateIds.AsEnumerable().Reverse() : request.CandidateIds;
                    int remaining = total;
                    var parts = new Dictionary<string, int>(StringComparer.Ordinal);
                    var cost = new AssetDelta();
                    foreach (string id in order)
                    {
                        int limit = limits.TryGetValue(id, out int l) ? l : 0;
                        int take = Math.Min(remaining, limit);
                        remaining -= take;
                        parts[id] = take;
                        if (Enum.TryParse(id, out ResourceType rt)) cost.AddResource(rt, take);
                    }
                    if (remaining != 0) continue;

                    string encoded = string.Join(",", request.CandidateIds.Select(id => id + "=" + (parts.TryGetValue(id, out int v) ? v : 0).ToString(CultureInfo.InvariantCulture)));
                    if (!ResourceAllocationAnswer.TryParseBounded(encoded, request.CandidateIds, minAmt, maxAmt, limits, out _, out _))
                        continue;

                    if (output.Any(c => c.CandidateId == "alloc:" + encoded)) continue;
                    var cmd = CreateBaseAnswerCommand(request, playerId);
                    cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = encoded;
                    output.Add(new BotCandidate
                    {
                        CandidateId = "alloc:" + encoded,
                        Category = "interaction.bounded_resource_allocation",
                        CommandKind = GameCommandKind.AnswerInteraction,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        KnownCost = cost,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = request.Kind,
                            SelfDelta = NegateDelta(cost),
                            CoverageLevel = ValuationCoverageLevel.Full
                        }
                    });
                }
            }
        }

        private static void EnumerateFixedResourceAllocations(
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            string totalEntry = request.CandidateIds.FirstOrDefault(id => id.StartsWith("total:", StringComparison.Ordinal));
            if (totalEntry == null || !int.TryParse(totalEntry.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out int total))
                return;
            var resourceNames = request.CandidateIds.Where(id => !id.StartsWith("total:", StringComparison.Ordinal)).ToList();
            foreach (string res in resourceNames)
            {
                string encoded = res + "=" + total.ToString(CultureInfo.InvariantCulture);
                if (!ResourceAllocationAnswer.TryParse(encoded, resourceNames, total, out _, out _))
                    continue;
                var delta = new AssetDelta();
                if (Enum.TryParse(res, out ResourceType rt)) delta.AddResource(rt, total);
                var cmd = CreateBaseAnswerCommand(request, playerId);
                cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = encoded;
                output.Add(new BotCandidate
                {
                    CandidateId = "gain_alloc:" + encoded,
                    Category = "interaction.resource_allocation",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        SelfDelta = delta,
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }
        }

        private void EnumerateActionRoundCandidates(
            GameStateView view,
            BotObservation observation,
            int playerId,
            List<BotCandidate> output)
        {
            var clientState = CreateClientState(view);

            // A. 宣告城市样式（免费/即时收益）
            var matcher = new CityStylePatternMatcher();
            var declarationService = new DeclareCityStyleService();
            foreach (string styleItemId in clientState.Decks.CityStyleSupply)
            {
                var def = CityStyleDatabase.Get(clientState, styleItemId);
                if (def == null) continue;
                var match = matcher.Match(clientState, playerId, def);
                if (!match.Succeeded || !declarationService.Validate(clientState, playerId, styleItemId, match.UsedCityBoardSlotIndexes).IsValid)
                    continue;
                var cmd = new GameCommand
                {
                    PlayerId = playerId,
                    Kind = GameCommandKind.DeclareCityStyle,
                    Parameters = new Dictionary<string, string>
                    {
                        ["cityStyleId"] = styleItemId,
                        ["usedCityBoardSlotIndexes"] = string.Join(",", match.UsedCityBoardSlotIndexes)
                    }
                };
                TagBotActor(cmd);
                output.Add(new BotCandidate
                {
                    CandidateId = "declare_style:" + styleItemId,
                    Category = "declare_city_style",
                    CommandKind = GameCommandKind.DeclareCityStyle,
                    Command = cmd,
                    TargetId = styleItemId,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "declare_city_style",
                        CityStyleId = styleItemId,
                        SelfDelta = new AssetDelta { Score = def.Score },
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }

            // B. 特殊行动（仅旧目录模式通过 SpecialActionOptionQueryService 枚举；新能力目录已统一走 AbilityActions）
            var influenceQuery = new InfluenceService(mapQuery);
            var travelCost = new TravelCostService(mapQuery);
            if (!view.HasAbilityActionCatalog)
            {
                var movementQuery = new CityMovementService(mapQuery, influenceQuery, travelCost);
                var specialQuery = new SpecialActionOptionQueryService(mapQuery, influenceQuery, movementQuery, new SpecialActionLifecycleService());
                foreach (var sp in specialQuery.Query(clientState, playerId).Options.Where(o => o.CanUse))
                {
                    var cmd = new GameCommand
                    {
                        PlayerId = playerId,
                        Kind = GameCommandKind.UseSpecialAction,
                        Parameters = new Dictionary<string, string>
                        {
                            ["specialActionId"] = sp.SpecialActionId,
                            ["declarationMarkerId"] = sp.DeclarationMarkerId
                        }
                    };
                    TagBotActor(cmd);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "special_action:" + sp.SpecialActionId,
                        Category = "use_special_action",
                        CommandKind = GameCommandKind.UseSpecialAction,
                        Command = cmd,
                        SourceId = sp.SpecialActionId,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "special_action",
                            SourceDefinitionId = sp.SpecialActionId,
                            ConsumesMainAction = true,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { "special_action:" + sp.SpecialActionId }
                        }
                    });
                }
            }

            // C. 建设设施（公开供应区）
            var buildService = new BuildFacilityService();
            var supplyIds = YC.Domain.Items.ItemZoneLegacyProjection.IsActive(clientState)
                ? FacilityLayerQuery.Supply(clientState).Select(s => s.TopItemId).Where(id => !string.IsNullOrEmpty(id)).ToList()
                : clientState.Decks.FacilitySupply.ToList();
            buildService.WithReadOnlyQuery(clientState, playerId, supplyIds.ToArray(), q =>
            {
                foreach (string facilityItemId in supplyIds)
                {
                    if (!q.ValidateFacility(facilityItemId).IsValid) continue;
                    string defId = ResolveItemDefinitionId(view, facilityItemId);
                    FacilityCardDatabase.TryGet(clientState, facilityItemId, out var facilityDef);

                    foreach (string payMode in new[] { BuildFacilityService.PaymentModeResources, BuildFacilityService.PaymentModeGold })
                    {
                        if (!q.ValidatePaymentMode(facilityItemId, payMode).IsValid) continue;
                        var costDelta = new AssetDelta();
                        if (facilityDef != null)
                        {
                            if (payMode == BuildFacilityService.PaymentModeGold)
                            {
                                costDelta.GoldVoucher = facilityDef.GoldVoucherCost;
                            }
                            else
                            {
                                foreach (var kv in facilityDef.ResourceCost.Enumerate())
                                    costDelta.AddResource(kv.Key, kv.Value);
                            }
                        }

                        for (int slot = 0; slot < BuildFacilityService.CityBoardSlotCount; slot++)
                        {
                            if (!q.ValidateCityBoardSlot(facilityItemId, slot).IsValid) continue;
                            var cmd = new GameCommand
                            {
                                PlayerId = playerId,
                                Kind = GameCommandKind.BuildFacility,
                                Parameters = new Dictionary<string, string>
                                {
                                    ["facilityId"] = facilityItemId,
                                    ["cityBoardSlotIndex"] = slot.ToString(CultureInfo.InvariantCulture),
                                    [BuildFacilityCommandHandler.PaymentModeParameter] = payMode
                                }
                            };
                            TagBotActor(cmd);
                            var selfDelta = NegateDelta(costDelta);
                            selfDelta.Score += facilityDef?.Score ?? 0;
                            selfDelta.BuildFacilityCount = 1;
                            output.Add(new BotCandidate
                            {
                                CandidateId = $"build:{facilityItemId}:{payMode}:{slot}",
                                Category = "build_facility",
                                CommandKind = GameCommandKind.BuildFacility,
                                Command = cmd,
                                SourceId = facilityItemId,
                                TargetId = slot.ToString(CultureInfo.InvariantCulture),
                                KnownCost = costDelta,
                                EffectSummary = new CandidateEffectSummary
                                {
                                    SourceCategory = "build_facility",
                                    SourceDefinitionId = defId,
                                    FacilityDefinitionId = defId,
                                    CityBoardSlotIndex = slot,
                                    SelfDelta = selfDelta,
                                    ConsumesMainAction = true,
                                    CoverageLevel = facilityDef != null ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial
                                }
                            });
                        }
                    }
                }
                return 0;
            });

            // D. 使用角色牌（仅旧目录模式下使用 UseCharacterCard；新能力目录已迁移至 AbilityActions）
            int actionSeq = CharacterLifecycleService.GetActionRoundSequence(clientState);
            if (!view.HasAbilityActionCatalog)
            {
                var cancelled = new HashSet<string>(
                    view.CharacterUses
                        .Where(u => u.ExecutingPlayerId == playerId && u.ActionRoundSequence == actionSeq && u.SelectionCancelled && !u.SourceConsumed && u.CompletedModes.Count == 0)
                        .Select(u => u.CardInstanceId),
                    StringComparer.Ordinal);
                foreach (var c in view.Characters.Where(c => c.ControllerPlayerId == playerId && c.CanUse && !cancelled.Contains(c.ItemId)))
                {
                    string defId = ResolveItemDefinitionId(view, c.ItemId);
                    var cmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.UseCharacterCard };
                    cmd.Parameters["cardId"] = c.ItemId;
                    TagBotActor(cmd);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "character:" + c.ItemId,
                        Category = "use_character",
                        CommandKind = GameCommandKind.UseCharacterCard,
                        Command = cmd,
                        SourceId = c.ItemId,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "use_character",
                            SourceDefinitionId = defId,
                            ConsumesMainAction = true,
                            CoverageLevel = ValuationCoverageLevel.Partial,
                            CoverageGaps = { "character_card:" + defId }
                        }
                    });
                }
            }

            // E. 可用的通用能力动作（AbilityActions：含企业升级、企业特效、设施/企业家主动技能等）
            foreach (var ability in observation.AbilityActions)
            {
                var cmd = AbilityActionCommand.Create(playerId, ability);
                TagBotActor(cmd);
                output.Add(new BotCandidate
                {
                    CandidateId = "ability:" + ability.OptionId,
                    Category = "ability_action",
                    CommandKind = GameCommandKind.InvokeSettlementOption,
                    Command = cmd,
                    SourceId = ability.SourceRef?.DefinitionId ?? string.Empty,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "ability_action:" + (ability.EntryKind ?? string.Empty),
                        SourceDefinitionId = ability.SourceRef?.DefinitionId ?? string.Empty,
                        ConsumesMainAction = string.Equals(ability.EntryKind, "main_action", StringComparison.OrdinalIgnoreCase),
                        CoverageLevel = ValuationCoverageLevel.Partial,
                        CoverageGaps = { "ability_action:" + (ability.SourceRef?.AbilityId ?? ability.OptionId) }
                    }
                });
            }

            // F. 移动城市（基于本人可见投影的纯只读合法性预筛，权威规则与特殊来源由 Host 提交核验）
            string selfCityLoc = observation.Self.CityLocationId;
            if (!string.IsNullOrEmpty(selfCityLoc) && !observation.Self.HasMovedCityThisRound)
            {
                int moveBaseCost = travelCost.GetCityMoveBaseCost().OriginiumShard;
                if ((observation.Self.Resources?.OriginiumShard ?? 0) >= moveBaseCost)
                {
                    var openLocs = new HashSet<string>(view.Map?.OpenLocationIds ?? new List<string>(), StringComparer.Ordinal);
                    var otherCities = new HashSet<string>(
                        view.Players.Where(p => p.PlayerId != playerId && !string.IsNullOrEmpty(p.CityLocationId)).Select(p => p.CityLocationId),
                        StringComparer.Ordinal);
                    foreach (var adj in mapQuery.GetAdjacentLocations(selfCityLoc))
                    {
                        if (!adj.CanDockCity || !openLocs.Contains(adj.LocationId) || otherCities.Contains(adj.LocationId)) continue;
                        if (RedZoneAccessRule.IsClosed(clientState, mapQuery.Map, adj)) continue;
                        string routeId = string.Empty;
                        try { routeId = mapQuery.FindRoute(selfCityLoc, adj.LocationId).RouteId; }
                        catch (ArgumentException) { }

                        var cmd = new GameCommand
                        {
                            PlayerId = playerId,
                            Kind = GameCommandKind.MoveCity,
                            TargetId = adj.LocationId
                        };
                        TagBotActor(cmd);
                        output.Add(new BotCandidate
                        {
                            CandidateId = "move_city:" + adj.LocationId,
                            Category = "move_city",
                            CommandKind = GameCommandKind.MoveCity,
                            Command = cmd,
                            TargetId = adj.LocationId,
                            KnownCost = new AssetDelta { OriginiumShard = moveBaseCost },
                            EffectSummary = new CandidateEffectSummary
                            {
                                SourceCategory = "move_city",
                                TargetLocationId = adj.LocationId,
                                TargetRouteId = routeId,
                                SelfDelta = new AssetDelta { OriginiumShard = -moveBaseCost },
                                ConsumesMainAction = true,
                                CoverageLevel = ValuationCoverageLevel.Partial,
                                CoverageGaps = { "move_city_event_unknown" }
                            }
                        });
                    }
                }
            }

            // G. 探索地点（预选路探索，枚举最经济可达落点）
            var routeService = new RouteResourceSelectionService(mapQuery);
            if (routeService.TryCreateExplorationPreview(clientState, playerId, out var expSession, out var expDraft, out _).IsValid)
            {
                var eligible = RouteResourceSelectionEffectExecutor.GetSelectableLocations(clientState, expSession, mapQuery)
                    .Where(id => expSession.SelectableLocationUpperBound.Contains(id)).ToArray();
                var routes = new List<string>();
                var recipients = new List<RouteRecipientChoice>();
                var seenExp = new HashSet<string>(StringComparer.Ordinal);
                for (int expansion = 0; expansion <= 2; expansion++)
                {
                    var d = expDraft.WithSelection(routes, Array.Empty<string>(), recipients);
                    var proj = routeService.Query(clientState, expSession, d, eligible);
                    foreach (var loc in proj.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                    {
                        if (!loc.IsReachableInOriginalDraft || !seenExp.Add(loc.LocationId)) continue;
                        var sel = expDraft.WithSelection(routes, new[] { loc.LocationId }, recipients);
                        var selProj = routeService.Query(clientState, expSession, sel, eligible);
                        if (!selProj.Validation.IsValid || selProj.Preview == null || !selProj.Preview.FinalizationValidation.IsValid)
                            continue;
                        var cmd = new GameCommand
                        {
                            PlayerId = playerId,
                            Kind = GameCommandKind.ExploreLocation,
                            TargetId = loc.LocationId
                        };
                        if (routes.Count > 0) cmd.Parameters[ExploreLocationCommandHandler.RouteIdsParameter] = string.Join(",", routes);
                        if (recipients.Count > 0)
                        {
                            cmd.Parameters[ExploreLocationCommandHandler.PaymentRecipientsParameter] =
                                string.Join(";", recipients.Select(r => r.RouteId + "=" + r.ReceiverSubjectKey));
                        }
                        TagBotActor(cmd);

                        var cost = new AssetDelta { GoldVoucher = recipients.Count };
                        var summary = BuildRouteSelectionSummary(view, clientState, expSession, loc.LocationId, recipients, playerId);
                        summary.SourceCategory = "explore_location";
                        summary.ConsumesMainAction = true;
                        output.Add(new BotCandidate
                        {
                            CandidateId = "explore:" + loc.LocationId,
                            Category = "explore_location",
                            CommandKind = GameCommandKind.ExploreLocation,
                            Command = cmd,
                            TargetId = loc.LocationId,
                            KnownCost = cost,
                            EffectSummary = summary
                        });
                    }
                    var nextRoute = (proj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                        .FirstOrDefault(r => r.IsFrontier && r.FreeReason == RouteFreeReason.None && r.CanAffordIfCharged &&
                                             !routes.Contains(r.RouteId) && r.EligibleRecipients.Count > 0);
                    if (nextRoute == null) break;
                    routes.Add(nextRoute.RouteId);
                    recipients.Add(new RouteRecipientChoice(nextRoute.RouteId, nextRoute.EligibleRecipients[0].SubjectKey));
                }
            }

            // H. 调度影响力（移动已有影响力）
            foreach (var inf in clientState.Map.Influences.Where(i => i.PlayerId == playerId))
            {
                string stableId = InfluenceIdentity.GetStableId(clientState, inf);
                foreach (string targetSlot in influenceQuery.GetLegalMovementSlotIds(clientState, stableId))
                {
                    if (!influenceQuery.CanMoveAtomically(clientState, playerId, new[] { new InfluenceMoveRequest(stableId, targetSlot) }).IsValid)
                        continue;
                    var cmd = new GameCommand
                    {
                        PlayerId = playerId,
                        Kind = GameCommandKind.DispatchInfluence,
                        SourceId = stableId,
                        TargetId = targetSlot
                    };
                    TagBotActor(cmd);
                    output.Add(new BotCandidate
                    {
                        CandidateId = $"dispatch:{stableId}->{targetSlot}",
                        Category = "dispatch_influence",
                        CommandKind = GameCommandKind.DispatchInfluence,
                        Command = cmd,
                        SourceId = stableId,
                        TargetId = targetSlot,
                        EffectSummary = new CandidateEffectSummary
                        {
                            SourceCategory = "dispatch_influence",
                            TargetSlotId = targetSlot,
                            SelfDelta = new AssetDelta { MoveInfluenceCount = 1 },
                            ConsumesMainAction = true,
                            CoverageLevel = ValuationCoverageLevel.Full
                        }
                    });
                }
            }

            // I. 部署影响力（放置影响力到空位）
            foreach (string slot in influenceQuery.GetLegalPlacementSlotIds(clientState, playerId))
            {
                var cmd = new GameCommand
                {
                    PlayerId = playerId,
                    Kind = GameCommandKind.DeployInfluence,
                    TargetId = slot
                };
                TagBotActor(cmd);
                output.Add(new BotCandidate
                {
                    CandidateId = "deploy:" + slot,
                    Category = "deploy_influence",
                    CommandKind = GameCommandKind.DeployInfluence,
                    Command = cmd,
                    TargetId = slot,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "deploy_influence",
                        TargetSlotId = slot,
                        SelfDelta = new AssetDelta { PlaceInfluenceCount = 1 },
                        ConsumesMainAction = true,
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }
        }

        private static void AddBooleanOrDeclineAnswer(
            InteractionView request,
            int playerId,
            string answerValue,
            string label,
            List<BotCandidate> output)
        {
            var cmd = CreateBaseAnswerCommand(request, playerId);
            cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = answerValue;
            bool isDecline = string.Equals(answerValue, "false", StringComparison.OrdinalIgnoreCase);
            output.Add(new BotCandidate
            {
                CandidateId = $"{label}:{request.InteractionId}",
                Category = isDecline ? "interaction.decline" : "interaction.accept",
                CommandKind = GameCommandKind.AnswerInteraction,
                Command = cmd,
                RequestId = request.InteractionId,
                RequestKind = request.Kind,
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = request.Kind,
                    IsDeclineOrEnd = isDecline,
                    IsOptional = isDecline,
                    CoverageLevel = isDecline ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial,
                    CoverageGaps = isDecline ? new List<string>() : new List<string> { "boolean_accept:" + request.Kind }
                }
            });
        }

        private static GameCommand CreateBaseAnswerCommand(InteractionView request, int playerId)
        {
            var cmd = new GameCommand
            {
                PlayerId = playerId,
                Kind = GameCommandKind.AnswerInteraction
            };
            cmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = request.InteractionId;
            cmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] =
                request.StateRevision.ToString(CultureInfo.InvariantCulture);
            TagBotActor(cmd);
            return cmd;
        }

        public static void TagBotActor(GameCommand cmd)
        {
            if (cmd == null) return;
            // 不往规则层注入干扰参数；由会话外部调用者或录像层识别 Bot
        }

        private static long ReadParamInt(InteractionView request, string key, long fallback)
        {
            var val = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == key)?.Value;
            return val?.Kind == NormalizedValueKind.Integer ? val.IntegerValue : fallback;
        }

        public static string ResolveCandidateDefinitionId(GameStateView view, InteractionView request, string candidateId)
        {
            if (request.Kind == "event_card.option" && request.CandidateIds.Contains(candidateId)) return candidateId;
            var item = view.ItemZones?.Items?.FirstOrDefault(i => i.ItemId == candidateId);
            if (item != null) return item.DefinitionId;
            int index = request.CandidateIds.IndexOf(candidateId);
            var values = request.PromptParameters?.Properties.FirstOrDefault(v => v.Name == "candidateDefinitionIds")?.Value;
            return index >= 0 && values?.Kind == NormalizedValueKind.Array && index < values.Items.Count &&
                   values.Items[index]?.Kind == NormalizedValueKind.String
                ? values.Items[index].StringValue
                : string.Empty;
        }

        private static string ResolveItemDefinitionId(GameStateView view, string itemId)
        {
            return view.ItemZones?.Items?.FirstOrDefault(i => i.ItemId == itemId)?.DefinitionId ?? itemId;
        }

        private static bool LooksLikeLocationId(string id)
        {
            return !string.IsNullOrEmpty(id) && id.Length >= 3 && char.IsLetter(id[0]) && id.Contains("-");
        }

        private static AssetDelta TryParsePaymentChoiceDelta(string candidateId)
        {
            var delta = new AssetDelta();
            if (string.IsNullOrEmpty(candidateId) || !candidateId.StartsWith("pay|", StringComparison.Ordinal))
                return delta;
            var parts = candidateId.Split('|');
            if (parts.Length >= 6 &&
                int.TryParse(parts[1], out int originium) &&
                int.TryParse(parts[2], out int iron) &&
                int.TryParse(parts[3], out int shard) &&
                int.TryParse(parts[4], out int gold) &&
                int.TryParse(parts[5], out int pure))
            {
                delta.Originium = originium;
                delta.Iron = iron;
                delta.OriginiumShard = shard;
                delta.GoldVoucher = gold;
                delta.PureOriginium = pure;
            }
            return delta;
        }

        private static AssetDelta NegateDelta(AssetDelta source)
        {
            if (source == null) return new AssetDelta();
            return new AssetDelta
            {
                Originium = -source.Originium,
                OriginiumShard = -source.OriginiumShard,
                Iron = -source.Iron,
                PureOriginium = -source.PureOriginium,
                GoldVoucher = -source.GoldVoucher,
                Score = -source.Score
            };
        }

        private static List<List<string>> BuildRepresentativeCombinations(IReadOnlyList<string> pool, int count, int maxCombinations)
        {
            var combos = new List<List<string>>();
            if (count <= 0 || pool.Count < count) return combos;
            if (count == 1)
            {
                foreach (var id in pool.Take(maxCombinations))
                    combos.Add(new List<string> { id });
                return combos;
            }

            void Search(int start, List<string> current)
            {
                if (combos.Count >= maxCombinations) return;
                if (current.Count == count)
                {
                    combos.Add(new List<string>(current));
                    return;
                }
                for (int i = start; i < pool.Count && combos.Count < maxCombinations; i++)
                {
                    current.Add(pool[i]);
                    Search(i + 1, current);
                    current.RemoveAt(current.Count - 1);
                }
            }

            Search(0, new List<string>());
            return combos;
        }
    }
}
