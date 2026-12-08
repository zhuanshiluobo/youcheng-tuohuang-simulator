using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using YC.AI.Contracts;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Commands;
using YC.Domain.Economy;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Presentation;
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
        private readonly IGameplayTextCatalog textCatalog;
        private readonly EffectRegistry effectRegistry;
        private readonly ValueProfileService defaultValueProfile = new ValueProfileService();
        private readonly OneStepCityStyleEvaluator styleEvaluator = new OneStepCityStyleEvaluator();
        private ValueProfileService activeValueProfile;
        private StrategicContext activeStrategicContext;
        private ValueProfileService cachedEnterpriseLevelProfile;
        private readonly Dictionary<(string EntDefId, int Level, int Round, bool LowSupply), (double Val, bool IsSpec, bool IsRew)> enterpriseLevelEvalCache =
            new Dictionary<(string, int, int, bool), (double, bool, bool)>();
        private int cachedEntStatePlayerId = -1;
        private long cachedEntStateRevision = -1;
        private List<(string ItemId, string DefId, int Level)> cachedPlayerEnterpriseStates;
        private double cachedUpgradeProgDelta1 = double.NaN;
        private double cachedUpgradeProgDelta2 = double.NaN;
        private bool? cachedHasSpecialTrigger;
        private readonly Dictionary<string, (EventCardDefinition Card, EventCardChoice Choice, int Index)> eventOptionIndex;
        private static readonly Dictionary<string, CandidateEffectSummary> LuaValuationByContentId = BuildLuaValuationIndex();

        private static Dictionary<string, CandidateEffectSummary> BuildLuaValuationIndex()
        {
            var dict = new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
            foreach (var b in LuaCardValuationRegistry.BuildBuiltinBindings())
            {
                if (b != null && !string.IsNullOrEmpty(b.ContentId) && b.StaticSummary != null)
                    dict[b.ContentId] = b.StaticSummary;
            }
            return dict;
        }

        public BotCandidateAdapter(
            IMapQueryService mapQuery,
            GameContentDefinitions publicDefinitions = null,
            IGameplayTextCatalog textCatalog = null,
            EffectRegistry effectRegistry = null)
        {
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.publicDefinitions = publicDefinitions ?? new GameContentDefinitions();
            this.textCatalog = textCatalog;
            this.effectRegistry = effectRegistry;
            activeValueProfile = defaultValueProfile;
            eventOptionIndex = BuildEventOptionIndex(this.publicDefinitions);
        }

        private static Dictionary<string, (EventCardDefinition Card, EventCardChoice Choice, int Index)> BuildEventOptionIndex(GameContentDefinitions defs)
        {
            var map = new Dictionary<string, (EventCardDefinition, EventCardChoice, int)>(StringComparer.Ordinal);
            if (defs?.Events == null) return map;
            foreach (var ev in defs.Events)
            {
                if (ev == null || string.IsNullOrEmpty(ev.CardId)) continue;
                if (ev.Choices != null)
                {
                    for (int i = 0; i < ev.Choices.Count; i++)
                    {
                        var ch = ev.Choices[i];
                        if (ch == null || string.IsNullOrEmpty(ch.ChoiceId)) continue;
                        try
                        {
                            string stableChoiceId = EventCardOptionIdFactory.CreateChoice(ev.CardId, ch.ChoiceId);
                            map[stableChoiceId] = (ev, ch, i);
                        }
                        catch (ArgumentException) { }
                        map[EventCardOptionIdFactory.Create(ev.CardId, i)] = (ev, ch, i);
                    }
                }
                int legacyCount = Math.Max(ev.ChoiceRewards?.Count ?? 0, ev.ChoiceDescriptions?.Count ?? 0);
                for (int i = 0; i < legacyCount; i++)
                {
                    string legacyId = EventCardOptionIdFactory.Create(ev.CardId, i);
                    if (!map.ContainsKey(legacyId))
                        map[legacyId] = (ev, null, i);
                }
            }
            return map;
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
            bool allowOptionalInsertions = true,
            ValueProfileService valueProfileService = null,
            StrategicContext strategicContext = null)
        {
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            activeValueProfile = valueProfileService ?? defaultValueProfile;
            if (!ReferenceEquals(cachedEnterpriseLevelProfile, activeValueProfile))
            {
                enterpriseLevelEvalCache.Clear();
                cachedEnterpriseLevelProfile = activeValueProfile;
            }
            activeStrategicContext = strategicContext;
            cachedEntStatePlayerId = -1;
            cachedEntStateRevision = -1;
            cachedPlayerEnterpriseStates = null;
            cachedUpgradeProgDelta1 = double.NaN;
            cachedUpgradeProgDelta2 = double.NaN;
            cachedHasSpecialTrigger = null;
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
                    var optSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "settlement_option",
                        SourceDefinitionId = opt.SourceDefinitionId ?? string.Empty,
                        IsOptional = opt.CanDeclineWholeEffect,
                        CoverageLevel = ValuationCoverageLevel.Partial,
                        CoverageGaps = { "settlement_option:" + opt.LocalId }
                    };
                    EnrichSettlementOptionSummary(view, playerId, opt, activeRequest: null, optSummary, isOptionalInsertion: false);
                    result.Add(new BotCandidate
                    {
                        CandidateId = "settlement:" + opt.OptionId,
                        Category = "settlement.option",
                        CommandKind = cmd.Kind,
                        Command = cmd,
                        SourceId = opt.SourceDefinitionId ?? string.Empty,
                        EffectSummary = optSummary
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
                    // 主行动完成后仍可免费宣告刚达成的城市样式或执行不耗主行动的快速能力，否则正常结束回合
                    var postClientState = CreateClientState(view);
                    EnumerateDeclareCityStyleCandidates(postClientState, playerId, result);
                    EnumerateAbilityActionCandidates(observation, playerId, quickOnly: true, result);

                    var endCmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.EndAction };
                    TagBotActor(endCmd);
                    result.Add(new BotCandidate
                    {
                        CandidateId = "end_action:turn",
                        Category = "end_action",
                        CommandKind = GameCommandKind.EndAction,
                        Command = endCmd,
                        EffectSummary = new CandidateEffectSummary { IsDeclineOrEnd = true, SourceCategory = "end_action", CoverageLevel = ValuationCoverageLevel.Full }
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
            if (allowOptionalInsertions && request.AnswerSchema != "boolean_accept")
            {
                foreach (var ins in observation.SettlementOptions.Where(o =>
                    o.EntryKind == "optional_insertion" && o.InteractionId == request.InteractionId))
                {
                    var cmd = EffectInteractionCommands.InvokeSettlementOption(playerId, ins.OptionId, ins.TargetUseId, ins.StateRevision);
                    TagBotActor(cmd);
                    var insSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "settlement_insertion",
                        SourceDefinitionId = ins.SourceDefinitionId ?? string.Empty,
                        IsOptional = true,
                        CoverageLevel = ValuationCoverageLevel.Partial,
                        CoverageGaps = { "settlement_insertion_option:" + ins.LocalId }
                    };
                    EnrichSettlementOptionSummary(view, playerId, ins, activeRequest: request, insSummary, isOptionalInsertion: true);
                    result.Add(new BotCandidate
                    {
                        CandidateId = "insertion:" + ins.OptionId,
                        Category = "settlement.optional_insertion",
                        CommandKind = cmd.Kind,
                        Command = cmd,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        SourceId = ins.SourceDefinitionId ?? string.Empty,
                        EffectSummary = insSummary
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
            // V2 合计支付草稿（PromptParameters 含 paymentDemand）或 V1 中草稿已选中为当前 candidateId 时，直接 AnswerInteraction 确认支付；
            // 仅 V1 尚未选中该草稿时，发 PreparePaymentDraft(select_cost) 选定草稿，避免 payment_draft_context_invalid 拒收。
            if (request.Kind == ResourcePaymentChoiceEffectExecutor.InteractionTypeId)
            {
                bool isV2TotalDraft = request.PromptParameters?.Properties != null &&
                                      request.PromptParameters.Properties.Any(p => p.Name == "paymentDemand");
                string currentDraftCandidateId = request.PromptParameters?.Properties
                    ?.FirstOrDefault(p => p.Name == "paymentDraft")?.Value?.Properties
                    ?.FirstOrDefault(p => p.Name == "candidateId")?.Value?.StringValue ?? string.Empty;

                foreach (string candidateId in request.CandidateIds)
                {
                    bool confirmDirectly = isV2TotalDraft ||
                                           (!string.IsNullOrEmpty(currentDraftCandidateId) &&
                                            string.Equals(currentDraftCandidateId, candidateId, StringComparison.Ordinal));
                    GameCommand cmd;
                    if (confirmDirectly)
                    {
                        cmd = CreateBaseAnswerCommand(request, playerId);
                        cmd.OptionIds.Add(candidateId);
                    }
                    else
                    {
                        cmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.PreparePaymentDraft };
                        cmd.Parameters["operation"] = "select_cost";
                        cmd.Parameters["ownerEffectId"] = request.OwnerEffectId;
                        cmd.Parameters["interactionId"] = request.InteractionId;
                        cmd.Parameters["candidateId"] = candidateId;
                        cmd.Parameters["expectedRevision"] = request.StateRevision.ToString(CultureInfo.InvariantCulture);
                        TagBotActor(cmd);
                    }

                    var costDelta = TryParsePaymentChoiceDelta(candidateId);
                    output.Add(new BotCandidate
                    {
                        CandidateId = "payment_choice:" + candidateId,
                        Category = "payment.choice",
                        CommandKind = cmd.Kind,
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

            // 特例 2b：常规付费效果建设选牌（facility.build.normal 必须通过 PreparePaymentDraft prepare_effect_build 发起付款准备，禁止直接 AnswerInteraction）
            if (request.Kind == FacilitySelectionEffectExecutor.NormalBuildInteractionType)
            {
                EnumerateNormalEffectBuildCandidates(view, request, playerId, output);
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
                string amountKind = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "amountKind")?.Value?.StringValue ?? string.Empty;
                bool preferLower = amountKind.IndexOf("pay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   amountKind.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   amountKind.IndexOf("remove", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   amountKind.IndexOf("cost", StringComparison.OrdinalIgnoreCase) >= 0;

                var amounts = new HashSet<long> { minVal, maxVal };
                if (maxVal - minVal <= 6)
                {
                    for (long v = minVal; v <= maxVal; v++) amounts.Add(v);
                }
                else if (maxVal > minVal + 1)
                {
                    amounts.Add((minVal + maxVal) / 2);
                }
                foreach (long amount in amounts.OrderBy(a => a))
                {
                    var cmd = CreateBaseAnswerCommand(request, playerId);
                    cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = amount.ToString(CultureInfo.InvariantCulture);
                    double dirBonus = maxVal > minVal
                        ? (preferLower ? (maxVal - amount) * 1.5 : (amount - minVal) * 1.5)
                        : 0.0;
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
                            MechanismScoreBonus = dirBonus,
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
                EnumerateAllocationSequenceCandidates(view, request, playerId, output);
                return;
            }

            // 特例 5：有界资源替代分配 bounded_resource_allocation
            if (request.AnswerSchema == ResourceAllocationAnswer.BoundedAnswerSchema)
            {
                EnumerateBoundedResourceAllocations(view, request, playerId, output);
                if (request.AllowDecline) AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                return;
            }

            // 特例 6：固定总量资源分配 resource_allocation
            if (request.AnswerSchema == "resource_allocation")
            {
                EnumerateFixedResourceAllocations(view, request, playerId, output);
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
                if (session.Purpose != RouteSelectionPurpose.Exploration || session.MaximumLocations > 1)
                {
                    EnumerateMultiLocationCollectionBundles(view, clientState, service, session, binding, request, eligible, commit, playerId, output);
                }
                else
                {
                    EnumerateSingleLocationRouteTargets(view, clientState, service, session, binding, request, eligible, commit, playerId, output);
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

        private static RouteRecipient SelectBestTollRecipient(
            GameStateView view,
            int selfPlayerId,
            RouteSelectionRouteOption route,
            Func<RouteRecipient, bool> isLegal = null)
        {
            if (route?.EligibleRecipients == null || route.EligibleRecipients.Count == 0) return null;
            RouteRecipient best = null;
            int bestScore = int.MaxValue;
            foreach (var rec in route.EligibleRecipients)
            {
                if (rec == null || (isLegal != null && !isLegal(rec))) continue;
                if (string.Equals(rec.SubjectKey, "bank", StringComparison.OrdinalIgnoreCase))
                    return rec;
                int oppScore = int.MaxValue - 1;
                if (!string.IsNullOrEmpty(rec.SubjectKey) &&
                    rec.SubjectKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(rec.SubjectKey.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) &&
                    pid != selfPlayerId)
                {
                    var pl = view?.Players?.FirstOrDefault(p => p.PlayerId == pid);
                    oppScore = pl?.Score ?? 0;
                }
                if (best == null || oppScore < bestScore)
                {
                    best = rec;
                    bestScore = oppScore;
                }
            }
            return best;
        }

        private void EnumerateMultiLocationCollectionBundles(
            GameStateView view,
            GameState clientState,
            RouteResourceSelectionService service,
            RouteSelectionSession session,
            RouteSelectionRequestBinding binding,
            InteractionView request,
            string[] eligible,
            string commit,
            int playerId,
            List<BotCandidate> output)
        {
            var emittedKeys = new HashSet<string>(StringComparer.Ordinal);
            int maxLocs = Math.Max(1, session.MaximumLocations);
            int round = Math.Max(1, view?.Round ?? 1);
            var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            var vp = activeValueProfile ?? defaultValueProfile;

            var locRawValCache = new Dictionary<string, double>(StringComparer.Ordinal);
            double EstimateLocationRawValue(string locId)
            {
                if (locRawValCache.TryGetValue(locId, out double cached)) return cached;
                if (view.Map?.ResourceTokens == null) return 0.0;
                var locDelta = new AssetDelta();
                bool any = false;
                foreach (var t in view.Map.ResourceTokens)
                {
                    if (t.LocationId != locId) continue;
                    locDelta.AddResource(t.ResourceType, t.Amount);
                    any = true;
                }
                double val = !any ? 0.0
                    : round >= 7
                        ? vp.EvaluateEndgameRoundingDelta(selfPlayer?.Resources, locDelta).TotalValue
                        : vp.EvaluateDelta(locDelta, round, isExchange: false).TotalValue;
                locRawValCache[locId] = val;
                return val;
            }

            List<string> PickBestLocations(RouteSelectionProjection proj, int routeCount)
            {
                int maxLocsByAnswer = Math.Max(0, request.MaxSelections - 1 - routeCount);
                int cap = Math.Min(maxLocs, maxLocsByAnswer);
                if (cap <= 0) return new List<string>();
                return (proj.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                    .Where(l => (l.IsReachableInOriginalDraft || l.IsFreeCollection) &&
                                request.CandidateIds.Contains(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, l.LocationId)))
                    .OrderByDescending(l => EstimateLocationRawValue(l.LocationId))
                    .ThenBy(l => l.LocationId, StringComparer.Ordinal)
                    .Take(cap)
                    .Select(l => l.LocationId)
                    .ToList();
            }

            bool TryEmitBundle(List<string> routes, List<RouteRecipientChoice> recipients, int expansionDepth, List<string> locIds, string tag)
            {
                if (locIds.Count < Math.Max(1, session.MinimumLocations)) return false;
                var selected = new RouteSelectionDraft(session.SessionId, expansionDepth, routes, locIds, recipients);
                var selectedProj = service.Query(clientState, session, selected, eligible);
                if (!selectedProj.Validation.IsValid || selectedProj.Preview == null || !selectedProj.Preview.FinalizationValidation.IsValid)
                    return false;

                var answer = new List<string> { commit };
                foreach (string lid in locIds)
                    answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, lid));
                foreach (var r in recipients)
                    answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r.RouteId, r.ReceiverSubjectKey));

                if (answer.Count < request.MinSelections || answer.Count > request.MaxSelections ||
                    answer.Any(id => !request.CandidateIds.Contains(id)))
                    return false;

                string key = string.Join(",", locIds.OrderBy(x => x, StringComparer.Ordinal)) + "|" + string.Join(",", routes.OrderBy(x => x, StringComparer.Ordinal));
                if (!emittedKeys.Add(key)) return false;

                var cmd = CreateBaseAnswerCommand(request, playerId);
                cmd.OptionIds.AddRange(answer);
                var summary = BuildMultiRouteSelectionSummary(view, session, locIds, recipients, playerId);
                output.Add(new BotCandidate
                {
                    CandidateId = $"route_bundle:{tag}:{locIds.Count}locs_{routes.Count}tolls",
                    Category = "collect.route_select",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    TargetId = locIds[0],
                    OptionIds = answer,
                    EffectSummary = summary
                });
                return true;
            }

            // 1. 0 过路费免费/直达全采集组合
            var curRoutes = new List<string>();
            var curRecipients = new List<RouteRecipientChoice>();
            var baseDraft = new RouteSelectionDraft(session.SessionId, 0, curRoutes, Array.Empty<string>(), curRecipients);
            var curProj = service.Query(clientState, session, baseDraft, eligible);
            var curLocs = PickBestLocations(curProj, 0);
            TryEmitBundle(curRoutes, curRecipients, 0, curLocs, "free");

            // 2. 贪心按训练价值曲线扩展付费航道（最多扩展 7 条；当单跳为空白桥接地块时前瞻第 2 跳高产区）
            int maxTolls = Math.Min(7, Math.Max(0, session.StartGoldVoucherAmount));
            for (int depth = 1; depth <= maxTolls; depth++)
            {
                var curLocSet = new HashSet<string>(curLocs, StringComparer.Ordinal);
                var frontier = (curProj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                    .Where(r => r.IsFrontier && r.FreeReason == RouteFreeReason.None && r.CanAffordIfCharged && !curRoutes.Contains(r.RouteId))
                    .ToList();
                if (frontier.Count == 0) break;

                RouteSelectionRouteOption bestRoute = null;
                RouteRecipientChoice bestRecipient = null;
                RouteSelectionProjection bestProj = null;
                List<string> bestLocs = null;
                double bestGain = double.NegativeInfinity;
                var zeroGainBridges = new List<(RouteSelectionRouteOption Route, RouteRecipientChoice Rec, List<string> TrialRoutes, List<RouteRecipientChoice> TrialRecs, RouteSelectionProjection TrialProj, List<string> TrialLocs)>();

                foreach (var route in frontier)
                {
                    var rec = SelectBestTollRecipient(view, playerId, route, r => request.CandidateIds.Contains(
                        RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, route.RouteId, r.SubjectKey)));
                    if (rec == null) continue;

                    var trialRoutes = new List<string>(curRoutes) { route.RouteId };
                    var trialRecs = new List<RouteRecipientChoice>(curRecipients) { new RouteRecipientChoice(route.RouteId, rec.SubjectKey) };
                    var trialDraft = new RouteSelectionDraft(session.SessionId, depth, trialRoutes, Array.Empty<string>(), trialRecs);
                    var trialProj = service.Query(clientState, session, trialDraft, eligible);
                    var trialLocs = PickBestLocations(trialProj, trialRoutes.Count);

                    double addedVal = trialLocs.Where(l => !curLocSet.Contains(l)).Sum(EstimateLocationRawValue);
                    if (addedVal <= 1e-6)
                    {
                        if (depth <= 2 && depth < maxTolls)
                            zeroGainBridges.Add((route, new RouteRecipientChoice(route.RouteId, rec.SubjectKey), trialRoutes, trialRecs, trialProj, trialLocs));
                        continue;
                    }

                    if (depth == 1)
                    {
                        TryEmitBundle(trialRoutes, trialRecs, depth, trialLocs, "hop1_" + route.RouteId);
                    }

                    if (addedVal > bestGain)
                    {
                        bestGain = addedVal;
                        bestRoute = route;
                        bestRecipient = new RouteRecipientChoice(route.RouteId, rec.SubjectKey);
                        bestProj = trialProj;
                        bestLocs = trialLocs;
                    }
                }

                // 仅当本跳所有前沿均无直接收益且 depth<=2 时，才做 2 跳桥接前瞻（避免在已有直达收益时做几十次冗余 Query）
                if (bestRoute == null && zeroGainBridges.Count > 0)
                {
                    foreach (var br in zeroGainBridges.Take(4))
                    {
                        double bestSecondVal = 0.0;
                        var nextFrontier = (br.TrialProj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                            .Where(ro => ro.IsFrontier && ro.FreeReason == RouteFreeReason.None && ro.CanAffordIfCharged && !br.TrialRoutes.Contains(ro.RouteId))
                            .Take(3)
                            .ToList();
                        foreach (var r2 in nextFrontier)
                        {
                            var rec2 = SelectBestTollRecipient(view, playerId, r2, r => request.CandidateIds.Contains(
                                RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r2.RouteId, r.SubjectKey)));
                            if (rec2 == null) continue;
                            var t2Routes = new List<string>(br.TrialRoutes) { r2.RouteId };
                            var t2Recs = new List<RouteRecipientChoice>(br.TrialRecs) { new RouteRecipientChoice(r2.RouteId, rec2.SubjectKey) };
                            var t2Draft = new RouteSelectionDraft(session.SessionId, depth + 1, t2Routes, Array.Empty<string>(), t2Recs);
                            var t2Proj = service.Query(clientState, session, t2Draft, eligible);
                            var t2Locs = PickBestLocations(t2Proj, t2Routes.Count);
                            double v2 = t2Locs.Where(l => !curLocSet.Contains(l)).Sum(EstimateLocationRawValue);
                            if (v2 > bestSecondVal)
                            {
                                bestSecondVal = v2;
                                if (v2 > 0)
                                    TryEmitBundle(t2Routes, t2Recs, depth + 1, t2Locs, "bridge2_" + br.Route.RouteId + "_" + r2.RouteId);
                            }
                        }
                        double bridgeScore = bestSecondVal * 0.45;
                        if (bridgeScore > bestGain && bestSecondVal > 0)
                        {
                            bestGain = bridgeScore;
                            bestRoute = br.Route;
                            bestRecipient = br.Rec;
                            bestProj = br.TrialProj;
                            bestLocs = br.TrialLocs;
                        }
                    }
                }

                if (bestRoute == null || bestGain <= 1e-6) break;
                curRoutes.Add(bestRoute.RouteId);
                curRecipients.Add(bestRecipient);
                curProj = bestProj;
                curLocs = bestLocs;
                TryEmitBundle(curRoutes, curRecipients, depth, curLocs, $"greedy_d{depth}");
            }

            // 兜底：若组合枚举因上限未产出任何候选，退回单点采集确保必答合法
            if (output.Count == 0)
            {
                EnumerateSingleLocationRouteTargets(view, clientState, service, session, binding, request, eligible, commit, playerId, output);
            }
        }

        private void EnumerateSingleLocationRouteTargets(
            GameStateView view,
            GameState clientState,
            RouteResourceSelectionService service,
            RouteSelectionSession session,
            RouteSelectionRequestBinding binding,
            InteractionView request,
            string[] eligible,
            string commit,
            int playerId,
            List<BotCandidate> output)
        {
            var seenLocations = new HashSet<string>(StringComparer.Ordinal);
            var visitedPaths = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(List<string> Routes, List<RouteRecipientChoice> Recipients)>();
            queue.Enqueue((new List<string>(), new List<RouteRecipientChoice>()));
            visitedPaths.Add(string.Empty);

            int maxDepth = Math.Min(3, Math.Max(0, session.StartGoldVoucherAmount));
            int exploredStates = 0;

            while (queue.Count > 0 && exploredStates < 26)
            {
                var (routes, recipients) = queue.Dequeue();
                exploredStates++;
                var draft = new RouteSelectionDraft(session.SessionId, routes.Count, routes, Array.Empty<string>(), recipients);
                var projection = service.Query(clientState, session, draft, eligible);

                foreach (var loc in projection.LocationOptions ?? Array.Empty<RouteSelectionLocationOption>())
                {
                    if ((!loc.IsReachableInOriginalDraft && !loc.IsFreeCollection) || !seenLocations.Add(loc.LocationId)) continue;
                    string locCandidate = RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.Location, loc.LocationId);
                    if (!request.CandidateIds.Contains(locCandidate)) continue;

                    var selected = new RouteSelectionDraft(session.SessionId, routes.Count, routes, new[] { loc.LocationId }, recipients);
                    var selectedProj = service.Query(clientState, session, selected, eligible);
                    if (!selectedProj.Validation.IsValid || selectedProj.Preview == null || !selectedProj.Preview.FinalizationValidation.IsValid)
                        continue;

                    var answer = new List<string> { commit, locCandidate };
                    foreach (var r in recipients)
                        answer.Add(RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, r.RouteId, r.ReceiverSubjectKey));
                    if (answer.Count < request.MinSelections || answer.Count > request.MaxSelections ||
                        answer.Any(id => !request.CandidateIds.Contains(id)))
                        continue;

                    var cmd = CreateBaseAnswerCommand(request, playerId);
                    cmd.OptionIds.AddRange(answer);
                    var summary = BuildMultiRouteSelectionSummary(view, session, new[] { loc.LocationId }, recipients, playerId);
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

                if (routes.Count >= maxDepth) continue;
                foreach (var route in projection.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>())
                {
                    if (!route.IsFrontier || route.FreeReason != RouteFreeReason.None || !route.CanAffordIfCharged || routes.Contains(route.RouteId))
                        continue;
                    var rec = SelectBestTollRecipient(view, playerId, route, r => request.CandidateIds.Contains(
                        RouteSelectionAnswerCodec.Encode(binding.ScopeKey, RouteSelectionCandidateKind.RouteAndRecipient, route.RouteId, r.SubjectKey)));
                    if (rec == null) continue;

                    var nextRoutes = new List<string>(routes) { route.RouteId };
                    string pathKey = string.Join(",", nextRoutes.OrderBy(x => x, StringComparer.Ordinal));
                    if (!visitedPaths.Add(pathKey)) continue;

                    var nextRecs = new List<RouteRecipientChoice>(recipients) { new RouteRecipientChoice(route.RouteId, rec.SubjectKey) };
                    queue.Enqueue((nextRoutes, nextRecs));
                }
            }
        }

        private CandidateEffectSummary BuildMultiRouteSelectionSummary(
            GameStateView view,
            RouteSelectionSession session,
            IReadOnlyList<string> locationIds,
            List<RouteRecipientChoice> recipients,
            int selfPlayerId)
        {
            var summary = new CandidateEffectSummary
            {
                SourceCategory = session.Purpose == RouteSelectionPurpose.Exploration ? "explore_location" : "collect_resource",
                TargetLocationId = locationIds != null && locationIds.Count > 0 ? locationIds[0] : string.Empty,
                CoverageLevel = ValuationCoverageLevel.Full
            };

            if (view.Map?.ResourceTokens != null && locationIds != null && locationIds.Count > 0)
            {
                var locSet = new HashSet<string>(locationIds, StringComparer.Ordinal);
                foreach (var token in view.Map.ResourceTokens.Where(t => locSet.Contains(t.LocationId)))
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

        private CandidateEffectSummary BuildRouteSelectionSummary(
            GameStateView view,
            GameState clientState,
            RouteSelectionSession session,
            string locationId,
            List<RouteRecipientChoice> recipients,
            int selfPlayerId)
        {
            return BuildMultiRouteSelectionSummary(view, session, new[] { locationId }, recipients, selfPlayerId);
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

            // 特例 7a：资源出售（effect.resource.sell / sale|<res>|<amt>）精确枚举与换算估值
            string semantic = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "interactionSemantic")?.Value?.StringValue ?? string.Empty;
            if (request.PromptKey == "effect.resource.sell" ||
                semantic == ContentPrimitiveEffectExecutor.ResourceSaleSemantic ||
                ids.Any(id => id.StartsWith("sale|", StringComparison.Ordinal)))
            {
                EnumerateResourceSaleCandidates(view, request, playerId, output);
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
                    bool isSkip = cid == "choice.skip" || cid == "decline" ||
                                  (request.Kind == CharacterLifecycleService.ModeInteractionTypeId && cid == CharacterLifecycleService.CancelChoiceId) ||
                                  (request.Kind == CharacterLifecycleService.OrderInteractionTypeId && cid == CharacterLifecycleService.CancelChoiceId) ||
                                  (request.Kind == CharacterLifecycleService.SecondModeInteractionTypeId && cid == CharacterLifecycleService.FinishChoiceId);
                    var summary = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        SourceDefinitionId = defId,
                        TargetLocationId = LooksLikeLocationId(cid) ? cid : string.Empty,
                        TargetSlotId = cid.Contains(":") ? cid : string.Empty,
                        IsDeclineOrEnd = isSkip,
                        IsOptional = request.AllowDecline || isSkip,
                        CoverageLevel = isSkip ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial,
                        CoverageGaps = isSkip ? new List<string>() : new List<string> { "candidate:" + request.Kind + ":" + defId }
                    };

                    if (!isSkip)
                    {
                        EnrichSingleChoiceSummary(view, request, playerId, cid, defId, summary);
                    }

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
                        EffectSummary = summary
                    });
                }
            }
            else
            {
                int minCount = Math.Min(ids.Count, Math.Max(1, minSel));
                int maxCount = Math.Min(ids.Count, Math.Max(minCount, maxSel));
                if (minCount == 0 || ids.Count == 0)
                {
                    // 空 OptionIds 本身无法通过规则层的 TryBuildAnswer 校验；
                    // 仅当允许放弃或无可选候选且 Min=Max=0 时，按正式协议发送 answerValue="false"。
                    if (!request.AllowDecline && ids.Count == 0 && request.MinSelections == 0 && request.MaxSelections == 0)
                    {
                        var emptyCmd = CreateBaseAnswerCommand(request, playerId);
                        emptyCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "false";
                        output.Add(new BotCandidate
                        {
                            CandidateId = "answer:empty",
                            Category = "interaction." + request.Kind,
                            CommandKind = GameCommandKind.AnswerInteraction,
                            Command = emptyCmd,
                            RequestId = request.InteractionId,
                            RequestKind = request.Kind,
                            EffectSummary = new CandidateEffectSummary
                            {
                                IsDeclineOrEnd = true,
                                IsOptional = true,
                                SourceCategory = request.Kind,
                                CoverageLevel = ValuationCoverageLevel.Full
                            }
                        });
                    }
                }
                else
                {
                    // MinSelections == 0 且允许放弃时，下方统一通过 AddBooleanOrDeclineAnswer(answerValue="false")
                    // 提供合法放弃候选；绝不生成既无 OptionIds 又无 answerValue 的非法空载荷命令。

                    // 先对每个单项做独立估值并按价值排序（弃牌选最弱、非弃牌选最强），再覆盖 [minCount..maxCount] 变长多选组合
                    var selectable = ids.Where(id => id != "choice.skip" && id != "decline").ToList();
                    if (selectable.Count < minCount) selectable = new List<string>(ids);

                    bool isDiscardChoice = request.Kind == ExpansionSetupFlow.BasicCharacterInteraction ||
                                           request.Kind.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0;
                    int round = Math.Max(1, view?.Round ?? 1);
                    var vp = activeValueProfile ?? defaultValueProfile;

                    var itemSummaries = new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
                    var itemScores = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (string itemCid in selectable)
                    {
                        string itemDef = ResolveCandidateDefinitionId(view, request, itemCid);
                        var tmp = new CandidateEffectSummary
                        {
                            SourceCategory = request.Kind,
                            SourceDefinitionId = itemDef,
                            CoverageLevel = ValuationCoverageLevel.Partial
                        };
                        EnrichSingleChoiceSummary(view, request, playerId, itemCid, itemDef, tmp);
                        double itemVal = vp.EvaluateDelta(tmp.SelfDelta, round, tmp.IsExchange, tmp.IncludesWholeActionBudget).TotalValue + tmp.MechanismScoreBonus;
                        itemSummaries[itemCid] = tmp;
                        itemScores[itemCid] = itemVal;
                    }

                    var orderedPool = isDiscardChoice
                        ? selectable.OrderBy(id => itemScores[id]).ThenBy(id => id, StringComparer.Ordinal).ToList()
                        : selectable.OrderByDescending(id => itemScores[id]).ThenBy(id => id, StringComparer.Ordinal).ToList();

                    var countsToExplore = new List<int>();
                    int cappedMax = Math.Min(orderedPool.Count, maxCount);
                    if (cappedMax - minCount <= 4)
                    {
                        for (int k = minCount; k <= cappedMax; k++) countsToExplore.Add(k);
                    }
                    else
                    {
                        countsToExplore.Add(minCount);
                        countsToExplore.Add((minCount + cappedMax) / 2);
                        countsToExplore.Add(cappedMax);
                    }

                    var seenCombos = new HashSet<string>(StringComparer.Ordinal);
                    int emittedCombos = 0;
                    int perCountBudget = Math.Max(4, 24 / Math.Max(1, countsToExplore.Count));
                    foreach (int k in countsToExplore)
                    {
                        if (emittedCombos >= 24) break;
                        var combinations = BuildRepresentativeCombinations(orderedPool, k, maxCombinations: perCountBudget);
                        foreach (var combo in combinations)
                        {
                            if (emittedCombos >= 24) break;
                            string comboKey = string.Join(",", combo);
                            if (!seenCombos.Add(comboKey)) continue;

                            var cmd = CreateBaseAnswerCommand(request, playerId);
                            cmd.OptionIds.AddRange(combo);
                            string firstDefId = ResolveCandidateDefinitionId(view, request, combo[0]);
                            bool allFull = true;
                            var comboSummary = new CandidateEffectSummary
                            {
                                SourceCategory = request.Kind,
                                SourceDefinitionId = firstDefId,
                                CoverageLevel = ValuationCoverageLevel.Partial
                            };
                            double totalBonus = 0.0;
                            foreach (string itemCid in combo)
                            {
                                var tmp = itemSummaries[itemCid];
                                if (tmp.CoverageLevel != ValuationCoverageLevel.Full) allFull = false;
                                if (isDiscardChoice)
                                {
                                    // 弃牌选择：保留强牌、优先弃置综合估值更弱的牌
                                    totalBonus -= itemScores[itemCid];
                                }
                                else
                                {
                                    AddAssetDelta(comboSummary.SelfDelta, tmp.SelfDelta);
                                    totalBonus += tmp.MechanismScoreBonus;
                                    if (tmp.DirectPlayerImpacts != null && tmp.DirectPlayerImpacts.Count > 0)
                                        comboSummary.DirectPlayerImpacts.AddRange(tmp.DirectPlayerImpacts);
                                }
                            }
                            comboSummary.MechanismScoreBonus = totalBonus;
                            if (allFull)
                            {
                                comboSummary.CoverageLevel = ValuationCoverageLevel.Full;
                            }
                            else
                            {
                                comboSummary.CoverageGaps.Add("multi_select:" + request.Kind);
                            }

                            output.Add(new BotCandidate
                            {
                                CandidateId = $"combo:{emittedCombos}:{comboKey}",
                                Category = "interaction." + request.Kind,
                                CommandKind = GameCommandKind.AnswerInteraction,
                                Command = cmd,
                                RequestId = request.InteractionId,
                                RequestKind = request.Kind,
                                TargetId = combo[0],
                                OptionIds = combo,
                                MinSelections = minSel,
                                MaxSelections = maxSel,
                                EffectSummary = comboSummary
                            });
                            emittedCombos++;
                        }
                    }
                }
            }

            if (request.AllowDecline && !ids.Contains("decline"))
            {
                AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
                // 干员特派（operator.dispatch.choose）允许放弃选干员并直接获得 +1 分（实打实得分保底，不是 0 分空放弃）
                if (request.Kind == "operator.dispatch.choose" && output.Count > 0)
                {
                    var declineCand = output[output.Count - 1];
                    declineCand.EffectSummary.IsDeclineOrEnd = false;
                    declineCand.EffectSummary.SelfDelta.Score = 1;
                    declineCand.EffectSummary.CoverageLevel = ValuationCoverageLevel.Full;
                }
            }
        }

        private void EnumerateAllocationSequenceCandidates(
            GameStateView view,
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
            var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            int round = Math.Max(1, view?.Round ?? 1);
            var vp = activeValueProfile ?? defaultValueProfile;

            // 解析每个分配项的公开文本，评估单次执行净收益
            var optSummaries = new Dictionary<string, CandidateEffectSummary>(StringComparer.Ordinal);
            var optStepScores = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (string optId in optionIds)
            {
                var stepSum = new CandidateEffectSummary
                {
                    SourceCategory = request.Kind,
                    SourceDefinitionId = optId,
                    CoverageLevel = ValuationCoverageLevel.Partial
                };
                var optPres = request.Presentation?.Options?.FirstOrDefault(o => string.Equals(o.CandidateId, optId, StringComparison.Ordinal));
                bool parsed = false;
                if (optPres != null)
                {
                    string optText = (ResolveTextRefTemplate(optPres.Description) + " " + ResolveTextRefTemplate(optPres.Label)).Trim();
                    if (string.IsNullOrWhiteSpace(optText))
                        optText = ((optPres.Description?.Key ?? string.Empty) + " " + (optPres.Label?.Key ?? string.Empty)).Trim();
                    if (!string.IsNullOrWhiteSpace(optText))
                        parsed = ApplyGenericRuleTextToSummary(optText, stepSum, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId);
                }
                if (parsed)
                    stepSum.CoverageLevel = ValuationCoverageLevel.Full;
                optSummaries[optId] = stepSum;
                double v = vp.EvaluateDelta(stepSum.SelfDelta, round, stepSum.IsExchange, stepSum.IncludesWholeActionBudget).TotalValue + stepSum.MechanismScoreBonus;
                if (!CanAffordDelta(selfPlayer?.Resources, stepSum.SelfDelta)) v -= 40.0;
                optStepScores[optId] = v;
            }

            var sortedOptionIds = optionIds.OrderByDescending(id => optStepScores[id]).ThenBy(id => id, StringComparer.Ordinal).ToList();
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
                var summary = new CandidateEffectSummary
                {
                    SourceCategory = request.Kind,
                    SourceDefinitionId = seq.Count > 0 ? seq[0] : string.Empty,
                    IsDeclineOrEnd = isEnd,
                    IsOptional = allowEnd,
                    CoverageLevel = isEnd ? ValuationCoverageLevel.Full : ValuationCoverageLevel.Partial
                };

                if (!isEnd)
                {
                    bool allFull = seq.Count > 0;
                    foreach (string stepId in seq)
                    {
                        if (optSummaries.TryGetValue(stepId, out var ss))
                        {
                            AddAssetDelta(summary.SelfDelta, ss.SelfDelta);
                            summary.MechanismScoreBonus += ss.MechanismScoreBonus;
                            if (ss.DirectPlayerImpacts != null && ss.DirectPlayerImpacts.Count > 0)
                                summary.DirectPlayerImpacts.AddRange(ss.DirectPlayerImpacts);
                            if (ss.CoverageLevel != ValuationCoverageLevel.Full) allFull = false;
                        }
                        else
                        {
                            allFull = false;
                        }
                    }
                    if (!CanAffordDelta(selfPlayer?.Resources, summary.SelfDelta))
                    {
                        summary.MechanismScoreBonus -= 50.0;
                    }
                    if (allFull)
                    {
                        summary.CoverageLevel = ValuationCoverageLevel.Full;
                    }
                    else
                    {
                        summary.CoverageGaps.Add("alloc_seq:" + string.Join(",", seq));
                    }
                }

                output.Add(new BotCandidate
                {
                    CandidateId = "alloc_seq:" + label,
                    Category = isEnd ? "interaction.decline" : "interaction." + request.Kind,
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    TargetId = seq.Count > 0 ? seq[0] : string.Empty,
                    EffectSummary = summary
                });
            }

            // 1. 按单步净值降序为每个有余量的选项生成优先填满策略
            foreach (string primary in sortedOptionIds)
            {
                int primaryCap = rowMax.TryGetValue(primary, out int pc) ? pc : total;
                if (primaryCap <= 0) continue;

                var seq = new List<string>(total);
                for (int k = 0; k < primaryCap && seq.Count < total; k++) seq.Add(primary);
                foreach (string other in sortedOptionIds)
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

            // 2. 当允许提前结束时，构造“仅执行正收益且累计可支付的最优前缀”方案
            if (allowEnd)
            {
                var positivePrefix = new List<string>(total);
                var runningDelta = new AssetDelta();
                foreach (string opt in sortedOptionIds)
                {
                    if (optStepScores[opt] <= 0.0) break;
                    int cap = rowMax.TryGetValue(opt, out int c) ? c : total;
                    var ss = optSummaries[opt];
                    for (int k = 0; k < cap && positivePrefix.Count < total; k++)
                    {
                        var trial = new AssetDelta();
                        AddAssetDelta(trial, runningDelta);
                        AddAssetDelta(trial, ss.SelfDelta);
                        if (!CanAffordDelta(selfPlayer?.Resources, trial)) break;
                        runningDelta = trial;
                        positivePrefix.Add(opt);
                    }
                }
                if (positivePrefix.Count > 0 && positivePrefix.Count < total)
                {
                    TryEmit(positivePrefix, "end_action", "best_affordable_prefix");
                }
            }

            // 3. 轮转交替执行方案
            if (sortedOptionIds.Count > 1)
            {
                var used = new Dictionary<string, int>(StringComparer.Ordinal);
                var alt = new List<string>(total);
                bool added = true;
                while (alt.Count < total && added)
                {
                    added = false;
                    foreach (string opt in sortedOptionIds)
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

        private void EnumerateBoundedResourceAllocations(
            GameStateView view,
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
            int round = Math.Max(1, view?.Round ?? 1);
            var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            var vp = activeValueProfile ?? defaultValueProfile;

            double UnitPayCost(string resName)
            {
                if (!Enum.TryParse(resName, out ResourceType rt)) return 10.0;
                var d = new AssetDelta();
                d.AddResource(rt, -1);
                double loss = round >= 7
                    ? -vp.EvaluateEndgameRoundingDelta(selfPlayer?.Resources, d).TotalValue
                    : -vp.EvaluateDelta(d, round, isExchange: false).TotalValue;
                return loss;
            }

            var cheapestOrder = request.CandidateIds.OrderBy(UnitPayCost).ThenBy(id => id, StringComparer.Ordinal).ToList();
            var orders = new List<IEnumerable<string>>
            {
                cheapestOrder,
                request.CandidateIds,
                request.CandidateIds.AsEnumerable().Reverse()
            };

            var targets = new HashSet<int> { minAmt, maxAmt };
            foreach (int total in targets.OrderBy(t => t))
            {
                foreach (var order in orders)
                {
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

        private void EnumerateFixedResourceAllocations(
            GameStateView view,
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            string totalEntry = request.CandidateIds.FirstOrDefault(id => id.StartsWith("total:", StringComparison.Ordinal));
            if (totalEntry == null || !int.TryParse(totalEntry.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out int total))
                return;
            var resourceNames = request.CandidateIds.Where(id => !id.StartsWith("total:", StringComparison.Ordinal)).ToList();
            var emitted = new HashSet<string>(StringComparer.Ordinal);

            void TryEmitAllocation(Dictionary<string, int> alloc)
            {
                string encoded = string.Join(",", alloc.Where(kv => kv.Value > 0).Select(kv => kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture)));
                if (string.IsNullOrEmpty(encoded) || !emitted.Add(encoded)) return;
                if (!ResourceAllocationAnswer.TryParse(encoded, resourceNames, total, out _, out _)) return;

                var delta = new AssetDelta();
                foreach (var kv in alloc)
                {
                    if (kv.Value > 0 && Enum.TryParse(kv.Key, out ResourceType rt))
                        delta.AddResource(rt, kv.Value);
                }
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

            // 1. 单资源全拿
            foreach (string res in resourceNames)
            {
                TryEmitAllocation(new Dictionary<string, int>(StringComparer.Ordinal) { [res] = total });
            }

            // 2. 多资源混合分配（终局 R7-R8 优先补齐 9源岩/8碎片/6异铁凑整台阶，其余补至高价值资源；通用阶段补充两两拆分）
            if (total >= 2 && resourceNames.Count >= 2)
            {
                var selfRes = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId)?.Resources;
                int round = Math.Max(1, view?.Round ?? 1);
                var vp = activeValueProfile ?? defaultValueProfile;

                if (selfRes != null)
                {
                    var thresholds = new List<(string Name, int Need, double GainPerUnit)>();
                    foreach (string res in resourceNames)
                    {
                        if (!Enum.TryParse(res, out ResourceType rt)) continue;
                        int step = rt == ResourceType.Originium ? 9 : rt == ResourceType.OriginiumShard ? 8 : rt == ResourceType.Iron ? 6 : 0;
                        if (step <= 0) continue;
                        int have = rt == ResourceType.Originium ? selfRes.Originium : rt == ResourceType.OriginiumShard ? selfRes.OriginiumShard : selfRes.Iron;
                        int rem = have % step;
                        int need = rem == 0 ? step : (step - rem);
                        if (need > 0 && need <= total)
                            thresholds.Add((res, need, 1.0 / need));
                    }
                    if (thresholds.Count > 0)
                    {
                        var mix = new Dictionary<string, int>(StringComparer.Ordinal);
                        int left = total;
                        foreach (var th in thresholds.OrderByDescending(x => x.GainPerUnit))
                        {
                            if (left >= th.Need)
                            {
                                mix[th.Name] = (mix.TryGetValue(th.Name, out int prev) ? prev : 0) + th.Need;
                                left -= th.Need;
                            }
                        }
                        if (left > 0)
                        {
                            string bestRes = resourceNames.OrderByDescending(r =>
                            {
                                if (!Enum.TryParse(r, out ResourceType rt)) return 0.0;
                                var d = new AssetDelta();
                                d.AddResource(rt, 1);
                                return vp.EvaluateDelta(d, round, isExchange: false).TotalValue;
                            }).First();
                            mix[bestRes] = (mix.TryGetValue(bestRes, out int prev) ? prev : 0) + left;
                        }
                        TryEmitAllocation(mix);
                    }
                }

                // 两两均衡/主次混合方案（至多取前 3 种资源，控制候选规模）
                var topRes = resourceNames.Take(3).ToList();
                int half = total / 2;
                for (int i = 0; i < topRes.Count; i++)
                {
                    for (int j = i + 1; j < topRes.Count; j++)
                    {
                        TryEmitAllocation(new Dictionary<string, int>(StringComparer.Ordinal)
                        {
                            [topRes[i]] = half,
                            [topRes[j]] = total - half
                        });
                    }
                }
            }
        }

        private void EnumerateDeclareCityStyleCandidates(GameState clientState, int playerId, List<BotCandidate> output)
        {
            var matcher = new CityStylePatternMatcher();
            var declarationService = new DeclareCityStyleService();
            var player = clientState.FindPlayer(playerId);
            int builtCount = clientState.Map?.Facilities?.Count(f => f.PlayerId == playerId) ?? 0;
            bool hasHighTierSupply = clientState.Decks.CityStyleSupply.Any(id =>
            {
                var d = CityStyleDatabase.Get(clientState, id);
                return d != null && d.Score >= 4;
            });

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

                // 免费宣告样式立即可得真实分数与特殊能力，直接放行（高分样式由 OneStepCityStyleEvaluator 与 StrategicBonus 优先引导）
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
        }

        private void EnumerateAbilityActionCandidates(
            BotObservation observation,
            int playerId,
            bool quickOnly,
            List<BotCandidate> output)
        {
            foreach (var ability in observation.AbilityActions)
            {
                bool isQuick = string.Equals(ability.EntryKind, "quick", StringComparison.OrdinalIgnoreCase);
                bool isSpecial = string.Equals(ability.EntryKind, "special", StringComparison.OrdinalIgnoreCase);
                if (quickOnly && !isQuick) continue;

                var cmd = AbilityActionCommand.Create(playerId, ability);
                TagBotActor(cmd);

                string defId = ability.SourceRef?.DefinitionId ?? string.Empty;
                string abilityId = ability.SourceRef?.AbilityId ?? string.Empty;
                string actionId = ability.ActionId ?? string.Empty;

                // 仅按通用协议字段分类（是否耗主行动、是否企业升级、是否企业特效、是否免费快速行动），不做具体卡名特判
                var summary = new CandidateEffectSummary
                {
                    SourceDefinitionId = defId,
                    ConsumesMainAction = isSpecial
                };

                bool isCityStyleSource = defId.IndexOf("city_style", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isUpgrade = !isCityStyleSource &&
                                 (actionId.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  abilityId.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) >= 0);
                bool isEnterpriseSpecial = !isCityStyleSource &&
                                           (abilityId.IndexOf(".special", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            actionId.IndexOf("enterprise.special", StringComparison.OrdinalIgnoreCase) >= 0) &&
                                           defId.IndexOf("enterprise", StringComparison.OrdinalIgnoreCase) >= 0;

                if (isUpgrade)
                {
                    summary.SourceCategory = "enterprise.upgrade";
                    summary.SelfDelta.EnterpriseUpgradeCount = 1;
                    summary.MechanismScoreBonus += EvaluateBestEnterpriseUpgradeProgressionDelta(observation.View, playerId, 1);
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                }
                else if (isEnterpriseSpecial)
                {
                    summary.SourceCategory = "enterprise.special";
                    // 第二层真实前瞻：直接按玩家当前已解锁且此刻付得起的最强具体企业特效净值比较，而非粗糙拿第一层静态参考值比
                    double bestSpecVal = EvaluateBestAffordableEnterpriseSpecialValue(observation.View, playerId, out bool hasAffordableSpec, topCount: 1);
                    if (hasAffordableSpec)
                    {
                        summary.MechanismScoreBonus += bestSpecVal;
                    }
                    else
                    {
                        summary.MechanismScoreBonus -= 20.0;
                    }
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                }
                else if (actionId.EndsWith(".use", StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(ability.Description?.Trim(), "使用角色牌的效果", StringComparison.Ordinal))
                {
                    // 使用已盖放角色牌：按当前真实可行净值评分，并在 AR1 对照第三层留牌阈值决定是否留到 AR2（AR2 阈值归 0 必打）
                    summary.SourceCategory = "ability_action:quick";
                    summary.MechanismScoreBonus = EvaluateCharacterUseTimingScore(observation.View, playerId, defId);
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                }
                else
                {
                    summary.SourceCategory = isQuick ? "ability_action:quick" : "ability_action";
                    bool parsed = false;

                    // 优先查已通过 SHA-256 校验的 Lua 摘要注册表（并检查负资源成本是否可负担）
                    if ((!string.IsNullOrEmpty(abilityId) && LuaValuationByContentId.TryGetValue(abilityId, out var luaSummary)) ||
                        (!string.IsNullOrEmpty(actionId) && LuaValuationByContentId.TryGetValue(actionId, out luaSummary)))
                    {
                        if (CanAffordDelta(observation.Self?.Resources, luaSummary.SelfDelta))
                        {
                            AddAssetDelta(summary.SelfDelta, luaSummary.SelfDelta);
                            summary.IsExchange = luaSummary.IsExchange;
                            parsed = true;
                        }
                    }

                    // 查关联特殊行动定义与样式上真实己方标记数（如军工化区域/拓荒者据点等按实际标记数缩放，通用兼容官方与 DIY 样式）
                    SpecialActionDefinition matchedSpecial = publicDefinitions?.SpecialActions?.FirstOrDefault(sa =>
                        sa != null && (string.Equals(sa.SpecialActionId, actionId, StringComparison.Ordinal) ||
                                       (!string.IsNullOrEmpty(defId) && string.Equals(sa.CityStyleId, defId, StringComparison.Ordinal))));
                    string styleIdForMarkers = !string.IsNullOrEmpty(matchedSpecial?.CityStyleId) ? matchedSpecial.CityStyleId : defId;
                    int styleMarkers = CountPlayerStyleMarkers(observation.View, playerId, styleIdForMarkers, ability.SourceRef?.ItemId);
                    int infSupply = observation.Self?.InfluenceSupply ?? 20;

                    if (matchedSpecial != null)
                    {
                        if (matchedSpecial.FixedCost != null)
                        {
                            foreach (var kv in matchedSpecial.FixedCost.Enumerate())
                                if (kv.Value > 0) { summary.SelfDelta.AddResource(kv.Key, -kv.Value); parsed = true; }
                        }
                        if (matchedSpecial.FlexibleOriginiumAndIronCost > 0)
                        {
                            summary.SelfDelta.Originium -= matchedSpecial.FlexibleOriginiumAndIronCost;
                            parsed = true;
                        }
                        if (matchedSpecial.ExtraMainActionCount > 0)
                        {
                            summary.SelfDelta.MainActionCount += matchedSpecial.ExtraMainActionCount;
                            summary.IncludesWholeActionBudget = true;
                            parsed = true;
                        }
                        if (matchedSpecial.FreeMoveCount > 0)
                        {
                            summary.SelfDelta.PlaceInfluenceCount += matchedSpecial.FreeMoveCount;
                            summary.MechanismScoreBonus += matchedSpecial.FreeMoveCount * 8.0;
                            parsed = true;
                        }
                        if (matchedSpecial.LocksCharacterCard &&
                            observation.Self != null &&
                            !observation.Self.UsedCharacterThisRound &&
                            observation.Self.HasCoveredCharacterCard)
                        {
                            // 若本轮仍有未使用的盖放角色牌，锁角色牌存在真实机会成本；已用过角色牌则零惩罚
                            summary.MechanismScoreBonus -= 10.0;
                        }
                    }

                    // 通用解析公开文本目录与中文规则文本（同时支持所有官方与 DIY 能力、城市样式特殊行动与企业家能力）
                    if (!parsed || matchedSpecial != null)
                    {
                        string costText = ResolveTextRefTemplate(ability.EntryCostDescriptionRef);
                        if (string.IsNullOrWhiteSpace(costText)) costText = ability.EntryCostDescription;
                        string descText = ResolveTextRefTemplate(ability.DescriptionRef);
                        if (string.IsNullOrWhiteSpace(descText)) descText = ability.Description;
                        if (string.IsNullOrWhiteSpace(descText) && matchedSpecial != null) descText = matchedSpecial.Description;
                        if (string.IsNullOrWhiteSpace(descText) && !string.IsNullOrEmpty(styleIdForMarkers) &&
                            CityStyleDatabase.TryGet(styleIdForMarkers, out var styleDef) && styleDef != null)
                            descText = styleDef.Description;
                        string afterText = ResolveTextRefTemplate(ability.EntryAfterEffectsDescriptionRef);
                        if (string.IsNullOrWhiteSpace(afterText)) afterText = ability.EntryAfterEffectsDescription;

                        // 若 matchedSpecial 已通过结构化字段计入费用/额外主行动/免费移动，则仅解析文本中尚未被结构化覆盖的增量，避免双倍计分
                        int prevMain = summary.SelfDelta.MainActionCount;
                        int prevPlace = summary.SelfDelta.PlaceInfluenceCount;
                        double prevMech = summary.MechanismScoreBonus;
                        bool hasStructCost = matchedSpecial != null &&
                                             ((matchedSpecial.FixedCost != null && matchedSpecial.FixedCost.Enumerate().Any(kv => kv.Value > 0)) ||
                                              matchedSpecial.FlexibleOriginiumAndIronCost > 0);
                        bool hasStructFreeMove = matchedSpecial != null && matchedSpecial.FreeMoveCount > 0;
                        bool hasStructExtraMain = matchedSpecial != null && matchedSpecial.ExtraMainActionCount > 0;

                        if (!hasStructCost && !string.IsNullOrWhiteSpace(costText))
                            parsed |= ApplyGenericRuleTextToSummary(costText, summary, defaultAsCost: true, styleMarkerCount: styleMarkers, influenceSupply: infSupply, view: observation.View, selfPlayerId: playerId);

                        if (!string.IsNullOrWhiteSpace(descText))
                        {
                            var textSum = new CandidateEffectSummary();
                            if (ApplyGenericRuleTextToSummary(descText, textSum, defaultAsCost: false, styleMarkerCount: styleMarkers, influenceSupply: infSupply, view: observation.View, selfPlayerId: playerId))
                            {
                                if (hasStructCost)
                                {
                                    if (textSum.SelfDelta.Originium < 0) textSum.SelfDelta.Originium = 0;
                                    if (textSum.SelfDelta.OriginiumShard < 0) textSum.SelfDelta.OriginiumShard = 0;
                                    if (textSum.SelfDelta.Iron < 0) textSum.SelfDelta.Iron = 0;
                                    if (textSum.SelfDelta.GoldVoucher < 0) textSum.SelfDelta.GoldVoucher = 0;
                                    if (textSum.SelfDelta.PureOriginium < 0) textSum.SelfDelta.PureOriginium = 0;
                                }
                                if (hasStructFreeMove)
                                {
                                    textSum.SelfDelta.PlaceInfluenceCount = Math.Max(0, textSum.SelfDelta.PlaceInfluenceCount - matchedSpecial.FreeMoveCount);
                                    double mvRef = (activeValueProfile ?? defaultValueProfile).GetEffectReferenceValue("city.move");
                                    textSum.MechanismScoreBonus = Math.Max(0.0, textSum.MechanismScoreBonus - matchedSpecial.FreeMoveCount * mvRef);
                                }
                                if (hasStructExtraMain)
                                {
                                    textSum.SelfDelta.MainActionCount = Math.Max(0, textSum.SelfDelta.MainActionCount - matchedSpecial.ExtraMainActionCount);
                                }
                                AddAssetDelta(summary.SelfDelta, textSum.SelfDelta);
                                summary.MechanismScoreBonus += textSum.MechanismScoreBonus;
                                if (textSum.IncludesWholeActionBudget) summary.IncludesWholeActionBudget = true;
                                if (textSum.DirectPlayerImpacts.Count > 0) summary.DirectPlayerImpacts.AddRange(textSum.DirectPlayerImpacts);
                                parsed = true;
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(afterText))
                            parsed |= ApplyGenericRuleTextToSummary(afterText, summary, defaultAsCost: false, styleMarkerCount: styleMarkers, influenceSupply: infSupply, view: observation.View, selfPlayerId: playerId);
                    }

                    if (parsed)
                    {
                        if (!CanAffordDelta(observation.Self?.Resources, summary.SelfDelta))
                        {
                            // 费用落在 Lua 条件式/付款内的特殊或快速能力（如复合动力系统、高效移动管理系统等）当前买不起时，
                            // 严禁按虚高净值压过建房并反复空点撞循环上限
                            summary.MechanismScoreBonus -= 60.0;
                        }
                        if (summary.SelfDelta.EnterpriseUpgradeCount > 0)
                        {
                            summary.MechanismScoreBonus += EvaluateBestEnterpriseUpgradeProgressionDelta(observation.View, playerId, summary.SelfDelta.EnterpriseUpgradeCount);
                        }
                        // 第三层企业家跨回合闭环协同修正（保罗帮派循环喂 1AB/5AB；马丁 R1-R2 等 R3 双核塔再建图纸）
                        var entPlan = activeStrategicContext?.EntrepreneurPlan;
                        if (entPlan != null)
                        {
                            string abKey = (abilityId ?? string.Empty) + "|" + (ability.OptionId ?? string.Empty);
                            var entL3 = (activeValueProfile ?? defaultValueProfile).Profile?.ActiveEntrepreneurTuning;
                            if (entL3 != null && Math.Abs(entL3.AbilityActionFocusBonus) > 1e-6 &&
                                (abKey.StartsWith("entrepreneur.", StringComparison.OrdinalIgnoreCase) ||
                                 (defId ?? string.Empty).StartsWith("entrepreneur.", StringComparison.OrdinalIgnoreCase)))
                            {
                                summary.MechanismScoreBonus += entL3.AbilityActionFocusBonus;
                            }
                            if (entPlan.HasBlueprintStackPlan &&
                                entPlan.WaitForCoreTowersBeforeBlueprintBuild &&
                                abKey.IndexOf("M10", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                summary.MechanismScoreBonus -= 8.0;
                            }
                            if (entPlan.HasGangRecycleLoop)
                            {
                                if (abKey.IndexOf("P01", StringComparison.OrdinalIgnoreCase) >= 0 && entPlan.DeployedGangCount > 0)
                                    summary.MechanismScoreBonus += 9.0;
                                if ((abKey.IndexOf("P05", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                     abKey.IndexOf("P06", StringComparison.OrdinalIgnoreCase) >= 0) &&
                                    entPlan.NonGangAtCityCount >= 2)
                                    summary.MechanismScoreBonus += 6.5;
                            }
                        }
                        summary.CoverageLevel = ValuationCoverageLevel.Full;
                    }
                    else
                    {
                        summary.CoverageLevel = ValuationCoverageLevel.Partial;
                        summary.CoverageGaps.Add((isQuick ? "quick_ability:" : "ability_action:") + (string.IsNullOrEmpty(abilityId) ? ability.OptionId : abilityId));
                    }
                }

                output.Add(new BotCandidate
                {
                    CandidateId = "ability:" + ability.OptionId,
                    Category = "ability_action",
                    CommandKind = GameCommandKind.InvokeSettlementOption,
                    Command = cmd,
                    SourceId = defId,
                    EffectSummary = summary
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
            var budgetService = new MainActionBudgetService();
            bool canSpecial = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Special);
            bool canBuild = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Build);
            bool canMove = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.MoveCity);
            bool canExplore = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Explore);
            bool canDispatch = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Dispatch);
            bool canDeploy = budgetService.HasAvailableMainAction(clientState, playerId, MainActionBudgetService.Deploy);

            // A. 宣告城市样式（免费/即时收益）
            EnumerateDeclareCityStyleCandidates(clientState, playerId, output);

            // B. 特殊行动（仅旧目录模式通过 SpecialActionOptionQueryService 枚举；新能力目录已统一走 AbilityActions）
            var influenceQuery = new InfluenceService(mapQuery);
            var travelCost = new TravelCostService(mapQuery);
            if (!view.HasAbilityActionCatalog && canSpecial)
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

            // C. 建设设施（公开供应区；受限主行动额度仅允许 Build 时才枚举）
            if (canBuild)
            {
            var buildService = new BuildFacilityService();
            if (effectRegistry != null)
            {
                buildService.UseQueries(new FacilityBuildQueryService(effectRegistry));
            }
            var supplyIds = YC.Domain.Items.ItemZoneLegacyProjection.IsActive(clientState)
                ? FacilityLayerQuery.Supply(clientState).Select(s => s.TopItemId).Where(id => !string.IsNullOrEmpty(id)).ToList()
                : clientState.Decks.FacilitySupply.ToList();
            try
            {
            buildService.WithReadOnlyQuery(clientState, playerId, supplyIds.ToArray(), q =>
            {
                foreach (string facilityItemId in supplyIds)
                {
                    if (!q.ValidateFacility(facilityItemId).IsValid) continue;
                    string defId = ResolveItemDefinitionId(view, facilityItemId);
                    FacilityCardDatabase.TryGet(clientState, facilityItemId, out var facilityDef);

                    // 将入场效果文本解析提升到付款模式与槽位循环之外，避免同一设施重复解析 18 次；
                    // 仅当文本已完整量化出较高入场收益（>=8.0）时标 Full，复杂/被动机制保留 Partial 先验避免被低估
                    bool hasEntry = facilityDef != null && facilityDef.HasEntryEffect;
                    CandidateEffectSummary parsedEntryBonus = null;
                    bool entryFullyQuantified = false;
                    if (hasEntry)
                    {
                        string entryText = !string.IsNullOrWhiteSpace(facilityDef.EffectText)
                            ? facilityDef.EffectText
                            : facilityDef.Description;
                        if (!string.IsNullOrWhiteSpace(entryText))
                        {
                            var tmpEntry = new CandidateEffectSummary();
                            if (ApplyGenericRuleTextToSummary(entryText, tmpEntry, defaultAsCost: false, influenceSupply: observation.Self?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId))
                            {
                                var vpBuild = activeValueProfile ?? defaultValueProfile;
                                double ev = vpBuild.EvaluateDelta(tmpEntry.SelfDelta, Math.Max(1, view?.Round ?? 1), tmpEntry.IsExchange, tmpEntry.IncludesWholeActionBudget).TotalValue + tmpEntry.MechanismScoreBonus;
                                if (ev >= 8.0)
                                {
                                    parsedEntryBonus = tmpEntry;
                                    entryFullyQuantified = true;
                                }
                            }
                        }
                    }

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
                                var effectiveCost = q.GetEffectiveResourceCost(facilityItemId) ?? facilityDef.ResourceCost;
                                foreach (var kv in effectiveCost.Enumerate())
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
                            if (facilityDef?.OnBuiltReward != null)
                            {
                                foreach (var kv in facilityDef.OnBuiltReward.Enumerate())
                                    selfDelta.AddResource(kv.Key, kv.Value);
                            }
                            selfDelta.BuildFacilityCount = 1;
                            double buildStratBonus = 0.0;
                            int curRound = Math.Max(1, view?.Round ?? 1);
                            if (activeStrategicContext?.EntrepreneurPlan?.PreferResourceFacilitiesForStackBase == true &&
                                facilityDef != null &&
                                curRound <= 4)
                            {
                                bool hasResReward = facilityDef.OnBuiltReward != null && facilityDef.OnBuiltReward.Enumerate().Any(kv => kv.Value > 0);
                                if (hasResReward) buildStratBonus += 4.5;
                            }
                            if (activeStrategicContext?.Consumption != null &&
                                activeStrategicContext.Consumption.ScoreConversionBoost > 0.0 &&
                                (facilityDef?.Score ?? 0) >= 2 &&
                                payMode == BuildFacilityService.PaymentModeResources)
                            {
                                // 第三层消费预期：R5-R8 优先用普通资源直建高分设施换真分，减少终局资源折损
                                buildStratBonus += activeStrategicContext.Consumption.ScoreConversionBoost * 0.55;
                            }
                            // 感染者扩/万能可回盒过渡设施（如临时聚居点：rainbow 万能色 + 宣告后回盒退 12 金并腾回空槽）：
                            // 几乎零沉没成本即可撬动样式宣告并重塑更优城市面板，前中期放在中心/十字枢纽格价值显著
                            if (facilityDef != null &&
                                string.Equals(facilityDef.Color?.Trim(), "rainbow", StringComparison.OrdinalIgnoreCase) &&
                                ((facilityDef.EffectText ?? string.Empty).Contains("回盒") || string.Equals(facilityDef.EffectType, "declaration", StringComparison.OrdinalIgnoreCase)))
                            {
                                var l3Tuning = (activeValueProfile ?? defaultValueProfile).Profile?.StrategicTuning;
                                double wildEarly = l3Tuning != null ? l3Tuning.WildcardBuildBonusEarly : 9.0;
                                double wildLate = l3Tuning != null ? l3Tuning.WildcardBuildBonusLate : 5.0;
                                buildStratBonus += curRound <= 6 ? wildEarly : wildLate;
                                if (slot == 4 || slot == 1 || slot == 3 || slot == 5 || slot == 7)
                                {
                                    buildStratBonus += 2.0;
                                }
                            }
                            var buildSummary = new CandidateEffectSummary
                            {
                                SourceCategory = hasEntry ? "facility.entry_effect" : "build_facility",
                                SourceDefinitionId = defId,
                                FacilityDefinitionId = defId,
                                CityBoardSlotIndex = slot,
                                SelfDelta = selfDelta,
                                MechanismScoreBonus = buildStratBonus,
                                ConsumesMainAction = true,
                                CoverageLevel = facilityDef == null || (hasEntry && !entryFullyQuantified) ? ValuationCoverageLevel.Partial : ValuationCoverageLevel.Full,
                                CoverageGaps = hasEntry && !entryFullyQuantified ? new List<string> { "facility_entry:" + defId } : new List<string>()
                            };
                            if (parsedEntryBonus != null)
                            {
                                AddAssetDelta(buildSummary.SelfDelta, parsedEntryBonus.SelfDelta);
                                buildSummary.MechanismScoreBonus += parsedEntryBonus.MechanismScoreBonus;
                                if (parsedEntryBonus.IncludesWholeActionBudget) buildSummary.IncludesWholeActionBudget = true;
                                if (parsedEntryBonus.DirectPlayerImpacts.Count > 0) buildSummary.DirectPlayerImpacts.AddRange(parsedEntryBonus.DirectPlayerImpacts);
                            }
                            output.Add(new BotCandidate
                            {
                                CandidateId = $"build:{facilityItemId}:{payMode}:{slot}",
                                Category = "build_facility",
                                CommandKind = GameCommandKind.BuildFacility,
                                Command = cmd,
                                SourceId = facilityItemId,
                                TargetId = slot.ToString(CultureInfo.InvariantCulture),
                                KnownCost = costDelta,
                                EffectSummary = buildSummary
                            });
                        }
                    }
                }
                return 0;
            });
            }
            catch (InvalidOperationException ex) when (ex.Message == "facility_query_registry_required" || ex.Message == "facility_built_facts_source_missing")
            {
                // 无 EffectRegistry 注入的纯视图模式在城市面板存在叠加覆盖设施时安全跳过常规建房只读查询，避免未捕获异常中断对局
            }
            }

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

            // E. 可用的通用能力动作（AbilityActions：当当前仅剩受限主行动额度且不允许 special 时，仅枚举免费快速动作）
            EnumerateAbilityActionCandidates(observation, playerId, quickOnly: !canSpecial, output);

            // F. 移动城市（按真实规则允许驶入相邻未揭开地块含开放后红区；不硬卡源石碎片>=2，允许减费/支付替代来源尝试移城）
            string selfCityLoc = observation.Self.CityLocationId;
            if (canMove && !string.IsNullOrEmpty(selfCityLoc) && !observation.Self.HasMovedCityThisRound)
            {
                int moveBaseCost = travelCost.GetCityMoveBaseCost().OriginiumShard;
                int curShards = observation.Self.Resources?.OriginiumShard ?? 0;
                bool hasAlternativeMoveCostSource = curShards < moveBaseCost && HasActivePaymentSubstitutionText(view, playerId, isMoveCity: true);
                if (curShards >= moveBaseCost || hasAlternativeMoveCostSource)
                {
                    var otherCities = new HashSet<string>(
                        view.Players.Where(p => p.PlayerId != playerId && !string.IsNullOrEmpty(p.CityLocationId)).Select(p => p.CityLocationId),
                        StringComparer.Ordinal);
                    foreach (var adj in mapQuery.GetAdjacentLocations(selfCityLoc))
                    {
                        if (!adj.CanDockCity || otherCities.Contains(adj.LocationId)) continue;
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
                                SelfDelta = new AssetDelta { OriginiumShard = -moveBaseCost, PlaceInfluenceCount = 1 },
                                ConsumesMainAction = true,
                                CoverageLevel = ValuationCoverageLevel.Full
                            }
                        });
                    }
                }
            }

            // G. 探索地点（3 跳前沿 BFS 探索，枚举全部周边最经济可达落点，过路费优先付银行或非领先者）
            var routeService = new RouteResourceSelectionService(mapQuery);
            if (canExplore && routeService.TryCreateExplorationPreview(clientState, playerId, out var expSession, out var expDraft, out _).IsValid)
            {
                var eligible = RouteResourceSelectionEffectExecutor.GetSelectableLocations(clientState, expSession, mapQuery)
                    .Where(id => expSession.SelectableLocationUpperBound.Contains(id)).ToArray();
                var seenExp = new HashSet<string>(StringComparer.Ordinal);
                var visitedExpPaths = new HashSet<string>(StringComparer.Ordinal);
                var expQueue = new Queue<(List<string> Routes, List<RouteRecipientChoice> Recipients)>();
                expQueue.Enqueue((new List<string>(), new List<RouteRecipientChoice>()));
                visitedExpPaths.Add(string.Empty);

                int maxDepth = Math.Min(3, Math.Max(0, expSession.StartGoldVoucherAmount));
                int states = 0;
                while (expQueue.Count > 0 && states < 24)
                {
                    var (routes, recipients) = expQueue.Dequeue();
                    states++;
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
                                string.Join(";", recipients.Select(r => r.RouteId + "=" + EncodeExploreRecipient(r.ReceiverSubjectKey)));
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

                    if (routes.Count >= maxDepth) continue;
                    foreach (var nextRoute in (proj.RouteOptions ?? Array.Empty<RouteSelectionRouteOption>()))
                    {
                        if (!nextRoute.IsFrontier || nextRoute.FreeReason != RouteFreeReason.None || !nextRoute.CanAffordIfCharged ||
                            routes.Contains(nextRoute.RouteId) || nextRoute.EligibleRecipients.Count == 0)
                            continue;
                        var bestRec = SelectBestTollRecipient(view, playerId, nextRoute);
                        if (bestRec == null) continue;
                        var nr = new List<string>(routes) { nextRoute.RouteId };
                        string key = string.Join(",", nr.OrderBy(x => x, StringComparer.Ordinal));
                        if (!visitedExpPaths.Add(key)) continue;
                        var nrec = new List<RouteRecipientChoice>(recipients)
                        {
                            new RouteRecipientChoice(nextRoute.RouteId, bestRec.SubjectKey)
                        };
                        expQueue.Enqueue((nr, nrec));
                    }
                }
            }

            // H. 调度影响力（移动已有影响力；同一玩家所有自有影响力的合法目标槽集合由 placementRule 决定，仅计算一次）
            var ownInfluences = canDispatch ? clientState.Map.Influences.Where(i => i.PlayerId == playerId).ToList() : new List<InfluencePlacement>();
            if (ownInfluences.Count > 0)
            {
                bool legacyProjectionActive = YC.Domain.Items.ItemZoneLegacyProjection.IsActive(clientState);
                IReadOnlyList<string> sharedMoveTargets = legacyProjectionActive
                    ? influenceQuery.GetLegalMovementSlotIds(clientState, InfluenceIdentity.GetStableId(clientState, ownInfluences[0]))
                    : null;

                foreach (var inf in ownInfluences)
                {
                    string stableId = InfluenceIdentity.GetStableId(clientState, inf);
                    var moveTargets = sharedMoveTargets ?? influenceQuery.GetLegalMovementSlotIds(clientState, stableId);
                    foreach (string targetSlot in moveTargets)
                    {
                        if (string.Equals(targetSlot, inf.SlotId, StringComparison.Ordinal))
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
            }

            // I. 部署影响力（放置影响力到空位）
            if (canDeploy)
            {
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

            // J. 当处于受限主行动额度（例如额外获得的受限建设/探索额度且无可执行目标）或当前无其它合法主行动时，提供安全结束回合回退
            if (observation.Self.RestrictedMainActionsThisTurn > 0 || output.Count == 0)
            {
                var endCmd = new GameCommand { PlayerId = playerId, Kind = GameCommandKind.EndAction };
                TagBotActor(endCmd);
                output.Add(new BotCandidate
                {
                    CandidateId = "end_action:turn",
                    Category = "end_action",
                    CommandKind = GameCommandKind.EndAction,
                    Command = endCmd,
                    EffectSummary = new CandidateEffectSummary
                    {
                        IsDeclineOrEnd = true,
                        IsOptional = true,
                        SourceCategory = "end_action",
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

        private static string EncodeExploreRecipient(string subjectKey)
        {
            if (string.IsNullOrEmpty(subjectKey) || string.Equals(subjectKey, "bank", StringComparison.OrdinalIgnoreCase))
                return "-1";
            if (subjectKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase))
                return subjectKey.Substring("player:".Length);
            return subjectKey;
        }

        private static string ResolveItemDefinitionId(GameStateView view, string itemId)
        {
            return view.ItemZones?.Items?.FirstOrDefault(i => i.ItemId == itemId)?.DefinitionId ?? itemId;
        }

        private static bool LooksLikeLocationId(string id)
        {
            return !string.IsNullOrEmpty(id) && id.Length >= 3 && char.IsLetter(id[0]) && id.Contains("-");
        }

        private static readonly Regex EventAssetTokenRegex = new Regex(
            @"(?<qty>\d+)\s*(?:个|枚|点|张|颗)?\s*(?:你的|自己的|己方|任意)?\s*(?<asset>至纯源石|源石碎片|源石|源岩|异铁|金券|分|影响力|手牌|指令|声望|骰子)",
            RegexOptions.Compiled);

        private static readonly Regex CombinedBasicCostRegex = new Regex(
            @"合计\s*(?<qty>\d+)\s*(?:个|枚)?\s*(?<types>(?:源岩|源石碎片|源石|异铁)(?:\s*[/／、,，和与或]?\s*(?:源岩|源石碎片|源石|异铁))*)",
            RegexOptions.Compiled);

        private static readonly Regex UpgradeLevelsRegex = new Regex(
            @"(?:提升|升级)[^\d，。；,;]{0,4}(?<qty>\d+)\s*级",
            RegexOptions.Compiled);

        private static readonly Regex ActionVerbInfluenceRegex = new Regex(
            @"(?<verb>部署|放置|替换|移除|调度|移动)\s*(?:(?<qty>\d+)\s*(?:个|枚)?|(?<many>尽可能多的))?\s*(?<owner>你的|自己的|己方|你移动城市所在资源点|对手的?|敌方的?|其他玩家的?|任意)?\s*(?:(?<qty2>\d+)\s*(?:个|枚)?)?\s*(?:非?帮派)?\s*影响力",
            RegexOptions.Compiled);

        private void EnumerateResourceSaleCandidates(
            GameStateView view,
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            var ids = request.CandidateIds ?? new List<string>();
            var idSet = new HashSet<string>(ids, StringComparer.Ordinal);
            string[] resKeys = { "originium", "originium-shard", "iron", "pure-originium" };
            var maxByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string key in resKeys) maxByKey[key] = 0;

            foreach (string cid in ids)
            {
                var parts = cid.Split('|');
                if (parts.Length == 3 && parts[0] == "sale" && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int amt))
                {
                    if (maxByKey.TryGetValue(parts[1], out int prev) && amt > prev)
                        maxByKey[parts[1]] = amt;
                }
            }

            var emitted = new HashSet<string>(StringComparer.Ordinal);
            void TryEmitSale(int o, int s, int i, int p, string tag)
            {
                var chosen = new List<string>();
                if (o > 0) chosen.Add("sale|originium|" + o.ToString(CultureInfo.InvariantCulture));
                if (s > 0) chosen.Add("sale|originium-shard|" + s.ToString(CultureInfo.InvariantCulture));
                if (i > 0) chosen.Add("sale|iron|" + i.ToString(CultureInfo.InvariantCulture));
                if (p > 0) chosen.Add("sale|pure-originium|" + p.ToString(CultureInfo.InvariantCulture));
                if (chosen.Count == 0)
                {
                    if (!idSet.Contains("sale|originium|0")) return;
                    chosen.Add("sale|originium|0");
                }
                if (chosen.Count < request.MinSelections || chosen.Count > request.MaxSelections) return;
                if (chosen.Any(c => !idSet.Contains(c))) return;

                string key = string.Join(",", chosen);
                if (!emitted.Add(key)) return;

                int revenue = o * ResourceSaleService.OriginiumUnitPrice
                            + s * ResourceSaleService.OriginiumShardUnitPrice
                            + i * ResourceSaleService.IronUnitPrice
                            + p * ResourceSaleService.PureOriginiumUnitPrice;
                var delta = new AssetDelta
                {
                    Originium = -o,
                    OriginiumShard = -s,
                    Iron = -i,
                    PureOriginium = -p,
                    GoldVoucher = revenue
                };

                var cmd = CreateBaseAnswerCommand(request, playerId);
                cmd.OptionIds.AddRange(chosen);
                // 第三层消费预期：
                // 1) R5-R8 持有高倍率换分通道（如林/老妈L4）或普通资源临近终局折损时，积极变现非矿基础资源换金券；
                // 2) 若记牌器判定当前有前瞻建设/特效资源预留（如 R3 末攒土给莱茵/海德、攒碎给雷神），保护预留线不被跌破
                double saleLiqBonus = 0.0;
                var cons = activeStrategicContext?.Consumption;
                var selfResNow = view?.Players?.FirstOrDefault(pl => pl.PlayerId == playerId)?.Resources;
                if (cons != null && cons.ExcessBasicLiquidationPressure > 0.1 && p == 0 && (o + s + i) > 0 && revenue > 0)
                {
                    int curGold = selfResNow?.GoldVoucher ?? 0;
                    if (cons.HasGoldToScoreOutlet && curGold < cons.GoldReserveTarget)
                        saleLiqBonus = cons.ExcessBasicLiquidationPressure * Math.Min(10.0, revenue * 0.28);
                    else
                        saleLiqBonus = cons.ExcessBasicLiquidationPressure * Math.Min(6.0, revenue * 0.16);
                }
                int curRoundSell = Math.Max(1, view?.Round ?? 1);
                if (cons != null && selfResNow != null && curRoundSell <= 7 && (o + s + i) > 0)
                {
                    int breach = 0;
                    if (o > 0 && cons.ReservedOriginium > 0 && selfResNow.Originium - o < cons.ReservedOriginium)
                        breach += Math.Min(o, cons.ReservedOriginium - (selfResNow.Originium - o));
                    if (s > 0 && cons.ReservedShard > 0 && selfResNow.OriginiumShard - s < cons.ReservedShard)
                        breach += Math.Min(s, cons.ReservedShard - (selfResNow.OriginiumShard - s));
                    if (i > 0 && cons.ReservedIron > 0 && selfResNow.Iron - i < cons.ReservedIron)
                        breach += Math.Min(i, cons.ReservedIron - (selfResNow.Iron - i));
                    if (breach > 0)
                    {
                        double resScale = (activeValueProfile ?? defaultValueProfile).Profile?.StrategicTuning?.ReservationWeightScale ?? 1.0;
                        saleLiqBonus -= breach * 4.5 * resScale;
                    }
                }
                output.Add(new BotCandidate
                {
                    CandidateId = "sell:" + tag,
                    Category = "interaction.resource_sell",
                    CommandKind = GameCommandKind.AnswerInteraction,
                    Command = cmd,
                    RequestId = request.InteractionId,
                    RequestKind = request.Kind,
                    OptionIds = chosen,
                    MinSelections = request.MinSelections,
                    MaxSelections = request.MaxSelections,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "resource_sell",
                        SelfDelta = delta,
                        MechanismScoreBonus = saleLiqBonus,
                        IsExchange = true,
                        IsDeclineOrEnd = (o == 0 && s == 0 && i == 0 && p == 0),
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                });
            }

            int maxO = maxByKey["originium"];
            int maxS = maxByKey["originium-shard"];
            int maxI = maxByKey["iron"];
            int maxP = maxByKey["pure-originium"];

            // 1. 不卖（基线对照）
            TryEmitSale(0, 0, 0, 0, "none");

            // 2. 单资源小/余数/半数/全卖（含终局取整余数：9土/8碎/6铁）
            foreach (int v in new[] { 1, maxO % 9, maxO / 2, maxO })
                if (v > 0 && v <= maxO) TryEmitSale(v, 0, 0, 0, "o_" + v);
            foreach (int v in new[] { 1, maxS % 8, maxS / 2, maxS })
                if (v > 0 && v <= maxS) TryEmitSale(0, v, 0, 0, "s_" + v);
            foreach (int v in new[] { 1, maxI % 6, maxI / 2, maxI })
                if (v > 0 && v <= maxI) TryEmitSale(0, 0, v, 0, "i_" + v);
            if (maxP > 0) TryEmitSale(0, 0, 0, 1, "p_1");

            // 3. 组合方案：卖掉所有非计分零头 / 保留少量基础资源卖其余 / 全卖基础资源
            int remO = maxO % 9, remS = maxS % 8, remI = maxI % 6;
            if (remO + remS + remI > 0) TryEmitSale(remO, remS, remI, 0, "remainders");

            int surO = Math.Max(0, maxO - 2), surS = Math.Max(0, maxS - 2), surI = Math.Max(0, maxI - 2);
            if (surO + surS + surI > 0) TryEmitSale(surO, surS, surI, 0, "surplus_keep2");

            if (maxO + maxS + maxI > 0) TryEmitSale(maxO, maxS, maxI, 0, "all_basic");
        }

        private void EnrichSingleChoiceSummary(
            GameStateView view,
            InteractionView request,
            int playerId,
            string cid,
            string defId,
            CandidateEffectSummary summary)
        {
            if (summary == null || request == null) return;

            // 0. 条件式/可选支付确认（action.decline_effect）：
            // 仅当公开文本的“右式奖励”被完整解析出明确正收益时才直接按文本计价；
            // 若右式为复杂机制无法由正则完整量化（或仅展示左式费用模板），严禁标 Full，留交 ConditionPairEvaluator 避免把左式负费用当成整条条件而 67% 误拒！
            if (request.Kind == "action.decline_effect" && cid == "continue")
            {
                string promptKey = request.Presentation?.Prompt?.Key ?? string.Empty;
                bool isCostOnlyTemplate = promptKey == "core:resource.payment.condition.prompt" ||
                                          promptKey == "core:resource.payment.confirmation.prompt";
                if (!isCostOnlyTemplate)
                {
                    string promptText = ResolveTextRefTemplate(request.Presentation?.Prompt);
                    string normalizedPrompt = NormalizeIconMarkupToChinese(promptText);
                    if (!string.IsNullOrWhiteSpace(normalizedPrompt))
                    {
                        var vpCond = activeValueProfile ?? defaultValueProfile;
                        int condRound = Math.Max(1, view?.Round ?? 1);
                        int condSplit = normalizedPrompt.IndexOf("条件式", StringComparison.Ordinal);
                        if (condSplit >= 0)
                        {
                            string leftPart = normalizedPrompt.Substring(0, condSplit);
                            string rightPart = normalizedPrompt.Substring(condSplit + 3);
                            var leftSum = new CandidateEffectSummary();
                            var rightSum = new CandidateEffectSummary();
                            ApplyGenericRuleTextToSummary(leftPart, leftSum, defaultAsCost: true, view: view, selfPlayerId: playerId);
                            bool rightParsed = ApplyGenericRuleTextToSummary(rightPart, rightSum, defaultAsCost: false, view: view, selfPlayerId: playerId);
                            double rightVal = rightParsed
                                ? vpCond.EvaluateDelta(rightSum.SelfDelta, condRound, rightSum.IsExchange, rightSum.IncludesWholeActionBudget).TotalValue + rightSum.MechanismScoreBonus
                                : 0.0;
                            if (rightParsed && rightVal > 0.5)
                            {
                                AddAssetDelta(summary.SelfDelta, leftSum.SelfDelta);
                                AddAssetDelta(summary.SelfDelta, rightSum.SelfDelta);
                                summary.MechanismScoreBonus += leftSum.MechanismScoreBonus + rightSum.MechanismScoreBonus;
                                if (rightSum.IncludesWholeActionBudget) summary.IncludesWholeActionBudget = true;
                                if (rightSum.DirectPlayerImpacts.Count > 0) summary.DirectPlayerImpacts.AddRange(rightSum.DirectPlayerImpacts);
                                summary.CoverageLevel = ValuationCoverageLevel.Full;
                                summary.CoverageGaps.Clear();
                                return;
                            }
                        }
                        else
                        {
                            bool hasRewardSide = normalizedPrompt.Contains("获得") ||
                                                 normalizedPrompt.Contains("部署") ||
                                                 normalizedPrompt.Contains("放置") ||
                                                 normalizedPrompt.Contains("替换") ||
                                                 normalizedPrompt.Contains("升级") ||
                                                 normalizedPrompt.Contains("建设") ||
                                                 normalizedPrompt.Contains("特效");
                            if (hasRewardSide)
                            {
                                var trialSum = new CandidateEffectSummary();
                                if (ApplyGenericRuleTextToSummary(normalizedPrompt, trialSum, defaultAsCost: false, view: view, selfPlayerId: playerId))
                                {
                                    double trialVal = vpCond.EvaluateDelta(trialSum.SelfDelta, condRound, trialSum.IsExchange, trialSum.IncludesWholeActionBudget).TotalValue + trialSum.MechanismScoreBonus;
                                    // 仅当解析出了明确正收益、或无左式费用且成功解析时才覆盖 ConditionPairEvaluator
                                    if (trialVal > 0.5)
                                    {
                                        AddAssetDelta(summary.SelfDelta, trialSum.SelfDelta);
                                        summary.MechanismScoreBonus += trialSum.MechanismScoreBonus;
                                        if (trialSum.IncludesWholeActionBudget) summary.IncludesWholeActionBudget = true;
                                        if (trialSum.DirectPlayerImpacts.Count > 0) summary.DirectPlayerImpacts.AddRange(trialSum.DirectPlayerImpacts);
                                        summary.CoverageLevel = ValuationCoverageLevel.Full;
                                        summary.CoverageGaps.Clear();
                                        return;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // 1. 事件选项
            if (request.Kind == "event_card.option")
            {
                TryPopulateEventOptionSummary(cid, summary, view, playerId);
                return;
            }

            // 1b. 第三层保罗（P09）帮派循环目标优选：移除/替换己方影响力时优先选帮派标记，触发 P01 脚下免费补放非帮派子，净不损失影响力
            if ((request.Kind == "effect.influence.remove.target" || request.Kind == "effect.influence.replace.target") &&
                activeStrategicContext?.EntrepreneurPlan?.HasGangRecycleLoop == true &&
                view?.ItemZones?.Items != null)
            {
                var targetItem = view.ItemZones.Items.FirstOrDefault(i => i != null && string.Equals(i.ItemId, cid, StringComparison.Ordinal));
                if (targetItem != null &&
                    targetItem.OwnerSubject?.PlayerId == playerId &&
                    string.Equals(targetItem.TypeId, "entrepreneur.gang_marker", StringComparison.Ordinal))
                {
                    summary.MechanismScoreBonus += 14.0;
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 2. 角色使用模式/顺序（杜绝选 cancel/finish，优先 both，并对称评估策略与计谋两面）
            if (request.Kind == CharacterLifecycleService.ModeInteractionTypeId ||
                request.Kind == CharacterLifecycleService.SecondModeInteractionTypeId ||
                request.Kind == YC.Domain.Effects.LuaDomainEffectTypeIds.CharacterCardModeInteraction)
            {
                string cardDefId = ResolveActiveCharacterDefinitionId(view, request, playerId);
                double stratVal = EstimateCharacterModeValue(view, playerId, cardDefId, "strategy", request);
                double tactVal = EstimateCharacterModeValue(view, playerId, cardDefId, "tactic", request);
                if (cid == CharacterEffectModes.Both)
                    summary.MechanismScoreBonus = stratVal + tactVal + 4.0;
                else if (cid == CharacterEffectModes.Strategy)
                    summary.MechanismScoreBonus = stratVal;
                else if (cid == CharacterEffectModes.Tactic)
                    summary.MechanismScoreBonus = tactVal;
                else
                    summary.MechanismScoreBonus = 8.0;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            if (request.Kind == CharacterLifecycleService.OrderInteractionTypeId)
            {
                summary.MechanismScoreBonus = cid == CharacterEffectOrders.StrategyFirst ? 10.5 : 10.0;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 3. 设施落位（facility.build.placement）：接入 OneStepCityStyleEvaluator
            if (request.Kind == FacilityBuildEffectExecutor.PlacementInteractionType)
            {
                string facDefId = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "facilityId")?.Value?.StringValue ?? string.Empty;
                if (!string.IsNullOrEmpty(facDefId) && int.TryParse(cid, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotIdx))
                {
                    summary.FacilityDefinitionId = facDefId;
                    summary.CityBoardSlotIndex = slotIdx;
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 4. 设施选牌（额外建设 / 进场建设 / 供应槽选取）
            if (request.Kind == "facility.build.normal" ||
                request.Kind == "facility.entry.choice" ||
                request.Kind == "facility.supply.select")
            {
                string facId = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                if (!string.IsNullOrEmpty(facId) && FacilityCardDatabase.TryGet(facId, out var facDef) && facDef != null)
                {
                    var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
                    int round = Math.Max(1, view?.Round ?? 1);
                    var vp = activeValueProfile ?? defaultValueProfile;

                    summary.FacilityDefinitionId = facDef.FacilityId;
                    summary.CityBoardSlotIndex = -2; // 由 TacticalDecisionService 评估最佳空槽样式匹配
                    summary.SelfDelta.Score += facDef.Score;
                    if (facDef.OnBuiltReward != null)
                    {
                        foreach (var kv in facDef.OnBuiltReward.Enumerate())
                            summary.SelfDelta.AddResource(kv.Key, kv.Value);
                    }

                    // 常规付费额外建设（facility.build.normal）须扣除更优的可支付建造成本，避免把付费建房当白嫖
                    if (request.Kind == "facility.build.normal")
                    {
                        var resCostDelta = new AssetDelta();
                        if (facDef.ResourceCost != null)
                        {
                            foreach (var kv in facDef.ResourceCost.Enumerate())
                                resCostDelta.AddResource(kv.Key, -kv.Value);
                        }
                        var goldCostDelta = new AssetDelta { GoldVoucher = -facDef.GoldVoucherCost };
                        bool canPayRes = CanAffordDelta(selfPlayer?.Resources, resCostDelta);
                        bool canPayGold = facDef.GoldVoucherCost > 0 && CanAffordDelta(selfPlayer?.Resources, goldCostDelta);
                        if (canPayRes && canPayGold)
                        {
                            double rCost = round >= 7
                                ? -vp.EvaluateEndgameRoundingDelta(selfPlayer?.Resources, resCostDelta).TotalValue
                                : -vp.EvaluateDelta(resCostDelta, round, isExchange: false).TotalValue;
                            double gCost = round >= 7
                                ? -vp.EvaluateEndgameRoundingDelta(selfPlayer?.Resources, goldCostDelta).TotalValue
                                : -vp.EvaluateDelta(goldCostDelta, round, isExchange: false).TotalValue;
                            AddAssetDelta(summary.SelfDelta, rCost <= gCost ? resCostDelta : goldCostDelta);
                        }
                        else if (canPayRes)
                        {
                            AddAssetDelta(summary.SelfDelta, resCostDelta);
                        }
                        else if (canPayGold)
                        {
                            AddAssetDelta(summary.SelfDelta, goldCostDelta);
                        }
                        else
                        {
                            AddAssetDelta(summary.SelfDelta, resCostDelta);
                        }
                    }

                    // 第三层马丁（M13）图纸与叠放基建引导：
                    // - 1AB 塞牌进图纸（blueprint.choose_supply）优先挑红/蓝城市化与高分设施；
                    // - 常规建设多建资源类/低分垫底设施，为后续叠放与双核塔留底。
                    var entPlanFac = activeStrategicContext?.EntrepreneurPlan;
                    if (entPlanFac != null && entPlanFac.HasBlueprintStackPlan)
                    {
                        bool isRedOrBlue = string.Equals(facDef.Color, "red", StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(facDef.Color, "blue", StringComparison.OrdinalIgnoreCase);
                        bool isUrban = (!string.IsNullOrEmpty(facDef.Name) && facDef.Name.Contains("城市化")) ||
                                       (!string.IsNullOrEmpty(facDef.FacilityId) && facDef.FacilityId.IndexOf("urban", StringComparison.OrdinalIgnoreCase) >= 0);
                        if (request.Kind == "facility.supply.select" &&
                            !string.IsNullOrEmpty(request.PromptKey) &&
                            request.PromptKey.IndexOf("blueprint.choose_supply", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            entPlanFac.PreferUrbanizationRedBlueInBlueprint)
                        {
                            if (isRedOrBlue && isUrban) summary.MechanismScoreBonus += 13.0;
                            else if (isRedOrBlue && facDef.Score >= 2) summary.MechanismScoreBonus += 6.5;
                            else if (isUrban) summary.MechanismScoreBonus += 6.0;
                        }
                        else if (request.Kind == "facility.build.normal" && entPlanFac.PreferResourceFacilitiesForStackBase && Math.Max(1, view?.Round ?? 1) <= 4)
                        {
                            bool hasResReward = facDef.OnBuiltReward != null && facDef.OnBuiltReward.Enumerate().Any(kv => kv.Value > 0);
                            if (hasResReward) summary.MechanismScoreBonus += 4.5;
                        }
                    }

                    if (facDef.HasEntryEffect)
                    {
                        summary.SourceCategory = "facility.entry_effect";
                        string entryText = !string.IsNullOrWhiteSpace(facDef.EffectText) ? facDef.EffectText : facDef.Description;
                        var tmpEntry = new CandidateEffectSummary();
                        if (!string.IsNullOrWhiteSpace(entryText) &&
                            ApplyGenericRuleTextToSummary(entryText, tmpEntry, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId))
                        {
                            double ev = vp.EvaluateDelta(tmpEntry.SelfDelta, round, tmpEntry.IsExchange, tmpEntry.IncludesWholeActionBudget).TotalValue + tmpEntry.MechanismScoreBonus;
                            if (ev >= 8.0)
                            {
                                AddAssetDelta(summary.SelfDelta, tmpEntry.SelfDelta);
                                summary.MechanismScoreBonus += tmpEntry.MechanismScoreBonus;
                                if (tmpEntry.IncludesWholeActionBudget) summary.IncludesWholeActionBudget = true;
                                if (tmpEntry.DirectPlayerImpacts.Count > 0) summary.DirectPlayerImpacts.AddRange(tmpEntry.DirectPlayerImpacts);
                                summary.CoverageLevel = ValuationCoverageLevel.Full;
                                summary.CoverageGaps.Clear();
                            }
                            else
                            {
                                summary.CoverageLevel = ValuationCoverageLevel.Partial;
                            }
                        }
                        else
                        {
                            summary.CoverageLevel = ValuationCoverageLevel.Partial;
                        }
                    }
                    else
                    {
                        summary.CoverageLevel = ValuationCoverageLevel.Full;
                        summary.CoverageGaps.Clear();
                    }
                    return;
                }
            }

            // 4b. 供应区设施淘汰（round.supply.retire）：避免淘汰对自己样式加成高的牌，优先淘汰高分但己方不需要的牌
            if (request.Kind == ExpansionSetupFlow.SupplyRetirementInteraction)
            {
                string facId = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                if (!string.IsNullOrEmpty(facId) && FacilityCardDatabase.TryGet(facId, out var facDef) && facDef != null)
                {
                    var selfStyleFit = styleEvaluator.EvaluateBestSlotForFacility(view, playerId, facDef.FacilityId, string.Empty);
                    double selfNeed = (selfStyleFit?.BonusScore ?? 0.0) + (facDef.HasEntryEffect ? 4.0 : 0.0);
                    double denyValue = facDef.Score * 1.5;
                    summary.MechanismScoreBonus = denyValue - selfNeed * 0.8;
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 4c. 面板设施选择（facility.panel.select）：按提示区分破坏/移除类（挑低分）与触发/增益类（挑高分）
            if (request.Kind == FacilityPanelSelectionRequest.InteractionType)
            {
                FacilityCardDefinition facDef = null;
                if (int.TryParse(cid, NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotIdx))
                {
                    var built = view?.Map?.Facilities?.FirstOrDefault(f => f.PlayerId == playerId && f.CityBoardSlotIndex == slotIdx);
                    if (built != null && !string.IsNullOrEmpty(built.FacilityCardId))
                        FacilityCardDatabase.TryGet(built.FacilityCardId, out facDef);
                }
                if (facDef == null)
                {
                    string facId = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                    if (!string.IsNullOrEmpty(facId)) FacilityCardDatabase.TryGet(facId, out facDef);
                }
                if (facDef != null)
                {
                    string promptText = NormalizeIconMarkupToChinese(ResolveTextRefTemplate(request.Presentation?.Prompt));
                    bool isDestructive = promptText.Contains("移除") || promptText.Contains("弃置") || promptText.Contains("拆除") ||
                                         promptText.Contains("摧毁") || promptText.Contains("覆盖") || promptText.Contains("失去");
                    double facVal = facDef.Score * 3.0 + (facDef.HasEntryEffect ? 4.0 : 0.0);
                    summary.MechanismScoreBonus = isDestructive ? -facVal : facVal;
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 4d. 授勋/奖励选择（reward.choose）：从公开 Awards 定义读取描述并通用解析
            if (request.Kind == RewardAcquisitionFlow.InteractionTypeId)
            {
                string awardDefId = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                var awardDef = publicDefinitions?.Awards?.FirstOrDefault(a => a != null && string.Equals(a.DefinitionId, awardDefId, StringComparison.Ordinal));
                string awardText = awardDef != null
                    ? (ResolveTextKey(awardDef.DescriptionKey) + " " + ResolveTextKey(awardDef.TitleKey)).Trim()
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(awardText) && !string.IsNullOrEmpty(awardDefId))
                    awardText = ResolveTextKey("core:settlement." + awardDefId + ".description");
                if (!string.IsNullOrWhiteSpace(awardText) &&
                    ApplyGenericRuleTextToSummary(awardText, summary, defaultAsCost: false, view: view, selfPlayerId: playerId))
                {
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 5. 企业升级选择：引入四家企业当前等级维度，计算“解锁高阶特效相对当前全局最强特效的收益差 ΔS”+ 即时到达奖励 + 领先企业聚焦冲级（官方与 DIY 企业通用，不改基础表）
            if (request.Kind == "enterprise.upgrade" || request.Kind == "round.enterprise.upgrade")
            {
                int level = GetPlayerEnterpriseLevel(view, playerId, cid);
                if (level >= 0)
                {
                    string entDefId = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                    var allEntStates = GetAllPlayerEnterpriseStates(view, playerId);
                    double curBestSpecial = ComputeBestUnlockedEnterpriseSpecialValue(view, playerId, allEntStates);
                    int maxNonFullLevel = 0;
                    foreach (var st in allEntStates)
                    {
                        if (st.Level < 5 && st.Level > maxNonFullLevel) maxNonFullLevel = st.Level;
                    }
                    summary.MechanismScoreBonus = EvaluateEnterpriseUpgradeTargetScore(
                        view, playerId, entDefId, level, maxNonFullLevel, curBestSpecial);
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                    return;
                }
            }

            // 6. 企业特效选择：严格按该特效自身等级 specialLevel（而非企业当前等级 curLvl）估值 + 真实文本解析 + 左式可支付校验
            if (request.Kind == "enterprise.special")
            {
                var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
                int round = Math.Max(1, view?.Round ?? 1);
                var vp = activeValueProfile ?? defaultValueProfile;
                int idx = request.CandidateIds.IndexOf(cid);
                var specArr = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "candidateSpecialIds")?.Value;
                string specId = idx >= 0 && specArr?.Kind == NormalizedValueKind.Array && idx < specArr.Items.Count && specArr.Items[idx]?.Kind == NormalizedValueKind.String
                    ? specArr.Items[idx].StringValue
                    : string.Empty;

                int specialLevel = ExtractEnterpriseSpecialLevel(specId, cid);
                string specText = string.Empty;
                if (!string.IsNullOrEmpty(specId))
                {
                    specText = ResolveTextKey("core:" + specId.Replace(".special", ".description"));
                    if (string.IsNullOrWhiteSpace(specText))
                        specText = ResolveTextKey("core:condition." + specId);
                }

                bool affordable = true;
                bool parsedText = false;
                if (!string.IsNullOrWhiteSpace(specText))
                {
                    string normalizedSpec = NormalizeIconMarkupToChinese(specText);
                    int condSplit = normalizedSpec.IndexOf("条件式", StringComparison.Ordinal);
                    if (condSplit >= 0)
                    {
                        var leftSum = new CandidateEffectSummary();
                        var rightSum = new CandidateEffectSummary();
                        ApplyGenericRuleTextToSummary(normalizedSpec.Substring(0, condSplit), leftSum, defaultAsCost: true, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId);
                        affordable = CanAffordDelta(selfPlayer?.Resources, leftSum.SelfDelta);
                        bool rightOk = ApplyGenericRuleTextToSummary(normalizedSpec.Substring(condSplit + 3), rightSum, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId);
                        double rightVal = rightOk
                            ? vp.EvaluateDelta(rightSum.SelfDelta, round, rightSum.IsExchange, rightSum.IncludesWholeActionBudget).TotalValue + rightSum.MechanismScoreBonus
                            : 0.0;
                        if (rightOk && rightVal > 0.5)
                        {
                            AddAssetDelta(summary.SelfDelta, leftSum.SelfDelta);
                            AddAssetDelta(summary.SelfDelta, rightSum.SelfDelta);
                            summary.MechanismScoreBonus += leftSum.MechanismScoreBonus + rightSum.MechanismScoreBonus;
                            if (rightSum.IncludesWholeActionBudget) summary.IncludesWholeActionBudget = true;
                            if (rightSum.DirectPlayerImpacts.Count > 0) summary.DirectPlayerImpacts.AddRange(rightSum.DirectPlayerImpacts);
                            parsedText = true;
                        }
                    }
                    else
                    {
                        var fullSpecSum = new CandidateEffectSummary();
                        if (ApplyGenericRuleTextToSummary(normalizedSpec, fullSpecSum, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId))
                        {
                            affordable = CanAffordDelta(selfPlayer?.Resources, fullSpecSum.SelfDelta);
                            AddAssetDelta(summary.SelfDelta, fullSpecSum.SelfDelta);
                            summary.MechanismScoreBonus += fullSpecSum.MechanismScoreBonus;
                            if (fullSpecSum.IncludesWholeActionBudget) summary.IncludesWholeActionBudget = true;
                            if (fullSpecSum.DirectPlayerImpacts.Count > 0) summary.DirectPlayerImpacts.AddRange(fullSpecSum.DirectPlayerImpacts);
                            parsedText = true;
                        }
                    }
                }

                if (!affordable)
                {
                    summary.MechanismScoreBonus = -35.0;
                }
                else
                {
                    // 高阶特效（L3/L4/L5）自身机制倍率显著高于 L1，避免同企业内 L1 反压 L3/L4
                    double tierBonus = parsedText
                        ? specialLevel * 3.8
                        : 6.0 + specialLevel * 5.2;
                    summary.MechanismScoreBonus += tierBonus;

                    // 若该企业特效本身能再触发企业升级（如罗德岛 L1 另一家企业升 1 级 / 岩蹄 L2 / 同类 DIY 特效），
                    // 计入对应企业升级的实时进度差与前期连招放大价值，但不锁死——高阶 L4/L5 强特效解锁后自然反超
                    if (summary.SelfDelta.EnterpriseUpgradeCount > 0)
                    {
                        summary.MechanismScoreBonus += EvaluateBestEnterpriseUpgradeProgressionDelta(view, playerId, summary.SelfDelta.EnterpriseUpgradeCount);
                        if (round <= 5)
                        {
                            var allStatesForSpec = GetAllPlayerEnterpriseStates(view, playerId);
                            if (allStatesForSpec.Count(s => s.Level < 5) >= 2)
                            {
                                summary.MechanismScoreBonus += 4.0;
                            }
                        }
                    }
                    // 第三层消费预期：R5-R8 高倍率资源/金券换分企业特效（如老妈 L4 / 梅兰德 L3）优先变现换分
                    var consSpec = activeStrategicContext?.Consumption;
                    if (consSpec != null && consSpec.ScoreConversionBoost > 0.0 &&
                        (summary.SelfDelta.Score > 0 || summary.SelfDelta.PureOriginium > 0) &&
                        (summary.SelfDelta.GoldVoucher < 0 || summary.SelfDelta.Originium < 0 || summary.SelfDelta.Iron < 0 || summary.SelfDelta.OriginiumShard < 0))
                    {
                        summary.MechanismScoreBonus += consSpec.ScoreConversionBoost;
                    }
                }
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 6b. 企业家每回合抉择（round.entrepreneur.choose）：按文本目录通用解析候选能力描述 + 第三层跨回合节奏协同
            if (request.Kind == EntrepreneurFlow.FaceInteraction)
            {
                var candsArr = request.PromptParameters?.Properties.FirstOrDefault(p => p.Name == "abilitySourceCandidates")?.Value;
                if (candsArr?.Kind == NormalizedValueKind.Array && candsArr.Items != null)
                {
                    foreach (var entry in candsArr.Items)
                    {
                        if (entry?.Kind != NormalizedValueKind.Object) continue;
                        string entryCid = entry.Properties.FirstOrDefault(p => p.Name == "candidateId")?.Value?.StringValue ?? string.Empty;
                        if (entryCid != cid) continue;
                        string faceId = entry.Properties.FirstOrDefault(p => p.Name == "faceId")?.Value?.StringValue ?? string.Empty;
                        string faceDefId = entry.Properties.FirstOrDefault(p => p.Name == "definitionId")?.Value?.StringValue ?? string.Empty;
                        string faceText = ResolveEntrepreneurFaceText(faceDefId, faceId);
                        if (!string.IsNullOrWhiteSpace(faceText) && ApplyGenericRuleTextToSummary(faceText, summary, defaultAsCost: false, view: view, selfPlayerId: playerId))
                        {
                            // 第三层跨回合抉择协同（骰子哥 R5 优先 D05 减声望；马丁 R3 优先核心指挥塔；保罗 R1 优先 P01 帮派循环）
                            double faceSynScale = (activeValueProfile ?? defaultValueProfile).Profile?.ActiveEntrepreneurTuning?.RoundFaceSynergyScale ?? 1.0;
                            string normFace = NormalizeIconMarkupToChinese(faceText);
                            if (normFace.Contains("少支付1声望") || normFace.Contains("支付声望获得分数时"))
                                summary.MechanismScoreBonus += 12.0 * faceSynScale;
                            if (normFace.Contains("核心指挥塔"))
                                summary.MechanismScoreBonus += 12.0 * faceSynScale;
                            if (normFace.Contains("帮派影响力被移除或替换后"))
                                summary.MechanismScoreBonus += 11.0 * faceSynScale;
                            summary.CoverageLevel = ValuationCoverageLevel.Full;
                            summary.CoverageGaps.Clear();
                            return;
                        }
                    }
                }
            }

            // 7. 角色盖牌 / 干员特派选牌与退还 / 开局基础角色删牌
            if (request.Kind == "character.cover.card")
            {
                string charDef = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                summary.MechanismScoreBonus = EstimateCharacterDefinitionValue(view, playerId, charDef, checkCurrentAffordability: true);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == "operator.dispatch.choose")
            {
                // 干员特派选牌（与放弃直接拿 +1 分对比）：
                // 换牌真实收益 = max(0, 候选干员价值 - 本人当前可退还最弱角色牌价值) × 剩余回合期望有效出场次数
                // R1-R5 换入强干员可循环打出 2~4 次，净增超过 1 分(12 金)时积极拿牌；R6-R8 或候选平庸时果断拿 +1 分！
                string charDef = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                double candVal = EstimateCharacterDefinitionValue(view, playerId, charDef, checkCurrentAffordability: false);
                double minReturnVal = EstimateWeakestReturnableCharacterValue(view, playerId);
                int deckCount = activeStrategicContext?.CardTracker?.OwnTotalCharacterCount ?? 6;
                double expectedUses = YC.AI.Strategic.StrategicContextService.GetOperatorDispatchExpectedUses(
                    Math.Max(1, view?.Round ?? 1),
                    view?.Phase ?? GamePhase.ActionRound1,
                    deckCount);
                double dispScale = (activeValueProfile ?? defaultValueProfile).Profile?.StrategicTuning?.DispatchExpectedUsesScale ?? 1.0;
                double dispEffRatio = (activeValueProfile ?? defaultValueProfile).GetEffectConversionRatio("operator.dispatch", Math.Max(1, view?.Round ?? 1));
                double netUpgrade = Math.Max(0.0, candVal - minReturnVal);
                summary.MechanismScoreBonus = netUpgrade * expectedUses * dispScale * Math.Max(0.3, 1.0 + dispEffRatio);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == ExpansionSetupFlow.BasicCharacterInteraction)
            {
                // 开局基础角色选择：评估角色整局持有价值，不得因开局第 0 回合临时 0 钱而误杀带付费条件式的高价值角色
                string charDef = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                summary.MechanismScoreBonus = EstimateCharacterDefinitionValue(view, playerId, charDef, checkCurrentAffordability: false);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }
            if (request.Kind == "operator.dispatch.return")
            {
                // 干员特派退还：退还价值越低的牌得分越高（负向估值），避免误退山/玛恩纳/高阶干员
                string charDef = !string.IsNullOrEmpty(defId) ? defId : ResolveItemDefinitionId(view, cid);
                summary.MechanismScoreBonus = -EstimateCharacterDefinitionValue(view, playerId, charDef, checkCurrentAffordability: false);
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 8. 通用资源单选与 Presentation 选项文本解析（兼容 effect.choice.execute / character.ability.choice.reward / lua.choice 等）
            if (TryApplyResourceCandidateDelta(cid, summary))
            {
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            var optPres = request.Presentation?.Options?.FirstOrDefault(o => string.Equals(o.CandidateId, cid, StringComparison.Ordinal));
            if (optPres != null)
            {
                string optDesc = ResolveTextRefTemplate(optPres.Description);
                string optLabel = ResolveTextRefTemplate(optPres.Label);
                string optText = (optDesc + " " + optLabel).Trim();
                if (string.IsNullOrWhiteSpace(optText))
                    optText = ((optPres.Description?.Key ?? string.Empty) + " " + (optPres.Label?.Key ?? string.Empty)).Trim();
                if (!string.IsNullOrWhiteSpace(optText) && ApplyGenericRuleTextToSummary(optText, summary, defaultAsCost: false, view: view, selfPlayerId: playerId))
                {
                    summary.CoverageLevel = ValuationCoverageLevel.Full;
                    summary.CoverageGaps.Clear();
                }
            }
        }

        private void EnrichSettlementOptionSummary(
            GameStateView view,
            int playerId,
            CharacterSettlementOption opt,
            InteractionView activeRequest,
            CandidateEffectSummary summary,
            bool isOptionalInsertion)
        {
            if (opt == null || summary == null) return;
            var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            int round = Math.Max(1, view?.Round ?? 1);
            var vp = activeValueProfile ?? defaultValueProfile;

            if (opt.RequiredGoldVoucherAmount > 0)
            {
                summary.SelfDelta.GoldVoucher -= opt.RequiredGoldVoucherAmount;
            }

            // 1. 角色双发可选插入（例如持续区角色授予当前角色同时执行策略+计谋）：估值等于当前角色双面叠加收益，使其在模式选择窗口能胜过单面出牌
            if (isOptionalInsertion &&
                !string.IsNullOrEmpty(opt.OptionId) &&
                opt.OptionId.IndexOf(CharacterSettlementOptionQuery.DoubleUseActionId, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string activeCharDef = activeRequest != null ? ResolveActiveCharacterDefinitionId(view, activeRequest, playerId) : string.Empty;
                double stratVal = EstimateCharacterModeValue(view, playerId, activeCharDef, "strategy", activeRequest);
                double tactVal = EstimateCharacterModeValue(view, playerId, activeCharDef, "tactic", activeRequest);
                double goldCost = opt.RequiredGoldVoucherAmount > 0
                    ? -vp.EvaluateDelta(new AssetDelta { GoldVoucher = -opt.RequiredGoldVoucherAmount }, round, isExchange: false).TotalValue
                    : 0.0;
                bool canAffordGold = (selfPlayer?.Resources?.GoldVoucher ?? 0) >= opt.RequiredGoldVoucherAmount;
                summary.MechanismScoreBonus = canAffordGold ? (stratVal + tactVal + 6.0 - goldCost) : -30.0;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 2. 从 Presentation / DescriptionKey / TitleKey / AwardDefinition 解析通用文本
            //    注意：优先只取 Description，切勿把 Label 拼在后面（例如 Label 含“声望[条件式]分数”会引入第二个条件式把右式“获得1分”反号成 -1 分！）
            string text = string.Empty;
            if (opt.Presentation != null)
            {
                string d = ResolveTextRefTemplate(opt.Presentation.Description);
                string l = ResolveTextRefTemplate(opt.Presentation.Label);
                text = !string.IsNullOrWhiteSpace(d) ? d.Trim() : l.Trim();
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                string d = ResolveTextKey(opt.DescriptionKey);
                string l = ResolveTextKey(opt.TitleKey);
                text = !string.IsNullOrWhiteSpace(d) ? d.Trim() : l.Trim();
            }
            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrEmpty(opt.SourceDefinitionId))
            {
                var awardDef = publicDefinitions?.Awards?.FirstOrDefault(a => a != null && string.Equals(a.DefinitionId, opt.SourceDefinitionId, StringComparison.Ordinal));
                if (awardDef != null)
                {
                    string d = ResolveTextKey(awardDef.DescriptionKey);
                    string l = ResolveTextKey(awardDef.TitleKey);
                    text = !string.IsNullOrWhiteSpace(d) ? d.Trim() : l.Trim();
                }
                if (string.IsNullOrWhiteSpace(text))
                    text = ResolveTextKey("core:settlement." + opt.SourceDefinitionId + ".description");
            }

            string normalized = NormalizeIconMarkupToChinese(text);

            // 3. 支付替代/减免类可选插入：当处于支付窗口且文本表明减少/替代/免除费用时，给予明显高于纯负费用选项的正估值
            if (isOptionalInsertion && !string.IsNullOrWhiteSpace(normalized) &&
                (normalized.Contains("减免") || normalized.Contains("替代") || normalized.Contains("免除") ||
                 normalized.Contains("少支付") || normalized.Contains("免费") || normalized.Contains("同时执行") || normalized.Contains("双发")))
            {
                ApplyGenericRuleTextToSummary(normalized, summary, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId);
                if (CanAffordDelta(selfPlayer?.Resources, summary.SelfDelta))
                {
                    summary.MechanismScoreBonus += 12.0;
                }
                else
                {
                    summary.MechanismScoreBonus -= 30.0;
                }
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
                return;
            }

            // 4. 收尾结算选项文本若同时包含“立即①/其余常驻段”与“收尾阶段”，只解析“收尾阶段”之后的真实本步效果，
            //    避免把卡面前半段的立即扣分/减费误解析成当前收尾步成本（修复骰子哥 D01/D02 声望换分被误扣 -30 导致 0% 触发的 Bug）
            string parseText = normalized;
            if (!isOptionalInsertion && !string.IsNullOrWhiteSpace(parseText))
            {
                int cleanupPos = parseText.LastIndexOf("收尾阶段", StringComparison.Ordinal);
                if (cleanupPos >= 0)
                {
                    parseText = parseText.Substring(cleanupPos);
                }
            }

            if (!string.IsNullOrWhiteSpace(parseText) &&
                ApplyGenericRuleTextToSummary(parseText, summary, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId))
            {
                if (!CanAffordDelta(selfPlayer?.Resources, summary.SelfDelta))
                {
                    summary.MechanismScoreBonus -= 30.0;
                }
                // 第三层骰子哥声望节奏控制：R1-R4 未拿到 5A（D05 减声望）且声望未溢出时暂缓 3:1 提前换分；拿到 D05 或终局 R7-R8 积极兑现
                if (parseText.Contains("声望") && summary.SelfDelta.Score > 0)
                {
                    var entPlan = activeStrategicContext?.EntrepreneurPlan;
                    if (entPlan != null && entPlan.HoldPrestigeForDiscount)
                    {
                        summary.MechanismScoreBonus -= 22.0;
                    }
                    else if (entPlan != null && (entPlan.HasPrestigeDiscount || round >= 7))
                    {
                        summary.MechanismScoreBonus += entPlan.HasPrestigeDiscount ? 8.0 : 4.0;
                    }
                }
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
            }
        }

        private static bool TryApplyResourceCandidateDelta(string cid, CandidateEffectSummary summary)
        {
            if (string.IsNullOrEmpty(cid) || summary == null) return false;
            string low = cid.Trim().ToLowerInvariant();
            if (low == "originium" || low.EndsWith(".originium", StringComparison.Ordinal)) { summary.SelfDelta.Originium += 1; return true; }
            if (low == "originium-shard" || low == "originium_shard" || low == "originiumshard" || low.EndsWith(".originium-shard", StringComparison.Ordinal)) { summary.SelfDelta.OriginiumShard += 1; return true; }
            if (low == "iron" || low.EndsWith(".iron", StringComparison.Ordinal)) { summary.SelfDelta.Iron += 1; return true; }
            if (low == "pure-originium" || low == "pure_originium" || low == "pureoriginium" || low.EndsWith(".pure-originium", StringComparison.Ordinal)) { summary.SelfDelta.PureOriginium += 1; return true; }
            if (low == "gold" || low == "gold-voucher" || low == "gold_voucher" || low == "goldvoucher") { summary.SelfDelta.GoldVoucher += 1; return true; }
            return false;
        }

        private static readonly Regex SpecialLevelRegex = new Regex(@"level_(?<lvl>\d+)", RegexOptions.Compiled);

        private static int ExtractEnterpriseSpecialLevel(string specId, string fallbackCid)
        {
            if (!string.IsNullOrEmpty(specId))
            {
                var m = SpecialLevelRegex.Match(specId);
                if (m.Success && int.TryParse(m.Groups["lvl"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lvl) && lvl > 0)
                    return lvl;
            }
            if (!string.IsNullOrEmpty(fallbackCid))
            {
                var m = SpecialLevelRegex.Match(fallbackCid);
                if (m.Success && int.TryParse(m.Groups["lvl"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lvl) && lvl > 0)
                    return lvl;
            }
            return 1;
        }

        private static int GetMaxPlayerEnterpriseLevel(GameStateView view, int playerId)
        {
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null) return 0;
            string localId = "cooperation_" + playerId.ToString(CultureInfo.InvariantCulture);
            var trackZoneIds = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null &&
                                z.Zone.TemplateId == "core.zone.board_marker_track" &&
                                z.Zone.LocalZoneId == localId &&
                                z.Zone.OwnerPlayerId == playerId)
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);
            if (trackZoneIds.Count == 0) return 0;
            int maxLvl = 0;
            foreach (var marker in view.ItemZones.Items)
            {
                if (marker == null || !trackZoneIds.Contains(marker.ZoneId)) continue;
                if (!string.IsNullOrEmpty(marker.SlotId) &&
                    marker.SlotId.StartsWith("level_", StringComparison.Ordinal) &&
                    int.TryParse(marker.SlotId.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out int lvl) &&
                    lvl > maxLvl)
                {
                    maxLvl = lvl;
                }
            }
            return maxLvl;
        }

        private static int GetPlayerEnterpriseLevel(GameStateView view, int playerId, string enterpriseItemId)
        {
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || string.IsNullOrEmpty(enterpriseItemId))
                return -1;
            string localId = "cooperation_" + playerId.ToString(CultureInfo.InvariantCulture);
            var trackZone = view.ItemZones.Zones.FirstOrDefault(z =>
                z?.Zone != null &&
                z.Zone.ParentKind == ZoneParentKind.Item &&
                z.Zone.ParentId == enterpriseItemId &&
                z.Zone.TemplateId == "core.zone.board_marker_track" &&
                z.Zone.LocalZoneId == localId &&
                z.Zone.OwnerPlayerId == playerId);
            if (trackZone == null) return -1;
            var marker = view.ItemZones.Items.FirstOrDefault(i => i != null && i.ZoneId == trackZone.Zone.ZoneId);
            if (marker == null || string.IsNullOrEmpty(marker.SlotId) || !marker.SlotId.StartsWith("level_", StringComparison.Ordinal))
                return -1;
            return int.TryParse(marker.SlotId.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out int lvl) ? lvl : -1;
        }

        private List<(string ItemId, string DefId, int Level)> GetAllPlayerEnterpriseStates(GameStateView view, int playerId)
        {
            long rev = view?.StateRevision ?? -1;
            if (cachedPlayerEnterpriseStates != null && cachedEntStatePlayerId == playerId && cachedEntStateRevision == rev)
                return cachedPlayerEnterpriseStates;

            var list = new List<(string ItemId, string DefId, int Level)>();
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null) return list;
            string localId = "cooperation_" + playerId.ToString(CultureInfo.InvariantCulture);
            foreach (var z in view.ItemZones.Zones)
            {
                if (z?.Zone == null ||
                    z.Zone.ParentKind != ZoneParentKind.Item ||
                    z.Zone.TemplateId != "core.zone.board_marker_track" ||
                    z.Zone.LocalZoneId != localId ||
                    z.Zone.OwnerPlayerId != playerId)
                {
                    continue;
                }
                var marker = view.ItemZones.Items.FirstOrDefault(i => i != null && i.ZoneId == z.Zone.ZoneId);
                if (marker == null || string.IsNullOrEmpty(marker.SlotId) || !marker.SlotId.StartsWith("level_", StringComparison.Ordinal))
                    continue;
                if (!int.TryParse(marker.SlotId.Substring(6), NumberStyles.None, CultureInfo.InvariantCulture, out int lvl))
                    continue;
                string entItemId = z.Zone.ParentId;
                string entDefId = ResolveItemDefinitionId(view, entItemId);
                list.Add((entItemId, entDefId, lvl));
            }
            cachedEntStatePlayerId = playerId;
            cachedEntStateRevision = rev;
            cachedPlayerEnterpriseStates = list;
            return list;
        }

        private double EstimateEnterpriseLevelValue(
            GameStateView view,
            int playerId,
            string entDefId,
            int level,
            out bool isSpecial,
            out bool isReward)
        {
            isSpecial = false;
            isReward = false;
            if (string.IsNullOrEmpty(entDefId) || level < 1 || level > 5) return 0.0;

            int round = Math.Max(1, view?.Round ?? 1);
            var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            bool lowSupply = (selfPlayer?.InfluenceSupply ?? 20) <= 2;
            var cacheKey = (entDefId, level, round, lowSupply);
            if (enterpriseLevelEvalCache.TryGetValue(cacheKey, out var cached))
            {
                isSpecial = cached.IsSpec;
                isReward = cached.IsRew;
                return cached.Val;
            }

            var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(entDefId);
            var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == level);
            if (lvDef != null)
            {
                isSpecial = string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase);
                isReward = string.Equals(lvDef.Kind, "reward", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(lvDef.Kind, "department_reward", StringComparison.OrdinalIgnoreCase);
            }

            string desc = ResolveTextKey("core:" + entDefId + ".level_" + level.ToString(CultureInfo.InvariantCulture) + ".description");
            if (string.IsNullOrWhiteSpace(desc) && isSpecial)
                desc = ResolveTextKey("core:condition." + entDefId + ".level_" + level.ToString(CultureInfo.InvariantCulture) + ".special");

            if (lvDef == null)
            {
                string condKey = ResolveTextKey("core:condition." + entDefId + ".level_" + level.ToString(CultureInfo.InvariantCulture) + ".special");
                if (!string.IsNullOrWhiteSpace(condKey)) isSpecial = true;
                else isReward = true;
            }

            double parsedVal = 0.0;
            if (!string.IsNullOrWhiteSpace(desc))
            {
                var vp = activeValueProfile ?? defaultValueProfile;
                var tmp = new CandidateEffectSummary();
                if (ApplyGenericRuleTextToSummary(desc, tmp, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId))
                {
                    double raw = vp.EvaluateDelta(tmp.SelfDelta, round, tmp.IsExchange, tmp.IncludesWholeActionBudget).TotalValue + tmp.MechanismScoreBonus;
                    if (raw > 0.0) parsedVal = raw;
                }
            }

            double resultVal = parsedVal;
            if (isSpecial)
            {
                double tierFloor = 6.0 + level * 4.5;
                resultVal = parsedVal > 0.0 ? Math.Max(tierFloor, parsedVal + level * 2.2) : tierFloor;
            }
            else if (isReward)
            {
                bool isDeptReward = lvDef != null && string.Equals(lvDef.Kind, "department_reward", StringComparison.OrdinalIgnoreCase);
                double rewardFloor = isDeptReward ? (8.0 + level * 3.0) : (7.0 + level * 3.0);
                resultVal = Math.Max(rewardFloor, parsedVal);
            }
            enterpriseLevelEvalCache[cacheKey] = (resultVal, isSpecial, isReward);
            return resultVal;
        }

        private double ComputeBestUnlockedEnterpriseSpecialValue(
            GameStateView view,
            int playerId,
            List<(string ItemId, string DefId, int Level)> allStates)
        {
            double best = 0.0;
            if (allStates == null) return 0.0;
            foreach (var st in allStates)
            {
                for (int lv = 1; lv <= st.Level && lv <= 5; lv++)
                {
                    double v = EstimateEnterpriseLevelValue(view, playerId, st.DefId, lv, out bool isSpec, out _);
                    if (isSpec && v > best) best = v;
                }
            }
            return best;
        }

        /// <summary>
        /// 第二层企业特效前瞻：扫描玩家当前全部已解锁企业特效，按与内层选特效完全一致的条件式左式可支付校验（含扣分门槛），
        /// 计算当前真正可支付且可执行的 Top-N 具体特效真实净值之和（官方与 DIY 通用；无可用特效时返回 0）。
        /// </summary>
        private double EvaluateBestAffordableEnterpriseSpecialValue(
            GameStateView view,
            int playerId,
            out bool hasAffordableSpecial,
            int topCount = 1)
        {
            hasAffordableSpecial = false;
            if (view == null || playerId <= 0 || topCount <= 0) return 0.0;

            var allStates = GetAllPlayerEnterpriseStates(view, playerId);
            if (allStates == null || allStates.Count == 0) return 0.0;

            var selfPlayer = view.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            int round = Math.Max(1, view.Round);
            var vp = activeValueProfile ?? defaultValueProfile;
            var cons = activeStrategicContext?.Consumption;
            var affordableValues = new List<double>();

            foreach (var st in allStates)
            {
                if (st.Level <= 0) continue;
                var entDef = effectRegistry?.EnterpriseDefinitions?.FindEnterprise(st.DefId);
                for (int lv = 1; lv <= st.Level && lv <= 5; lv++)
                {
                    var lvDef = entDef?.Levels?.FirstOrDefault(x => x != null && x.Level == lv);
                    bool isSpec = lvDef != null && string.Equals(lvDef.Kind, "special", StringComparison.OrdinalIgnoreCase);
                    string desc = ResolveTextKey("core:" + st.DefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".description");
                    string condDesc = ResolveTextKey("core:condition." + st.DefId + ".level_" + lv.ToString(CultureInfo.InvariantCulture) + ".special");
                    if (lvDef == null)
                    {
                        isSpec = !string.IsNullOrWhiteSpace(condDesc);
                    }
                    if (!isSpec) continue;
                    if (string.IsNullOrWhiteSpace(desc)) desc = condDesc;

                    double specVal = 0.0;
                    bool affordable = true;
                    bool parsed = false;

                    if (!string.IsNullOrWhiteSpace(desc))
                    {
                        string normalizedSpec = NormalizeIconMarkupToChinese(desc);
                        int condSplit = normalizedSpec.IndexOf("条件式", StringComparison.Ordinal);
                        if (condSplit >= 0)
                        {
                            var leftSum = new CandidateEffectSummary();
                            var rightSum = new CandidateEffectSummary();
                            ApplyGenericRuleTextToSummary(normalizedSpec.Substring(0, condSplit), leftSum, defaultAsCost: true, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId, allowSpecialLookahead: false);
                            affordable = CanAffordDelta(selfPlayer?.Resources, leftSum.SelfDelta) &&
                                         (leftSum.SelfDelta.Score >= 0 || (selfPlayer?.Score ?? 0) >= -leftSum.SelfDelta.Score);
                            if (!affordable) continue;

                            bool rightOk = ApplyGenericRuleTextToSummary(normalizedSpec.Substring(condSplit + 3), rightSum, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId, allowSpecialLookahead: false);
                            if (rightOk)
                            {
                                var combined = new CandidateEffectSummary { IsExchange = rightSum.IsExchange, IncludesWholeActionBudget = rightSum.IncludesWholeActionBudget };
                                AddAssetDelta(combined.SelfDelta, leftSum.SelfDelta);
                                AddAssetDelta(combined.SelfDelta, rightSum.SelfDelta);
                                combined.MechanismScoreBonus = leftSum.MechanismScoreBonus + rightSum.MechanismScoreBonus;
                                specVal = vp.EvaluateDelta(combined.SelfDelta, round, combined.IsExchange, combined.IncludesWholeActionBudget).TotalValue + combined.MechanismScoreBonus;
                                if (cons != null && cons.ScoreConversionBoost > 0.0 &&
                                    (rightSum.SelfDelta.Score > 0 || rightSum.SelfDelta.PureOriginium > 0) &&
                                    (leftSum.SelfDelta.GoldVoucher < 0 || leftSum.SelfDelta.Originium < 0 || leftSum.SelfDelta.Iron < 0 || leftSum.SelfDelta.OriginiumShard < 0))
                                {
                                    specVal += cons.ScoreConversionBoost;
                                }
                                // 记牌器协同：建房类企业特效（如海德 L4 / 雷神 L3）且供应区正摆着“入场触发企业特效”的办事处时，叠加循环补动连锁价值
                                var trackerSpec = activeStrategicContext?.CardTracker;
                                if (trackerSpec != null && trackerSpec.SupplyEnterpriseSpecialFacilityCount > 0 &&
                                    (normalizedSpec.Contains("建设") || normalizedSpec.Contains("建造")))
                                {
                                    specVal += 10.0;
                                }
                                parsed = true;
                            }
                        }
                        else
                        {
                            var fullSum = new CandidateEffectSummary();
                            if (ApplyGenericRuleTextToSummary(normalizedSpec, fullSum, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId, allowSpecialLookahead: false))
                            {
                                affordable = CanAffordDelta(selfPlayer?.Resources, fullSum.SelfDelta) &&
                                             (fullSum.SelfDelta.Score >= 0 || (selfPlayer?.Score ?? 0) >= -fullSum.SelfDelta.Score);
                                if (!affordable) continue;

                                specVal = vp.EvaluateDelta(fullSum.SelfDelta, round, fullSum.IsExchange, fullSum.IncludesWholeActionBudget).TotalValue + fullSum.MechanismScoreBonus;
                                if (fullSum.DirectPlayerImpacts.Count > 0)
                                {
                                    foreach (var imp in fullSum.DirectPlayerImpacts)
                                    {
                                        if (imp.TargetPlayerId == playerId || imp.IsUnknownAmount) continue;
                                        double oppV = vp.EvaluateDelta(imp.TargetDelta, round, isExchange: false).TotalValue;
                                        if (oppV < 0) specVal += (-oppV) * vp.Profile.OpponentHarmWeight;
                                        else if (oppV > 0) specVal -= oppV * vp.Profile.OpponentHarmWeight * 0.6;
                                    }
                                }
                                parsed = true;
                            }
                        }
                    }

                    if (!parsed)
                    {
                        // 复杂无显式数值文本的特效（如莱茵切科室、罗德岛回牌等）：按等级给予克制保底估值
                        specVal = 6.0 + lv * 3.0;
                    }
                    affordableValues.Add(specVal);
                }
            }

            if (affordableValues.Count == 0) return 0.0;

            affordableValues.Sort((a, b) => b.CompareTo(a));
            hasAffordableSpecial = true;
            double sum = 0.0;
            int take = Math.Min(topCount, affordableValues.Count);
            for (int i = 0; i < take; i++)
            {
                if (affordableValues[i] > 0.0 || i == 0)
                    sum += affordableValues[i];
            }
            return sum;
        }

        /// <summary>
        /// 计算将某企业从 curLevel 升 1 级的客观全轨进度收益（不含集中冲级决胜加权）：
        /// 1. 立即到达 curLevel+1 的奖励，或解锁特效相对当前四企业最强特效的净收益差 ΔS = max(0, S_new - S_best) × 预期触发次数；
        /// 2. 全轨里程碑牵引（curLevel+2 .. L5）：越接近高级特效或 L5 大奖，前进一步带来的折现跃迁越大，自动跨过空白过渡级并持续聚焦冲顶；
        /// 3. 残局（R7-R8）对剩余回合不可达的远期里程碑平滑衰减，避免 R8 浪费行动开空壳 L1。
        /// </summary>
        private double EvaluateEnterpriseUpgradeRawProgressionValue(
            GameStateView view,
            int playerId,
            string entDefId,
            int curLevel,
            double curBestSpecial)
        {
            if (curLevel < 0 || curLevel >= 5) return -5.0;
            int round = Math.Max(1, view?.Round ?? 1);
            int maxReachableSteps = round <= 4 ? 5 : (round == 5 ? 4 : (round == 6 ? 3 : (round == 7 ? 2 : 1)));
            double baseFutureTriggers = Math.Max(0.45, Math.Min(2.0, (9 - round) * 0.34));

            double raw = 0.0;
            for (int lv = curLevel + 1; lv <= 5; lv++)
            {
                int dist = lv - curLevel; // 1 = 本次升级立即到达；2..5 = 未来第 dist 步到达
                double v = EstimateEnterpriseLevelValue(view, playerId, entDefId, lv, out bool isSpec, out bool isRew);
                if (!isSpec && !isRew) continue; // empty 过渡级自身为 0，依靠后方里程碑牵引跨过

                double milestoneVal = 0.0;
                if (isRew)
                {
                    milestoneVal = Math.Min(40.0, v);
                }
                else if (isSpec)
                {
                    double delayedTriggers = Math.Max(0.35, baseFutureTriggers - (dist - 1) * 0.25);
                    double specialGain = Math.Max(0.0, v - curBestSpecial);
                    milestoneVal = Math.Min(36.0, specialGain * delayedTriggers + v * 0.15);
                }

                // 严格守恒的折现边际权重：d=1 拿全额到达收益，d=2..5 为前进一步带来的折现跃迁 (1-γ)γ^(d-1)，避免低级多段叠加虚高反超 L4→L5
                double stepWeight = dist == 1 ? 1.00
                    : dist == 2 ? 0.22
                    : dist == 3 ? 0.13
                    : dist == 4 ? 0.07
                    : 0.04;
                if (dist > maxReachableSteps)
                {
                    stepWeight *= 0.25;
                }
                raw += milestoneVal * stepWeight;
            }
            return raw;
        }

        private double EvaluateEnterpriseUpgradeTargetScore(
            GameStateView view,
            int playerId,
            string entDefId,
            int curLevel,
            int maxNonFullLevel,
            double curBestSpecial)
        {
            if (curLevel < 0 || curLevel >= 5) return -5.0;
            int round = Math.Max(1, view?.Round ?? 1);
            double score = EvaluateEnterpriseUpgradeRawProgressionValue(view, playerId, entDefId, curLevel, curBestSpecial);

            // 1. 第三层战略软引导（不强制指定，仅提供跨回合主攻/次选偏向与前期“升 A 解锁加速特效再喂 B”连招识别）
            var focus = activeStrategicContext?.EnterpriseFocus;
            if (focus != null && !string.IsNullOrEmpty(entDefId))
            {
                if (string.Equals(entDefId, focus.PrimaryEnterpriseDefId, StringComparison.Ordinal))
                {
                    score += 4.5;
                }
                else if (string.Equals(entDefId, focus.SecondaryEnterpriseDefId, StringComparison.Ordinal))
                {
                    score += 1.5;
                }

                // 前期升级加速引擎解锁（例如罗德岛 L1 另一家企业升 1 级）：
                // 仅在尚未解锁到目标级且前期尚有其他未满级企业可被喂养时生效；解锁完毕后立即归零，自然切回主攻企业冲顶！
                if (!string.IsNullOrEmpty(focus.OpeningAcceleratorDefId) &&
                    string.Equals(entDefId, focus.OpeningAcceleratorDefId, StringComparison.Ordinal) &&
                    curLevel < focus.AcceleratorTargetLevel &&
                    round <= 5)
                {
                    var allStates = GetAllPlayerEnterpriseStates(view, playerId);
                    bool hasOtherNonFull = allStates.Any(s => !string.Equals(s.DefId, entDefId, StringComparison.Ordinal) && s.Level < 5);
                    if (hasOtherNonFull)
                    {
                        double unlockBonus = focus.AcceleratorTargetLevel == 1 ? 8.5 : 5.0;
                        // 若手牌/盖牌区持有可触发企业特效的角色（如山计谋“升1+触发特效”），解锁引擎可直接形成“升1出1变两升级”连招
                        if (HasEnterpriseSpecialTriggerInHandOrCovered(view, playerId))
                        {
                            unlockBonus += 7.0;
                        }
                        score += unlockBonus;
                    }
                }
            }

            // 2. 领先非满级企业温和集中冲级加权（软倾向，不锁死其他高收益组合）
            if (maxNonFullLevel > 0)
            {
                if (curLevel == maxNonFullLevel)
                {
                    score += 3.5 + curLevel * 1.5;
                }
                else if (curLevel > 0)
                {
                    score += curLevel * 0.8;
                }
            }
            return score;
        }

        private bool HasEnterpriseSpecialTriggerInHandOrCovered(GameStateView view, int playerId)
        {
            if (cachedHasSpecialTrigger.HasValue && cachedEntStatePlayerId == playerId && cachedEntStateRevision == (view?.StateRevision ?? -1))
                return cachedHasSpecialTrigger.Value;
            bool found = false;
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0) return false;
            var handOrCoveredZones = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null &&
                                z.Zone.OwnerPlayerId == playerId &&
                                (z.Zone.LocalZoneId == "character_hand" || z.Zone.LocalZoneId == "character_covered"))
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);
            if (handOrCoveredZones.Count == 0)
            {
                cachedHasSpecialTrigger = false;
                return false;
            }

            foreach (var item in view.ItemZones.Items)
            {
                if (item == null || string.IsNullOrEmpty(item.DefinitionId) || !handOrCoveredZones.Contains(item.ZoneId))
                    continue;
                string defId = item.DefinitionId;
                for (int mi = 0; mi < 2; mi++)
                {
                    string mode = mi == 0 ? "strategy" : "tactic";
                    if (LuaValuationByContentId.TryGetValue(defId + "." + mode, out var luaSum) &&
                        luaSum?.SelfDelta != null &&
                        luaSum.SelfDelta.EnterpriseSpecialCount > 0)
                    {
                        found = true;
                        break;
                    }
                    string txt = ResolveTextKey("core:character." + defId + "." + mode + ".description");
                    if (!string.IsNullOrWhiteSpace(txt) && (txt.Contains("enterprise_special") || txt.Contains("企业特效")))
                    {
                        found = true;
                        break;
                    }
                }
                if (found) break;
            }
            cachedHasSpecialTrigger = found;
            return found;
        }

        /// <summary>
        /// 局部评估“此刻获得 N 次企业升级”相对中性基准升级的额外收益差（仅用于行动/事件/角色出牌判断，绝不改动基础数值表）。
        /// </summary>
        private double EvaluateBestEnterpriseUpgradeProgressionDelta(GameStateView view, int playerId, int upgradeCount)
        {
            if (upgradeCount <= 0) return 0.0;
            int clampedCount = Math.Min(2, upgradeCount);
            long rev = view?.StateRevision ?? -1;
            if (cachedEntStatePlayerId == playerId && cachedEntStateRevision == rev)
            {
                if (clampedCount == 1 && !double.IsNaN(cachedUpgradeProgDelta1)) return cachedUpgradeProgDelta1;
                if (clampedCount == 2 && !double.IsNaN(cachedUpgradeProgDelta2)) return cachedUpgradeProgDelta2;
            }

            var allStates = GetAllPlayerEnterpriseStates(view, playerId);
            if (allStates.Count == 0) return 0.0;

            var vp = activeValueProfile ?? defaultValueProfile;
            int round = Math.Max(1, view?.Round ?? 1);
            double baseRef = Math.Max(8.0, vp.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, round, isExchange: false).TotalValue);

            bool anyUpgradeable = allStates.Any(s => s.Level >= 0 && s.Level < 5);
            if (!anyUpgradeable) return -baseRef * upgradeCount;

            double curBestSpecial = ComputeBestUnlockedEnterpriseSpecialValue(view, playerId, allStates);

            double bestRawProg = 0.0;
            foreach (var st in allStates)
            {
                if (st.Level < 0 || st.Level >= 5) continue;
                double raw = EvaluateEnterpriseUpgradeRawProgressionValue(view, playerId, st.DefId, st.Level, curBestSpecial);
                if (raw > bestRawProg) bestRawProg = raw;
            }

            // 温和有界修正：临近高阶特效 ΔS 跃迁或 L5 大奖时给适度正加成（最高 +5.5），不压垮建设/探索经济；
            // R1-R6 只要尚有未满级企业下限为 0；R7-R8 无可达奖励时温和衰减（最低 -2.0）。
            double neutralRef = baseRef * 1.45;
            double delta = (bestRawProg - neutralRef) * 0.30;
            double minDelta = round >= 7 ? -2.0 : 0.0;
            double perUpgradeDelta = Math.Max(minDelta, Math.Min(5.5, delta));
            cachedUpgradeProgDelta1 = perUpgradeDelta;
            cachedUpgradeProgDelta2 = perUpgradeDelta * 2.0;
            return perUpgradeDelta * clampedCount;
        }

        private static string ResolveActiveCharacterDefinitionId(GameStateView view, InteractionView request, int playerId)
        {
            var cardParam = request?.PromptParameters?.Properties?.FirstOrDefault(p => p.Name == "cardInstanceId")?.Value;
            string paramCardId = cardParam?.Kind == NormalizedValueKind.StableReference
                ? cardParam.ReferenceId
                : cardParam?.Kind == NormalizedValueKind.String ? cardParam.StringValue : string.Empty;
            if (!string.IsNullOrEmpty(paramCardId))
                return ResolveItemDefinitionId(view, paramCardId);

            var use = view?.CharacterUses?.FirstOrDefault(u => u != null && u.OwnerEffectId == request.OwnerEffectId)
                   ?? view?.CharacterUses?.LastOrDefault(u => u != null && u.ExecutingPlayerId == playerId && !u.Finished);
            if (use == null || string.IsNullOrEmpty(use.CardInstanceId)) return string.Empty;
            return ResolveItemDefinitionId(view, use.CardInstanceId);
        }

        private static int CountPlayerStyleMarkers(GameStateView view, int playerId, string styleDefId, string sourceItemId)
        {
            if (view == null) return 0;
            int count = 0;

            // 优先从实体区域树统计真实放在该城市样式牌子区域上的本玩家标记数（避免 DeclaredCityStyles.Count 永远为 1 掩盖 2~3 枚真实标记）
            if (view.ItemZones?.Zones != null && view.ItemZones.Items != null)
            {
                var targetStyleItemIds = new HashSet<string>(StringComparer.Ordinal);
                if (!string.IsNullOrEmpty(sourceItemId))
                {
                    targetStyleItemIds.Add(sourceItemId);
                }
                if (targetStyleItemIds.Count == 0 && !string.IsNullOrEmpty(styleDefId))
                {
                    foreach (var it in view.ItemZones.Items)
                    {
                        if (it != null && string.Equals(it.DefinitionId, styleDefId, StringComparison.Ordinal))
                            targetStyleItemIds.Add(it.ItemId);
                    }
                }
                if (targetStyleItemIds.Count > 0)
                {
                    var childZoneIds = new HashSet<string>(
                        view.ItemZones.Zones
                            .Where(z => z?.Zone != null && z.Zone.ParentKind == ZoneParentKind.Item && targetStyleItemIds.Contains(z.Zone.ParentId))
                            .Select(z => z.Zone.ZoneId),
                        StringComparer.Ordinal);
                    if (childZoneIds.Count > 0)
                    {
                        count = view.ItemZones.Items.Count(i =>
                            i != null && childZoneIds.Contains(i.ZoneId) &&
                            i.OwnerSubject != null && i.OwnerSubject.Kind == ItemSubjectKind.Player && i.OwnerSubject.PlayerId == playerId);
                    }
                }
            }

            if (count <= 0)
            {
                var self = view.Players?.FirstOrDefault(p => p.PlayerId == playerId);
                if (self?.DeclaredCityStyles != null && !string.IsNullOrEmpty(styleDefId))
                {
                    count = self.DeclaredCityStyles.Count(d => d != null && string.Equals(d.CityStyleId, styleDefId, StringComparison.Ordinal));
                }
            }
            return count;
        }

        private bool HasActivePaymentSubstitutionText(GameStateView view, int playerId, bool isMoveCity)
        {
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null) return false;
            var activeModZones = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null &&
                        (z.Zone.TemplateId == "core.zone.character_persistent" ||
                         z.Zone.TemplateId == "core.zone.player_rewards" ||
                         z.Zone.TemplateId == "core.zone.entrepreneur_cards"))
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);
            if (activeModZones.Count == 0) return false;

            foreach (var item in view.ItemZones.Items)
            {
                if (item == null || !activeModZones.Contains(item.ZoneId)) continue;
                if (item.ControllerSubject == null || item.ControllerSubject.Kind != ItemSubjectKind.Player || item.ControllerSubject.PlayerId != playerId) continue;
                string defId = item.DefinitionId ?? string.Empty;
                if (defId.Length == 0) continue;

                var texts = new List<string>();
                var charDef = publicDefinitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, defId, StringComparison.Ordinal))
                           ?? CharacterCardDatabase.Get(defId);
                if (charDef?.PersistentModes != null)
                {
                    foreach (var pm in charDef.PersistentModes)
                    {
                        if (pm != null && !string.IsNullOrEmpty(pm.DescriptionKey))
                            texts.Add(ResolveTextKey(pm.DescriptionKey));
                    }
                }
                var awardDef = publicDefinitions?.Awards?.FirstOrDefault(a => a != null && string.Equals(a.DefinitionId, defId, StringComparison.Ordinal));
                if (awardDef != null && !string.IsNullOrEmpty(awardDef.DescriptionKey))
                    texts.Add(ResolveTextKey(awardDef.DescriptionKey));

                foreach (string raw in texts)
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string txt = NormalizeIconMarkupToChinese(raw);
                    bool mentionsSub = txt.Contains("替代") || txt.Contains("代替") || txt.Contains("减免") || txt.Contains("少支付") || txt.Contains("改为支付");
                    if (!mentionsSub) continue;
                    if (!isMoveCity || txt.Contains("移动城市") || Regex.IsMatch(txt, @"(?<!至纯)源石") || txt.Contains("支付资源") || txt.Contains("任何费用") || txt.Contains("资源费用"))
                        return true;
                }
            }
            return false;
        }

        private void EnumerateNormalEffectBuildCandidates(
            GameStateView view,
            InteractionView request,
            int playerId,
            List<BotCandidate> output)
        {
            var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            string promptExpectedZone = request.PromptParameters?.Properties
                ?.FirstOrDefault(p => p.Name == "expectedSourceZoneId")?.Value?.StringValue ?? string.Empty;
            bool hasPaymentSub = HasActivePaymentSubstitutionText(view, playerId, isMoveCity: false);

            // 预收集本玩家已建唯一设施组与城市面板占用槽位，提前过滤必报 invalid_build_slot 的候选
            var builtUniqueGroups = new HashSet<string>(StringComparer.Ordinal);
            var occupiedSlots = new HashSet<int>();
            if (view?.Map?.Facilities != null)
            {
                foreach (var bf in view.Map.Facilities)
                {
                    if (bf == null || bf.PlayerId != playerId) continue;
                    if (bf.CityBoardSlotIndex >= 0) occupiedSlots.Add(bf.CityBoardSlotIndex);
                    if (!string.IsNullOrEmpty(bf.FacilityCardId) &&
                        FacilityCardDatabase.TryGet(bf.FacilityCardId, out var builtDef) &&
                        builtDef != null && builtDef.Unique)
                    {
                        builtUniqueGroups.Add(string.IsNullOrEmpty(builtDef.UniqueGroupId) ? builtDef.FacilityId : builtDef.UniqueGroupId);
                    }
                }
            }
            bool boardFull = occupiedSlots.Count >= BuildFacilityService.CityBoardSlotCount;
            bool allowStackBuild = view?.ItemZones?.Items != null &&
                                   view.ItemZones.Items.Any(i => i != null &&
                                       i.ControllerSubject != null && i.ControllerSubject.Kind == ItemSubjectKind.Player &&
                                       i.ControllerSubject.PlayerId == playerId &&
                                       !string.IsNullOrEmpty(i.DefinitionId) &&
                                       i.DefinitionId.StartsWith("entrepreneur.", StringComparison.Ordinal));

            int addedPayable = 0;
            BotCandidate fallbackCandidate = null;
            foreach (string cid in request.CandidateIds)
            {
                if (string.IsNullOrEmpty(cid) || cid == "choice.skip" || cid == "decline") continue;
                var item = view?.ItemZones?.Items?.FirstOrDefault(i => i != null && string.Equals(i.ItemId, cid, StringComparison.Ordinal));
                string sourceZoneId = !string.IsNullOrEmpty(promptExpectedZone) ? promptExpectedZone : (item?.ZoneId ?? string.Empty);
                if (string.IsNullOrEmpty(sourceZoneId)) continue;

                string defId = !string.IsNullOrEmpty(item?.DefinitionId) ? item.DefinitionId : ResolveCandidateDefinitionId(view, request, cid);
                FacilityCardDefinition facDef = null;
                if (!string.IsNullOrEmpty(defId)) FacilityCardDatabase.TryGet(defId, out facDef);
                if (facDef != null && facDef.Unique && builtUniqueGroups.Contains(string.IsNullOrEmpty(facDef.UniqueGroupId) ? facDef.FacilityId : facDef.UniqueGroupId))
                    continue;
                if (boardFull && !allowStackBuild)
                    continue;

                var resCostDelta = new AssetDelta();
                if (facDef?.ResourceCost != null)
                {
                    foreach (var kv in facDef.ResourceCost.Enumerate())
                        resCostDelta.AddResource(kv.Key, -kv.Value);
                }
                var goldCostDelta = new AssetDelta { GoldVoucher = -(facDef?.GoldVoucherCost ?? 0) };
                bool canPayRes = facDef != null && CanAffordDelta(selfPlayer?.Resources, resCostDelta);
                bool canPayGold = facDef != null && facDef.GoldVoucherCost > 0 && CanAffordDelta(selfPlayer?.Resources, goldCostDelta);

                var modesToEmit = new List<(string Mode, AssetDelta CostDelta)>();
                if (canPayRes) modesToEmit.Add(("resources", resCostDelta));
                if (canPayGold) modesToEmit.Add(("gold", goldCostDelta));
                if (modesToEmit.Count == 0 && hasPaymentSub && facDef != null)
                {
                    modesToEmit.Add(("resources", resCostDelta));
                }

                // 为无原价可付且不允许放弃的极端场景保留一个兜底候选
                if (modesToEmit.Count == 0 && !request.AllowDecline && fallbackCandidate == null)
                {
                    modesToEmit.Add(("resources", resCostDelta));
                }

                foreach (var (mode, costDelta) in modesToEmit)
                {
                    var cmd = new GameCommand
                    {
                        PlayerId = playerId,
                        Kind = GameCommandKind.PreparePaymentDraft,
                        TargetId = cid
                    };
                    cmd.Parameters["operation"] = "prepare_effect_build";
                    cmd.Parameters["selectionOwnerEffectId"] = request.OwnerEffectId;
                    cmd.Parameters["selectionInteractionId"] = request.InteractionId;
                    cmd.Parameters["selectionCandidateSetId"] = request.CandidateSetId ?? string.Empty;
                    cmd.Parameters["selectionCandidateSetVersion"] = Math.Max(1, request.CandidateSetVersion).ToString(CultureInfo.InvariantCulture);
                    cmd.Parameters["expectedRevision"] = request.StateRevision.ToString(CultureInfo.InvariantCulture);
                    cmd.Parameters["paymentMode"] = mode;
                    cmd.Parameters["expectedSourceZoneId"] = sourceZoneId;
                    TagBotActor(cmd);

                    var summary = new CandidateEffectSummary
                    {
                        SourceCategory = request.Kind,
                        SourceDefinitionId = defId ?? string.Empty,
                        CoverageLevel = ValuationCoverageLevel.Partial
                    };
                    EnrichSingleChoiceSummary(view, request, playerId, cid, defId, summary);
                    // 用明确选择的 paymentMode 精确覆盖默认成本估算（EnrichSingleChoiceSummary 里 facility.build.normal 已扣过一次更优成本，故先回补再按本次 mode 准确扣）
                    if (facDef != null)
                    {
                        summary.SelfDelta = new AssetDelta { Score = facDef.Score };
                        if (facDef.OnBuiltReward != null)
                        {
                            foreach (var kv in facDef.OnBuiltReward.Enumerate())
                                summary.SelfDelta.AddResource(kv.Key, kv.Value);
                        }
                        AddAssetDelta(summary.SelfDelta, costDelta);
                        // 第三层马丁（M13）图纸与叠放基建引导：
                    // - 1AB 塞牌进图纸（blueprint.choose_supply）优先挑红/蓝城市化与高分设施；
                    // - 常规建设多建资源类/低分垫底设施，为后续叠放与双核塔留底。
                    var entPlanFac = activeStrategicContext?.EntrepreneurPlan;
                    if (entPlanFac != null && entPlanFac.HasBlueprintStackPlan)
                    {
                        bool isRedOrBlue = string.Equals(facDef.Color, "red", StringComparison.OrdinalIgnoreCase) ||
                                           string.Equals(facDef.Color, "blue", StringComparison.OrdinalIgnoreCase);
                        bool isUrban = (!string.IsNullOrEmpty(facDef.Name) && facDef.Name.Contains("城市化")) ||
                                       (!string.IsNullOrEmpty(facDef.FacilityId) && facDef.FacilityId.IndexOf("urban", StringComparison.OrdinalIgnoreCase) >= 0);
                        if (request.Kind == "facility.supply.select" &&
                            !string.IsNullOrEmpty(request.PromptKey) &&
                            request.PromptKey.IndexOf("blueprint.choose_supply", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            entPlanFac.PreferUrbanizationRedBlueInBlueprint)
                        {
                            if (isRedOrBlue && isUrban) summary.MechanismScoreBonus += 13.0;
                            else if (isRedOrBlue && facDef.Score >= 2) summary.MechanismScoreBonus += 6.5;
                            else if (isUrban) summary.MechanismScoreBonus += 6.0;
                        }
                        else if (request.Kind == "facility.build.normal" && entPlanFac.PreferResourceFacilitiesForStackBase && Math.Max(1, view?.Round ?? 1) <= 4)
                        {
                            bool hasResReward = facDef.OnBuiltReward != null && facDef.OnBuiltReward.Enumerate().Any(kv => kv.Value > 0);
                            if (hasResReward) summary.MechanismScoreBonus += 4.5;
                        }
                    }

                    if (facDef.HasEntryEffect)
                        {
                            string entryText = !string.IsNullOrWhiteSpace(facDef.EffectText) ? facDef.EffectText : facDef.Description;
                            var tmpEntry = new CandidateEffectSummary();
                            if (!string.IsNullOrWhiteSpace(entryText) &&
                                ApplyGenericRuleTextToSummary(entryText, tmpEntry, defaultAsCost: false, influenceSupply: selfPlayer?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId))
                            {
                                AddAssetDelta(summary.SelfDelta, tmpEntry.SelfDelta);
                                summary.MechanismScoreBonus += tmpEntry.MechanismScoreBonus;
                                if (tmpEntry.IncludesWholeActionBudget) summary.IncludesWholeActionBudget = true;
                                if (tmpEntry.DirectPlayerImpacts.Count > 0) summary.DirectPlayerImpacts.AddRange(tmpEntry.DirectPlayerImpacts);
                            }
                        }
                    }

                    var candidate = new BotCandidate
                    {
                        CandidateId = $"effect_build:{cid}:{mode}",
                        Category = "interaction." + request.Kind,
                        CommandKind = GameCommandKind.PreparePaymentDraft,
                        Command = cmd,
                        TargetId = cid,
                        RequestId = request.InteractionId,
                        RequestKind = request.Kind,
                        SourceId = defId ?? string.Empty,
                        OptionIds = new List<string> { cid },
                        KnownCost = NegateDelta(costDelta),
                        EffectSummary = summary
                    };

                    if (canPayRes || canPayGold || hasPaymentSub)
                    {
                        output.Add(candidate);
                        addedPayable++;
                    }
                    else if (fallbackCandidate == null)
                    {
                        fallbackCandidate = candidate;
                    }
                }
            }

            if (addedPayable == 0 && fallbackCandidate != null && !request.AllowDecline)
            {
                output.Add(fallbackCandidate);
            }
            if (request.AllowDecline)
            {
                AddBooleanOrDeclineAnswer(request, playerId, "false", "decline", output);
            }
        }

        private double EstimateCharacterModeValue(
            GameStateView view,
            int playerId,
            string cardDefId,
            string mode,
            InteractionView modeRequest = null,
            bool checkCurrentAffordability = true)
        {
            const double NeutralFaceBaseline = 14.0;
            if (string.IsNullOrEmpty(cardDefId)) return NeutralFaceBaseline;
            var self = view?.Players?.FirstOrDefault(p => p.PlayerId == playerId);
            int round = Math.Max(1, view?.Round ?? 1);
            var def = publicDefinitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, cardDefId, StringComparison.Ordinal))
                   ?? CharacterCardDatabase.Get(cardDefId);

            // 1. 优先查已通过 SHA-256 校验的 Lua 摘要注册表（兼容裸 ID、AbilityId 与历史 operator. 前缀）
            string[] luaKeys =
            {
                cardDefId + "." + mode,
                mode == "strategy" ? (def?.StrategyAbilityId ?? string.Empty) : (def?.TacticAbilityId ?? string.Empty),
                "operator." + cardDefId + "." + mode
            };
            foreach (string lk in luaKeys)
            {
                if (!string.IsNullOrEmpty(lk) && LuaValuationByContentId.TryGetValue(lk, out var luaSum))
                {
                    if (checkCurrentAffordability && !CanAffordDelta(self?.Resources, luaSum.SelfDelta))
                        return 2.0;
                    var vp = activeValueProfile ?? defaultValueProfile;
                    double lv = vp.EvaluateDelta(luaSum.SelfDelta, round, luaSum.IsExchange, luaSum.IncludesWholeActionBudget).TotalValue + luaSum.MechanismScoreBonus;
                    int luaRemOwn = Math.Max(0, luaSum.SelfDelta.RemoveOwnInfluenceCount) + Math.Max(0, luaSum.SelfDelta.DelayedRemoveOwnInfluenceCount);
                    if (checkCurrentAffordability && luaRemOwn > 0 && activeStrategicContext?.ComboSynergy != null && activeStrategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse > 0.0)
                    {
                        lv += luaRemOwn * activeStrategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse;
                    }
                    if (checkCurrentAffordability && luaSum.SelfDelta.EnterpriseSpecialCount > 0)
                    {
                        // 用当前真实已解锁且付得起的具体企业特效净值替换粗糙静态参考值
                        double staticSpec = luaSum.SelfDelta.EnterpriseSpecialCount * vp.GetEffectReferenceValue("enterprise.special");
                        double realSpec = EvaluateBestAffordableEnterpriseSpecialValue(view, playerId, out bool hasSpec, topCount: luaSum.SelfDelta.EnterpriseSpecialCount);
                        if (!hasSpec && luaSum.SelfDelta.EnterpriseUpgradeCount > 0)
                        {
                            // 若同张角色先升 1 级再触发特效（如山计谋/玛恩纳策略），升完即可解锁 L1 特效（约 10 金）
                            realSpec = 10.0;
                        }
                        lv = lv - staticSpec + realSpec;
                    }
                    if (checkCurrentAffordability && luaSum.SelfDelta.EnterpriseUpgradeCount > 0)
                    {
                        lv += EvaluateBestEnterpriseUpgradeProgressionDelta(view, playerId, luaSum.SelfDelta.EnterpriseUpgradeCount);
                    }
                    // 第三层消费预期：中后期高倍率资源/金券换分角色（如林策略 -130金->+10矿）优先变现换分
                    var consChar = activeStrategicContext?.Consumption;
                    if (checkCurrentAffordability && consChar != null && consChar.ScoreConversionBoost > 0.0 &&
                        (luaSum.SelfDelta.Score > 0 || luaSum.SelfDelta.PureOriginium > 0) &&
                        (luaSum.SelfDelta.GoldVoucher < 0 || luaSum.SelfDelta.Originium < 0 || luaSum.SelfDelta.Iron < 0 || luaSum.SelfDelta.OriginiumShard < 0))
                    {
                        lv += consChar.ScoreConversionBoost;
                    }
                    return Math.Max(4.0, lv);
                }
            }

            // 2. 统一从公开文本源评估策略与计谋两面（严格去掉不对称的 +8.0 偏置，不偏向碰巧有 condition 键的那一面）
            string modeText = string.Empty;
            if (modeRequest?.Presentation?.Options != null)
            {
                var opt = modeRequest.Presentation.Options.FirstOrDefault(o => string.Equals(o.CandidateId, mode, StringComparison.Ordinal));
                if (opt != null)
                {
                    modeText = (ResolveTextRefTemplate(opt.Description) + " " + ResolveTextRefTemplate(opt.Label)).Trim();
                }
            }
            if (string.IsNullOrWhiteSpace(modeText) && def?.PersistentModes != null)
            {
                var pm = def.PersistentModes.FirstOrDefault(m => m != null && string.Equals(m.Mode, mode, StringComparison.OrdinalIgnoreCase));
                if (pm != null && !string.IsNullOrEmpty(pm.DescriptionKey))
                    modeText = ResolveTextKey(pm.DescriptionKey);
            }
            if (string.IsNullOrWhiteSpace(modeText))
            {
                string[] candidateTextKeys =
                {
                    "core:condition." + cardDefId + "." + mode,
                    "core:settlement." + cardDefId + "." + mode + ".description",
                    "core:settlement.character." + cardDefId + "." + mode + ".description"
                };
                foreach (string tk in candidateTextKeys)
                {
                    string resolved = ResolveTextKey(tk);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        modeText = resolved;
                        break;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(modeText))
            {
                var parsedSum = new CandidateEffectSummary();
                if (ApplyGenericRuleTextToSummary(modeText, parsedSum, defaultAsCost: false, influenceSupply: self?.InfluenceSupply ?? 20, view: view, selfPlayerId: playerId))
                {
                    if (checkCurrentAffordability && !CanAffordDelta(self?.Resources, parsedSum.SelfDelta))
                        return 2.0;
                    var vp = activeValueProfile ?? defaultValueProfile;
                    double v = vp.EvaluateDelta(parsedSum.SelfDelta, round, parsedSum.IsExchange, parsedSum.IncludesWholeActionBudget).TotalValue + parsedSum.MechanismScoreBonus;
                    int parsedRemOwn = Math.Max(0, parsedSum.SelfDelta.RemoveOwnInfluenceCount) + Math.Max(0, parsedSum.SelfDelta.DelayedRemoveOwnInfluenceCount);
                    if (checkCurrentAffordability && parsedRemOwn > 0 && activeStrategicContext?.ComboSynergy != null && activeStrategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse > 0.0)
                    {
                        v += parsedRemOwn * activeStrategicContext.ComboSynergy.RemoveOwnTriggerBonusPerUse;
                    }
                    // 若为持续性（多回合每收尾触发）且单次净值为正，按剩余回合温和放大但不加固定常数偏置
                    bool isPersistent = def?.PersistentModes?.Any(m => m != null && string.Equals(m.Mode, mode, StringComparison.OrdinalIgnoreCase)) == true;
                    if (isPersistent && v > 0)
                        v *= Math.Min(1.6, 1.0 + Math.Max(0, 8 - round) * 0.12);
                    return Math.Max(4.0, v);
                }
            }

            // 3. 5 张核心基础角色的内置枚举回退
            if (def != null)
            {
                var kind = mode == "strategy" ? def.StrategyEffect : def.TacticEffect;
                switch (kind)
                {
                    case CharacterCardEffectKind.LiskarmSecurityProtocol: return 20.0;
                    case CharacterCardEffectKind.LiskarmControlPosition: return 15.0;
                    case CharacterCardEffectKind.ElysiumLogistics: return round <= 4 ? 14.0 : 9.0;
                    case CharacterCardEffectKind.ElysiumNavigation: return 14.5;
                    case CharacterCardEffectKind.TexasSpecialDelivery: return 15.0;
                    case CharacterCardEffectKind.TexasRemoveAndDoubleMove: return 18.0;
                    case CharacterCardEffectKind.TinManEstablishPrestige:
                        if (!checkCurrentAffordability) return 22.0;
                        int curG = self?.Resources?.GoldVoucher ?? 0;
                        return curG >= 27 ? 28.0 : curG >= 12 ? 23.0 : 16.5;
                    case CharacterCardEffectKind.TinManDeepPlanning:
                        {
                            // 记牌器联动：弃牌区批量回收角色（如锡人计谋配缪尔赛思流形）按真实弃牌张数动态计价，不再写死 15.0
                            int liveDiscard = CountOwnDiscardCards(view, playerId);
                            if (!checkCurrentAffordability)
                            {
                                int totalDeck = activeStrategicContext?.CardTracker?.OwnTotalCharacterCount ?? 5;
                                return totalDeck >= 6 ? 15.0 + (totalDeck - 5) * 3.5 : 15.0;
                            }
                            return liveDiscard <= 0 ? 5.0 : Math.Min(42.0, 4.0 + liveDiscard * 6.0);
                        }
                    case CharacterCardEffectKind.CannotTradeChannel: return round <= 4 ? 13.5 : 10.0;
                    case CharacterCardEffectKind.CannotRequisition: return 13.0;
                }
            }

            // 4. 其余未带公开结构化文本的角色面保持完全对称的中性基线
            return NeutralFaceBaseline;
        }

        public double EstimateCharacterCardValue(GameStateView view, int playerId, string cardDefId, ValueProfileService valueProfile = null)
        {
            var prev = activeValueProfile;
            if (valueProfile != null) activeValueProfile = valueProfile;
            try
            {
                return EstimateCharacterDefinitionValue(view, playerId, cardDefId, checkCurrentAffordability: false);
            }
            finally
            {
                activeValueProfile = prev;
            }
        }

        private double EstimateCharacterDefinitionValue(GameStateView view, int playerId, string cardDefId, bool checkCurrentAffordability = true)
        {
            double s = EstimateCharacterModeValue(view, playerId, cardDefId, "strategy", checkCurrentAffordability: checkCurrentAffordability);
            double t = EstimateCharacterModeValue(view, playerId, cardDefId, "tactic", checkCurrentAffordability: checkCurrentAffordability);
            return Math.Max(s, t) + Math.Min(s, t) * 0.25;
        }

        /// <summary>
        /// 估算玩家手牌与弃牌区中当前最弱的可退还角色牌价值（用于干员特派算换牌净增，与直接放弃拿 1 分硬碰硬比较）。
        /// </summary>
        private int CountOwnDiscardCards(GameStateView view, int playerId)
        {
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0)
                return activeStrategicContext?.CardTracker?.OwnDiscardCount ?? 0;

            var discardZones = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null && z.Zone.OwnerPlayerId == playerId && z.Zone.LocalZoneId == "character_discard")
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);
            if (discardZones.Count == 0) return 0;
            return view.ItemZones.Items.Count(it => it != null && discardZones.Contains(it.ZoneId));
        }

        private double EstimateWeakestReturnableCharacterValue(GameStateView view, int playerId)
        {
            if (view?.ItemZones?.Zones == null || view.ItemZones.Items == null || playerId <= 0)
                return 14.0;

            var returnableZones = new HashSet<string>(
                view.ItemZones.Zones
                    .Where(z => z?.Zone != null && z.Zone.OwnerPlayerId == playerId &&
                                (z.Zone.LocalZoneId == "character_hand" || z.Zone.LocalZoneId == "character_discard"))
                    .Select(z => z.Zone.ZoneId),
                StringComparer.Ordinal);
            if (returnableZones.Count == 0) return 14.0;

            double minVal = double.PositiveInfinity;
            var itemTypes = YC.Domain.Items.ItemTypeRegistry.CreateBuiltIn();
            foreach (var it in view.ItemZones.Items)
            {
                if (it == null || !returnableZones.Contains(it.ZoneId) || string.IsNullOrEmpty(it.DefinitionId))
                    continue;
                if (!itemTypes.HasOperationProfile(it.TypeId, "core.character_card_use"))
                    continue;
                double v = EstimateCharacterDefinitionValue(view, playerId, it.DefinitionId, checkCurrentAffordability: false);
                if (v < minVal) minVal = v;
            }
            return double.IsPositiveInfinity(minVal) ? 14.0 : minVal;
        }

        private bool CharacterCardContainsEnterpriseSpecial(string cardDefId)
        {
            if (string.IsNullOrEmpty(cardDefId)) return false;
            var def = publicDefinitions?.Characters?.FirstOrDefault(c => c != null && string.Equals(c.CardId, cardDefId, StringComparison.Ordinal))
                   ?? CharacterCardDatabase.Get(cardDefId);
            for (int mi = 0; mi < 2; mi++)
            {
                string mode = mi == 0 ? "strategy" : "tactic";
                string[] luaKeys =
                {
                    cardDefId + "." + mode,
                    mode == "strategy" ? (def?.StrategyAbilityId ?? string.Empty) : (def?.TacticAbilityId ?? string.Empty),
                    "operator." + cardDefId + "." + mode
                };
                foreach (string lk in luaKeys)
                {
                    if (!string.IsNullOrEmpty(lk) && LuaValuationByContentId.TryGetValue(lk, out var luaSum) &&
                        luaSum?.SelfDelta != null && luaSum.SelfDelta.EnterpriseSpecialCount > 0)
                    {
                        return true;
                    }
                }
                string[] textKeys =
                {
                    "core:character." + cardDefId + "." + mode + ".description",
                    "core:condition." + cardDefId + "." + mode,
                    "core:settlement." + cardDefId + "." + mode + ".description"
                };
                foreach (string tk in textKeys)
                {
                    string txt = ResolveTextKey(tk);
                    if (!string.IsNullOrWhiteSpace(txt) &&
                        (txt.Contains("enterprise_special") || txt.Contains("企业特效") || txt.Contains("触发特效") || txt.Contains("发动特效")))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// 评估“此刻使用已盖放角色牌”的时机得分：
        /// - AR2（第二行动轮）：留不住了，保留门槛为 0，只要为正就必打，避免烂在盖牌区；
        /// - AR1（第一行动轮）：读取第三层 CharacterTimingPlan 动态留牌阈值（含等别人带升企业/解锁更高特效与资金等待）；
        ///   若此刻真实即时净值低于阈值，压成负分（低于 end_action:turn 的 0.0）自动留到 AR2；达到阈值则按真实净值立刻打出。
        /// </summary>
        private double EvaluateCharacterUseTimingScore(GameStateView view, int playerId, string cardDefId)
        {
            double stratNow = EstimateCharacterModeValue(view, playerId, cardDefId, "strategy", checkCurrentAffordability: true);
            double tactNow = EstimateCharacterModeValue(view, playerId, cardDefId, "tactic", checkCurrentAffordability: true);
            double bestNow = Math.Max(stratNow, tactNow);
            double charNowVal = bestNow + Math.Min(stratNow, tactNow) * 0.10;

            bool isAr1 = view != null && view.Phase == GamePhase.ActionRound1;
            if (!isAr1)
            {
                // AR2 及其他非 AR1 窗口：不留牌，保底正分确保打完已盖角色
                return Math.Max(4.0, charNowVal);
            }

            var timing = activeStrategicContext?.CharacterTiming;
            double scale = Math.Max(0.0, (activeValueProfile ?? defaultValueProfile)?.Profile?.Ar1CharacterHoldThresholdScale ?? 1.0);
            if (scale <= 1e-6)
            {
                return Math.Max(4.0, charNowVal);
            }

            double holdThreshold = timing != null ? timing.BaseAr1HoldThreshold : (8.0 * scale);
            if (timing != null && timing.EnterpriseSpecialWaitBonus > 0.0 && CharacterCardContainsEnterpriseSpecial(cardDefId))
            {
                // 实时核验：若第三层原本在等“首个企业特效”解锁，但 AR1 前方对手刚才已经带升解锁了可用特效，则立刻解除等待门槛
                bool stillWaitingFirst = !timing.HasAnyUnlockedEnterpriseSpecial;
                if (stillWaitingFirst)
                {
                    EvaluateBestAffordableEnterpriseSpecialValue(view, playerId, out bool unlockedNow, topCount: 1);
                    if (!unlockedNow)
                    {
                        holdThreshold += timing.EnterpriseSpecialWaitBonus;
                    }
                }
                else
                {
                    holdThreshold += timing.EnterpriseSpecialWaitBonus;
                }
            }
            if (timing != null && timing.ConsumptionWaitBonus > 0.0 && bestNow <= 6.0)
            {
                holdThreshold += timing.ConsumptionWaitBonus;
            }

            if (charNowVal < holdThreshold)
            {
                // 压到严格低于 end_action:turn (0.0)，让 AI 在 AR1 主动把该角色留到 AR2
                return charNowVal - holdThreshold;
            }
            return charNowVal;
        }

        private string ResolveTextRefTemplate(GameplayTextRef textRef)
        {
            if (textRef == null || string.IsNullOrEmpty(textRef.Key)) return string.Empty;
            string raw = ResolveTextKey(textRef.Key);
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            if (textRef.Arguments != null && textRef.Arguments.Count > 0)
            {
                foreach (var arg in textRef.Arguments)
                {
                    if (arg == null || string.IsNullOrEmpty(arg.Name) || arg.Value == null) continue;
                    string rep = arg.Value.Kind == NormalizedValueKind.Integer
                        ? arg.Value.IntegerValue.ToString(CultureInfo.InvariantCulture)
                        : arg.Value.StringValue ?? string.Empty;
                    if (!string.IsNullOrEmpty(rep))
                        raw = raw.Replace("{" + arg.Name + "}", rep);
                }
            }
            return raw;
        }

        private string ResolveTextKey(string key)
        {
            if (textCatalog == null || string.IsNullOrEmpty(key)) return string.Empty;
            return textCatalog.TryGetTemplate(key, out var def) && def != null && !string.IsNullOrEmpty(def.Template)
                ? def.Template
                : string.Empty;
        }

        private string ResolveEntrepreneurFaceText(string faceDefId, string faceId)
        {
            if (textCatalog == null) return string.Empty;
            if (!string.IsNullOrEmpty(faceDefId))
            {
                string t = ResolveTextKey("core:" + faceDefId + ".description");
                if (!string.IsNullOrWhiteSpace(t)) return t;
            }
            if (!string.IsNullOrEmpty(faceId))
            {
                // 兼容官方与 DIY 企业家动作描述键（如 core:entrepreneur.A.action.A08.description）
                string prefix = faceId.Length > 0 && char.IsLetter(faceId[0]) ? faceId.Substring(0, 1) : string.Empty;
                if (!string.IsNullOrEmpty(prefix))
                {
                    string t = ResolveTextKey("core:entrepreneur." + prefix + ".action." + faceId + ".description");
                    if (!string.IsNullOrWhiteSpace(t)) return t;
                    t = ResolveTextKey("core:entrepreneur." + prefix + "." + faceId + ".description");
                    if (!string.IsNullOrWhiteSpace(t)) return t;
                }
                if (textCatalog is IGameplayTextCatalogSnapshot snap && snap.Texts != null)
                {
                    string suffix = "." + faceId + ".description";
                    var match = snap.Texts.FirstOrDefault(x => x != null && !string.IsNullOrEmpty(x.Key) && x.Key.EndsWith(suffix, StringComparison.Ordinal));
                    if (match != null && !string.IsNullOrWhiteSpace(match.Template)) return match.Template;
                }
            }
            return string.Empty;
        }

        private static readonly Regex ScoreIconRegex = new Regex(
            @"\[icon:core:resource\.score\|value=(?<val>-?\d+)\]",
            RegexOptions.Compiled);

        private static string NormalizeIconMarkupToChinese(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw;
            if (s.IndexOf('[') >= 0)
            {
                s = s.Replace("[b]", string.Empty).Replace("[/b]", string.Empty)
                     .Replace("[lit]", string.Empty).Replace("[/lit]", string.Empty);
                s = ScoreIconRegex.Replace(s, m => m.Groups["val"].Value + "分");
                s = s.Replace("[icon:core:resource.score]", "1分");
                s = s.Replace("[icon:core:resource.gold_voucher]", "金券");
                s = s.Replace("[icon:core:resource.orirock]", "源岩");
                s = s.Replace("[icon:core:resource.originium_shard]", "源石");
                s = s.Replace("[icon:core:resource.iron]", "异铁");
                s = s.Replace("[icon:core:resource.pure_originium]", "至纯源石");
                s = s.Replace("[icon:core:syntax.condition]", "条件式");
                s = s.Replace("[icon:core:rule.deploy]", "部署1个影响力");
                s = s.Replace("[icon:core:rule.remove]", "移除1个影响力");
                s = s.Replace("[icon:core:rule.replace]", "替换1个影响力");
                s = s.Replace("[icon:core:rule.dispatch]", "调度1个影响力");
                s = s.Replace("[icon:core:rule.remove_own_influence]", "移除1个你的影响力");
                s = s.Replace("[icon:core:rule.remove_card_marker]", "移除1个卡牌标记");
                s = s.Replace("[icon:core:rule.enterprise_upgrade]", "升级企业1级");
                s = s.Replace("[icon:core:rule.enterprise_special]", "触发企业特效");
                s = s.Replace("[icon:core:rule.build]", "进行1次建设");
                s = s.Replace("[icon:core:rule.city_move]", "移动城市");
                s = s.Replace("[icon:core:rule.operator_dispatch]", "干员特派");
            }
            return s;
        }

        private static bool CanAffordDelta(ResourceSet resources, AssetDelta delta)
        {
            if (delta == null) return true;
            if (resources == null) return delta.GoldVoucher >= 0 && delta.Originium >= 0 && delta.OriginiumShard >= 0 && delta.Iron >= 0 && delta.PureOriginium >= 0;
            if (delta.GoldVoucher < 0 && resources.GoldVoucher < -delta.GoldVoucher) return false;
            if (delta.Originium < 0 && resources.Originium < -delta.Originium) return false;
            if (delta.OriginiumShard < 0 && resources.OriginiumShard < -delta.OriginiumShard) return false;
            if (delta.Iron < 0 && resources.Iron < -delta.Iron) return false;
            if (delta.PureOriginium < 0 && resources.PureOriginium < -delta.PureOriginium) return false;
            return true;
        }

        private static void AddAssetDelta(AssetDelta target, AssetDelta add)
        {
            if (target == null || add == null) return;
            target.Originium += add.Originium;
            target.OriginiumShard += add.OriginiumShard;
            target.Iron += add.Iron;
            target.PureOriginium += add.PureOriginium;
            target.GoldVoucher += add.GoldVoucher;
            target.Score += add.Score;
            target.PlaceInfluenceCount += add.PlaceInfluenceCount;
            target.RemoveInfluenceCount += add.RemoveInfluenceCount;
            target.RemoveOwnInfluenceCount += add.RemoveOwnInfluenceCount;
            target.DelayedRemoveOwnInfluenceCount += add.DelayedRemoveOwnInfluenceCount;
            target.ReplaceInfluenceCount += add.ReplaceInfluenceCount;
            target.MoveInfluenceCount += add.MoveInfluenceCount;
            target.MainActionCount += add.MainActionCount;
            target.EnterpriseUpgradeCount += add.EnterpriseUpgradeCount;
            target.EnterpriseSpecialCount += add.EnterpriseSpecialCount;
            target.CoverCharacterCount += add.CoverCharacterCount;
            target.BuildFacilityCount += add.BuildFacilityCount;
        }

        private static readonly Regex ExtraActionCountRegex = new Regex(
            @"(?:额外执行|额外获得|立即执行)\s*(?<qty>\d+)\s*次[^\d，。；,;]{0,12}(?:行动|建设|探索|移动城市)",
            RegexOptions.Compiled);

        private static readonly Regex FreeCityMoveRegex = new Regex(
            @"(?:连续执行\s*(?<qty>\d+)\s*次)?\s*免费\s*(?:移动城市|城市移动|移动(?:\s*(?<qty2>\d+|一|两)\s*次)?)",
            RegexOptions.Compiled);

        private static readonly Regex SameEnterpriseUpgradeRegex = new Regex(
            @"(?:同一家企业|选择\d*家企业)[^\d，。；,;]{0,6}(?:升|提升|升级)\s*(?<qty>\d+)\s*级",
            RegexOptions.Compiled);

        private static readonly Regex MoveXInfluenceRegex = new Regex(
            @"(?:移动|调度)\s*X\s*(?:个|枚)?\s*(?:自己的|你的|己方)?\s*影响力",
            RegexOptions.Compiled);

        private static double EstimateMultiPointMarkerHarvestValue(
            GameStateView view,
            int selfPlayerId,
            bool gangOnly,
            ValueProfileService vp,
            int round)
        {
            if (view?.Map?.Influences == null || view.Map.ResourceTokens == null || selfPlayerId <= 0 || vp == null)
                return 0.0;

            HashSet<string> gangItemIds = null;
            if (gangOnly)
            {
                if (view.ItemZones?.Items == null) return 0.0;
                gangItemIds = new HashSet<string>(
                    view.ItemZones.Items
                        .Where(i => i != null &&
                                    i.OwnerSubject?.PlayerId == selfPlayerId &&
                                    string.Equals(i.TypeId, "entrepreneur.gang_marker", StringComparison.Ordinal))
                        .Select(i => i.ItemId),
                    StringComparer.Ordinal);
                if (gangItemIds.Count == 0) return 0.0;
            }

            var locIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var inf in view.Map.Influences)
            {
                if (inf == null || string.IsNullOrEmpty(inf.LocationId)) continue;
                if (gangItemIds != null)
                {
                    if (!gangItemIds.Contains(inf.InfluenceId)) continue;
                }
                else if (inf.PlayerId != selfPlayerId)
                {
                    continue;
                }
                locIds.Add(inf.LocationId);
            }
            if (locIds.Count == 0) return 0.0;

            var delta = new AssetDelta();
            foreach (var tok in view.Map.ResourceTokens)
            {
                if (tok != null && tok.Amount > 0 && locIds.Contains(tok.LocationId))
                {
                    delta.AddResource(tok.ResourceType, tok.Amount);
                }
            }
            if (delta.IsZero()) return 0.0;
            return Math.Max(0.0, vp.EvaluateDelta(delta, round, isExchange: false).TotalValue);
        }

        private bool ApplyGenericRuleTextToSummary(
            string desc,
            CandidateEffectSummary summary,
            bool defaultAsCost,
            int styleMarkerCount = 0,
            int influenceSupply = 20,
            GameStateView view = null,
            int selfPlayerId = -1,
            bool allowSpecialLookahead = true)
        {
            if (string.IsNullOrWhiteSpace(desc) || summary == null) return false;
            desc = NormalizeIconMarkupToChinese(desc);
            if (string.IsNullOrWhiteSpace(desc)) return false;
            bool extractedAny = false;
            int resolvedMarkers = Math.Max(1, styleMarkerCount);
            bool hasMarkerCountScale = desc.Contains("数量等于本方在该样式上的标记数") || desc.Contains("X为本样式上自己的标记数");
            var selfPlayer = view?.Players?.FirstOrDefault(p => p.PlayerId == selfPlayerId);
            int round = Math.Max(1, view?.Round ?? 1);
            var vp = activeValueProfile ?? defaultValueProfile;

            // 若含“条件式”，拆成左式（成本）与右式（收益）分别解析
            int condIdx = desc.IndexOf("条件式", StringComparison.Ordinal);
            if (condIdx >= 0 && !defaultAsCost)
            {
                string left = desc.Substring(0, condIdx);
                string right = desc.Substring(condIdx + 3);
                extractedAny |= ApplyGenericRuleTextToSummary(left, summary, defaultAsCost: true, styleMarkerCount: styleMarkerCount, influenceSupply: influenceSupply, view: view, selfPlayerId: selfPlayerId, allowSpecialLookahead: allowSpecialLookahead);
                extractedAny |= ApplyGenericRuleTextToSummary(right, summary, defaultAsCost: false, styleMarkerCount: styleMarkerCount, influenceSupply: influenceSupply, view: view, selfPlayerId: selfPlayerId, allowSpecialLookahead: allowSpecialLookahead);
                return extractedAny;
            }

            // 切分句子；对于单句内的“A或B”，分别评估全部可支付分支取最优值，不再在第一个“或”硬截断
            string[] clauses = desc.Split(new[] { '，', '；', '。', ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawClause in clauses)
            {
                string clause = rawClause.Trim();
                if (clause.Length == 0) continue;

                // 去掉常见前缀标签（如“快速行动”“特殊行动”“收尾阶段：”），但保留“收尾阶段”标记
                bool isCleanupCost = clause.StartsWith("收尾阶段", StringComparison.Ordinal);
                int colonIdx = clause.LastIndexOf('：');
                if (colonIdx < 0) colonIdx = clause.LastIndexOf(':');
                if (colonIdx >= 0 && colonIdx + 1 < clause.Length && !clause.Contains("条件"))
                {
                    clause = clause.Substring(colonIdx + 1).Trim();
                }

                // 识别“立即/额外执行 N 次建设、探索或移动城市”（先于按“或”拆分前提取，防止误拆分）
                if (!defaultAsCost)
                {
                    var extraAct = ExtraActionCountRegex.Match(clause);
                    if (extraAct.Success && int.TryParse(extraAct.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int actCnt) && actCnt > 0)
                    {
                        summary.SelfDelta.MainActionCount += actCnt;
                        summary.IncludesWholeActionBudget = true;
                        extractedAny = true;
                        continue;
                    }
                    var freeMove = FreeCityMoveRegex.Match(clause);
                    if (freeMove.Success)
                    {
                        int mvCnt = 1;
                        if (freeMove.Groups["qty"].Success && int.TryParse(freeMove.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mc) && mc > 0)
                            mvCnt = mc;
                        else if (freeMove.Groups["qty2"].Success)
                        {
                            string q2 = freeMove.Groups["qty2"].Value;
                            if (q2 == "两") mvCnt = 2;
                            else if (int.TryParse(q2, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mc2) && mc2 > 0) mvCnt = mc2;
                        }
                        summary.SelfDelta.PlaceInfluenceCount += mvCnt;
                        summary.MechanismScoreBonus += mvCnt * vp.GetEffectValue("city.move", round);
                        extractedAny = true;
                        continue;
                    }
                    if (clause.Contains("资源点对应资源") && (clause.Contains("所有") || clause.Contains("每个")))
                    {
                        double harvestEst = EstimateMultiPointMarkerHarvestValue(view, selfPlayerId, gangOnly: clause.Contains("帮派"), vp, round);
                        if (harvestEst > 0.1)
                        {
                            summary.MechanismScoreBonus += harvestEst;
                            extractedAny = true;
                        }
                        continue;
                    }
                    if (clause.Contains("在源岩／源石／异铁中") || clause.Contains("在源岩／源石碎片／异铁中") || clause.Contains("从源岩") && clause.Contains("异铁") || clause.Contains("补资源") || clause.Contains("补满"))
                    {
                        summary.SelfDelta.Iron += 1;
                        extractedAny = true;
                        continue;
                    }
                }

                // 单句包含“或”时分别解析每个分支，挑出可支付且收益最高（若为费用则挑代价最低）的分支
                int orIdx = clause.IndexOf('或');
                if (orIdx > 0 && orIdx < clause.Length - 1 && !clause.Contains("／"))
                {
                    var branches = clause.Split(new[] { '或' }, StringSplitOptions.RemoveEmptyEntries);
                    if (branches.Length >= 2)
                    {
                        CandidateEffectSummary bestBranch = null;
                        double bestBranchVal = double.NegativeInfinity;
                        bool bestAffordable = false;
                        foreach (string rawBr in branches)
                        {
                            string br = rawBr.Trim();
                            if (br.Length == 0) continue;
                            var tmpBr = new CandidateEffectSummary();
                            if (!ApplyGenericRuleTextToSummary(br, tmpBr, defaultAsCost: defaultAsCost, styleMarkerCount: styleMarkerCount, influenceSupply: influenceSupply, view: view, selfPlayerId: selfPlayerId, allowSpecialLookahead: allowSpecialLookahead))
                                continue;
                            bool affordable = selfPlayer == null || CanAffordDelta(selfPlayer.Resources, tmpBr.SelfDelta);
                            double val = vp.EvaluateDelta(tmpBr.SelfDelta, round, tmpBr.IsExchange, tmpBr.IncludesWholeActionBudget).TotalValue + tmpBr.MechanismScoreBonus;
                            if (bestBranch == null ||
                                (affordable && !bestAffordable) ||
                                (affordable == bestAffordable && val > bestBranchVal))
                            {
                                bestBranch = tmpBr;
                                bestBranchVal = val;
                                bestAffordable = affordable;
                            }
                        }
                        if (bestBranch != null)
                        {
                            AddAssetDelta(summary.SelfDelta, bestBranch.SelfDelta);
                            summary.MechanismScoreBonus += bestBranch.MechanismScoreBonus;
                            if (bestBranch.IncludesWholeActionBudget) summary.IncludesWholeActionBudget = true;
                            if (bestBranch.DirectPlayerImpacts.Count > 0) summary.DirectPlayerImpacts.AddRange(bestBranch.DirectPlayerImpacts);
                            extractedAny = true;
                            continue;
                        }
                    }
                }

                // 处理“其他玩家”/“其余玩家”条款：不再直接跳过，而是解析后写入 DirectPlayerImpacts
                bool isOtherPlayers = clause.Contains("其他玩家") || clause.Contains("其余玩家");
                if (isOtherPlayers)
                {
                    if (view?.Players != null && selfPlayerId > 0)
                    {
                        string stripped = clause.Replace("其他玩家", string.Empty).Replace("其余玩家", string.Empty).Trim();
                        var oppTmp = new CandidateEffectSummary();
                        if (!string.IsNullOrWhiteSpace(stripped) &&
                            ApplyGenericRuleTextToSummary(stripped, oppTmp, defaultAsCost: false, styleMarkerCount: styleMarkerCount, influenceSupply: influenceSupply, view: null, selfPlayerId: -1) &&
                            !oppTmp.SelfDelta.IsZero())
                        {
                            foreach (var pl in view.Players)
                            {
                                if (pl == null || pl.PlayerId == selfPlayerId) continue;
                                var imp = new DirectPlayerImpact { TargetPlayerId = pl.PlayerId };
                                AddAssetDelta(imp.TargetDelta, oppTmp.SelfDelta);
                                summary.DirectPlayerImpacts.Add(imp);
                            }
                            extractedAny = true;
                        }
                    }
                    continue;
                }

                bool isCost = defaultAsCost || isCleanupCost || clause.Contains("支付") || clause.Contains("失去") || clause.Contains("消耗") || clause.Contains("弃置");
                bool isGain = !defaultAsCost && (clause.Contains("获得") || clause.Contains("拿取"));

                // 1. 先提取并剥离“合计 N 个源岩/异铁...”片段（避免后续显式数字正则误重复计费），
                // 等同句内固定显式费用（如“1 源石”）扣完后，再按玩家剩余持有量灵活分摊合计费用
                int pendingCombQty = 0;
                string pendingCombTypes = string.Empty;
                var combMatch = CombinedBasicCostRegex.Match(clause);
                if (combMatch.Success && int.TryParse(combMatch.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int combQty) && combQty > 0)
                {
                    pendingCombQty = combQty;
                    pendingCombTypes = combMatch.Groups["types"].Value ?? string.Empty;
                    clause = clause.Remove(combMatch.Index, combMatch.Length).Trim();
                }

                // 2. 企业升级（含连续提升2级/同一家企业升2级/双升级） / 特效 / 探索 / 额外行动 / 建设
                var sameUpg = SameEnterpriseUpgradeRegex.Match(clause);
                var upgMatch = UpgradeLevelsRegex.Match(clause);
                if (sameUpg.Success && int.TryParse(sameUpg.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sameLevels) && sameLevels > 0)
                {
                    summary.SelfDelta.EnterpriseUpgradeCount += sameLevels;
                    extractedAny = true;
                }
                else if (upgMatch.Success && int.TryParse(upgMatch.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int upgLevels) && upgLevels > 0)
                {
                    summary.SelfDelta.EnterpriseUpgradeCount += upgLevels;
                    extractedAny = true;
                }
                else if (clause.Contains("双升级"))
                {
                    summary.SelfDelta.EnterpriseUpgradeCount += 2;
                    extractedAny = true;
                }
                else if (clause.Contains("升级") && clause.Contains("企业"))
                {
                    summary.SelfDelta.EnterpriseUpgradeCount += 1;
                    extractedAny = true;
                }

                if (clause.Contains("触发特效") || clause.Contains("发动特效") || clause.Contains("企业特效") || clause.Contains("已解锁特效"))
                {
                    if (view != null && selfPlayerId > 0 && allowSpecialLookahead)
                    {
                        double bestSpecVal = EvaluateBestAffordableEnterpriseSpecialValue(view, selfPlayerId, out bool hasSpec, topCount: 1);
                        if (hasSpec)
                        {
                            summary.MechanismScoreBonus += bestSpecVal;
                        }
                        // 若无已解锁且付得起的特效，净收益记 0，不再按静态 14/20 误选企业特效
                    }
                    else
                    {
                        summary.SelfDelta.EnterpriseSpecialCount += 1;
                    }
                    extractedAny = true;
                }

                if ((clause.Contains("进行一次采集") || clause.Contains("进行1次采集") || clause.Contains("执行一次采集") || clause.Contains("执行1次采集")) && !defaultAsCost)
                {
                    summary.MechanismScoreBonus += vp.GetEffectValue("location.harvest", round);
                    extractedAny = true;
                }

                if (clause.Contains("干员特派") && !defaultAsCost)
                {
                    int dispCnt = 0;
                    int dIdx = 0;
                    while ((dIdx = clause.IndexOf("干员特派", dIdx, StringComparison.Ordinal)) >= 0)
                    {
                        dispCnt++;
                        dIdx += "干员特派".Length;
                    }
                    double dispVal = activeStrategicContext?.ComboSynergy != null
                        ? activeStrategicContext.ComboSynergy.OperatorDispatchExpectedValue
                        : vp.GetEffectReferenceValue("operator.dispatch");
                    summary.MechanismScoreBonus += Math.Max(1, dispCnt) * dispVal;
                    extractedAny = true;
                }

                if (clause.Contains("移除") && (clause.Contains("卡牌标记") || clause.Contains("卡标") || clause.Contains("此牌上")))
                {
                    double markerCost = vp.GetEffectReferenceValue("card.remove_marker");
                    summary.MechanismScoreBonus += markerCost < 0 ? markerCost : -6.0;
                    extractedAny = true;
                }

                // 宣告后将 0 分万能过渡设施从城市面板放回游戏盒（如临时聚居点）：腾出宝贵空槽重塑更好城市面板，在 R1-R6 或面板已占 >=5 格时是正价值
                if (defaultAsCost && clause.Contains("从城市面板") && clause.Contains("放回游戏盒"))
                {
                    int occupiedSlots = activeStrategicContext?.CardTracker?.OwnOccupiedBoardSlots ?? 0;
                    if (round <= 6 || occupiedSlots >= 5)
                    {
                        double retBonus = vp.Profile?.StrategicTuning?.WildcardRetireSlotBonus ?? 4.0;
                        summary.MechanismScoreBonus += retBonus;
                    }
                    extractedAny = true;
                }

                if (clause.Contains("探索") && !defaultAsCost)
                {
                    summary.SelfDelta.PlaceInfluenceCount += 1;
                    summary.MechanismScoreBonus += 10.0;
                    extractedAny = true;
                }

                if ((clause.Contains("额外") && clause.Contains("行动")) || (clause.Contains("获得1次") && clause.Contains("行动")))
                {
                    summary.SelfDelta.MainActionCount += 1;
                    summary.IncludesWholeActionBudget = true;
                    extractedAny = true;
                }

                if ((clause.Contains("免费建设") || clause.Contains("免费建造") || clause.Contains("进行1次建设") || clause.Contains("选择设施")) && !defaultAsCost)
                {
                    summary.MechanismScoreBonus += 14.0;
                    extractedAny = true;
                }

                // 通用规则机制收益（基金投资、未使用的战术行动、掷骰子触发）
                if (!defaultAsCost)
                {
                    if (clause.Contains("基金投资"))
                    {
                        summary.MechanismScoreBonus += 12.0;
                        extractedAny = true;
                    }
                    if (clause.Contains("战术行动"))
                    {
                        summary.MechanismScoreBonus += 10.0;
                        extractedAny = true;
                    }
                    if (clause.Contains("掷") && clause.Contains("骰"))
                    {
                        summary.MechanismScoreBonus += 8.0;
                        extractedAny = true;
                    }
                }

                if (MoveXInfluenceRegex.IsMatch(clause))
                {
                    summary.SelfDelta.MoveInfluenceCount += resolvedMarkers;
                    extractedAny = true;
                }

                // 3. 影响力动作动词（支持同一句重复多次以及“放置尽可能多的影响力”按样式上实际标记数估算）
                bool matchedInfluenceVerb = false;
                foreach (Match im in ActionVerbInfluenceRegex.Matches(clause))
                {
                    matchedInfluenceVerb = true;
                    string verb = im.Groups["verb"].Value;
                    string owner = im.Groups["owner"].Value;
                    bool isCityLocationTarget = owner.Contains("移动城市");
                    bool isSelfOwned = !isCityLocationTarget && (owner.Contains("你的") || owner.Contains("自己") || owner.Contains("己方"));
                    int qty = 1;
                    if (im.Groups["many"].Success)
                        qty = Math.Min(Math.Max(0, influenceSupply), hasMarkerCountScale ? resolvedMarkers : Math.Max(1, styleMarkerCount > 0 ? styleMarkerCount : 2));
                    else if (int.TryParse(im.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int q1) && q1 > 0) qty = q1;
                    else if (int.TryParse(im.Groups["qty2"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int q2) && q2 > 0) qty = q2;

                    switch (verb)
                    {
                        case "部署":
                        case "放置":
                            if (defaultAsCost)
                            {
                                summary.SelfDelta.PlaceInfluenceCount -= qty;
                            }
                            else
                            {
                                int effQty = Math.Min(qty, Math.Max(0, influenceSupply));
                                bool isCityLocPlace = isCityLocationTarget || clause.Contains("移动城市所在资源点") || clause.Contains("移动城市所在");
                                if (isCityLocPlace && view?.Map != null && selfPlayer != null && !string.IsNullOrEmpty(selfPlayer.CityLocationId) && mapQuery?.Map?.Locations != null)
                                {
                                    var cityLoc = mapQuery.Map.Locations.FirstOrDefault(l => l != null && string.Equals(l.LocationId, selfPlayer.CityLocationId, StringComparison.Ordinal));
                                    if (cityLoc != null)
                                    {
                                        int occupiedAtCity = view.Map.Influences?.Count(inf => inf != null && string.Equals(inf.LocationId, selfPlayer.CityLocationId, StringComparison.Ordinal)) ?? 0;
                                        int emptyAtCity = Math.Max(0, cityLoc.InfluenceSlotCount - occupiedAtCity);
                                        effQty = Math.Min(effQty, emptyAtCity);
                                    }
                                }
                                summary.SelfDelta.PlaceInfluenceCount += effQty;
                            }
                            extractedAny = true;
                            break;
                        case "替换":
                            if (isSelfOwned)
                            {
                                // 替换“自己的”影响力（如保罗 P02）：不等同于替换对手(+16.4)；
                                // 若已激活帮派循环(P01)且场上有己方帮派，替换帮派会在城下免费补放非帮派子并回收帮派，形成真实正循环
                                var entPlanRep = activeStrategicContext?.EntrepreneurPlan;
                                if (entPlanRep != null && entPlanRep.HasGangRecycleLoop && entPlanRep.DeployedGangCount > 0)
                                {
                                    summary.SelfDelta.PlaceInfluenceCount += qty;
                                    summary.MechanismScoreBonus += 3.5;
                                }
                            }
                            else
                            {
                                summary.SelfDelta.ReplaceInfluenceCount += qty;
                            }
                            extractedAny = true;
                            break;
                        case "调度":
                        case "移动":
                            summary.SelfDelta.MoveInfluenceCount += qty;
                            extractedAny = true;
                            break;
                        case "移除":
                            if (isCityLocationTarget && view?.Map?.Influences != null && selfPlayer != null && !string.IsNullOrEmpty(selfPlayer.CityLocationId))
                            {
                                // 真实查玩家移动城市当前资源点上的全部影响力构成（对手的归 RemoveInfluenceCount 正收益，己方的归 PlaceInfluenceCount 负成本）
                                var cityInfs = view.Map.Influences
                                    .Where(inf => inf != null && string.Equals(inf.LocationId, selfPlayer.CityLocationId, StringComparison.Ordinal))
                                    .ToList();
                                if (cityInfs.Count < qty)
                                {
                                    // 城下不足目标数，条件式无法达成，给予明确惩罚避免空触发
                                    summary.MechanismScoreBonus -= 15.0;
                                }
                                else
                                {
                                    int oppAtCity = cityInfs.Count(inf => inf.PlayerId != selfPlayerId);
                                    int oppRemoved = Math.Min(qty, oppAtCity);
                                    int ownRemoved = Math.Max(0, qty - oppRemoved);
                                    summary.SelfDelta.RemoveInfluenceCount += oppRemoved;
                                    summary.SelfDelta.PlaceInfluenceCount -= ownRemoved;
                                }
                            }
                            else if (isSelfOwned || isCost)
                            {
                                if (isCleanupCost)
                                    summary.SelfDelta.DelayedRemoveOwnInfluenceCount += qty;
                                else
                                    summary.SelfDelta.RemoveOwnInfluenceCount += qty;
                            }
                            else
                            {
                                summary.SelfDelta.RemoveInfluenceCount += qty;
                            }
                            extractedAny = true;
                            break;
                    }
                }

                // 4. 显式资源/分数/手牌数量
                int sign = isCost && !isGain ? -1 : 1;
                foreach (Match m in EventAssetTokenRegex.Matches(clause))
                {
                    if (!int.TryParse(m.Groups["qty"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int qty) || qty <= 0)
                        continue;
                    string asset = m.Groups["asset"].Value;
                    switch (asset)
                    {
                        case "源岩": summary.SelfDelta.Originium += sign * qty; extractedAny = true; break;
                        case "源石":
                        case "源石碎片": summary.SelfDelta.OriginiumShard += sign * qty; extractedAny = true; break;
                        case "异铁": summary.SelfDelta.Iron += sign * qty; extractedAny = true; break;
                        case "至纯源石": summary.SelfDelta.PureOriginium += sign * qty; extractedAny = true; break;
                        case "金券": summary.SelfDelta.GoldVoucher += sign * qty; extractedAny = true; break;
                        case "分": summary.SelfDelta.Score += sign * qty; extractedAny = true; break;
                        case "手牌":
                            if (sign < 0)
                            {
                                summary.MechanismScoreBonus += qty * vp.GetEffectReferenceValue("card.discard_hand");
                            }
                            else
                            {
                                summary.MechanismScoreBonus += qty * 5.0;
                            }
                            extractedAny = true;
                            break;
                        // 终局不计分的技能燃料（指令/声望/骰子）：获取具备正引擎价值，消耗成本受企业家第三层参数独立调节
                        case "指令":
                        {
                            var entF = vp.Profile?.ActiveEntrepreneurTuning;
                            double gScale = entF != null ? entF.FuelTokenGainScale : 1.0;
                            double sScale = entF != null ? entF.FuelTokenSpendScale : 1.0;
                            summary.MechanismScoreBonus += (sign > 0 ? 7.5 * gScale : -2.0 * sScale) * qty;
                            extractedAny = true;
                            break;
                        }
                        case "声望":
                        {
                            var entF = vp.Profile?.ActiveEntrepreneurTuning;
                            double gScale = entF != null ? entF.FuelTokenGainScale : 1.0;
                            double sScale = entF != null ? entF.FuelTokenSpendScale : 1.0;
                            summary.MechanismScoreBonus += (sign > 0 ? 6.5 * gScale : -2.0 * sScale) * qty;
                            extractedAny = true;
                            break;
                        }
                        case "骰子":
                        {
                            var entF = vp.Profile?.ActiveEntrepreneurTuning;
                            double gScale = entF != null ? entF.FuelTokenGainScale : 1.0;
                            double sScale = entF != null ? entF.FuelTokenSpendScale : 1.0;
                            summary.MechanismScoreBonus += (sign > 0 ? 6.0 * gScale : -2.0 * sScale) * qty;
                            extractedAny = true;
                            break;
                        }
                        case "影响力":
                            if (!matchedInfluenceVerb)
                            {
                                summary.SelfDelta.PlaceInfluenceCount += sign * qty;
                                extractedAny = true;
                            }
                            break;
                    }
                }

                // 4b. 在扣除同句固定费用后再分配“合计 N 个...”灵活资源费用，保证同资源重叠时支付判定 100% 精确
                if (pendingCombQty > 0)
                {
                    bool allowOri = pendingCombTypes.Contains("源岩");
                    bool allowShard = pendingCombTypes.Contains("源石");
                    bool allowIron = pendingCombTypes.Contains("异铁");
                    if (!allowOri && !allowShard && !allowIron) allowOri = true;

                    if (isCost && selfPlayer?.Resources != null)
                    {
                        int rem = pendingCombQty;
                        int availOri = Math.Max(0, selfPlayer.Resources.Originium + summary.SelfDelta.Originium);
                        int availShard = Math.Max(0, selfPlayer.Resources.OriginiumShard + summary.SelfDelta.OriginiumShard);
                        int availIron = Math.Max(0, selfPlayer.Resources.Iron + summary.SelfDelta.Iron);
                        if (allowOri && rem > 0) { int take = Math.Min(rem, availOri); summary.SelfDelta.Originium -= take; rem -= take; }
                        if (allowShard && rem > 0) { int take = Math.Min(rem, availShard); summary.SelfDelta.OriginiumShard -= take; rem -= take; }
                        if (allowIron && rem > 0) { int take = Math.Min(rem, availIron); summary.SelfDelta.Iron -= take; rem -= take; }
                        if (rem > 0)
                        {
                            if (allowOri) summary.SelfDelta.Originium -= rem;
                            else if (allowShard) summary.SelfDelta.OriginiumShard -= rem;
                            else summary.SelfDelta.Iron -= rem;
                        }
                    }
                    else
                    {
                        int signed = isCost ? -pendingCombQty : pendingCombQty;
                        if (allowOri) summary.SelfDelta.Originium += signed;
                        else if (allowShard) summary.SelfDelta.OriginiumShard += signed;
                        else summary.SelfDelta.Iron += signed;
                    }
                    extractedAny = true;
                }
            }

            return extractedAny;
        }

        private void TryPopulateEventOptionSummary(string candidateId, CandidateEffectSummary summary, GameStateView view = null, int selfPlayerId = -1)
        {
            if (string.IsNullOrEmpty(candidateId) || summary == null) return;
            if (!eventOptionIndex.TryGetValue(candidateId, out var entry)) return;

            var card = entry.Card;
            var choice = entry.Choice;
            int idx = entry.Index;
            bool extractedAny = false;

            // 1. 优先读取事件定义中已有的结构化奖励与待结算效果（官方与 DIY 事件通用）
            if (card.ChoiceRewards != null && idx >= 0 && idx < card.ChoiceRewards.Count && card.ChoiceRewards[idx] != null)
            {
                foreach (var kv in card.ChoiceRewards[idx].Enumerate())
                {
                    if (kv.Value != 0)
                    {
                        summary.SelfDelta.AddResource(kv.Key, kv.Value);
                        extractedAny = true;
                    }
                }
            }
            if (card.ChoicePendingEffects != null && idx >= 0 && idx < card.ChoicePendingEffects.Count && card.ChoicePendingEffects[idx] != null)
            {
                foreach (var eff in card.ChoicePendingEffects[idx])
                {
                    if (eff == null) continue;
                    if (eff.Kind == EventEffectKind.GainScore && eff.TargetScope == EventEffectTargetScope.Self)
                    {
                        summary.SelfDelta.Score += eff.Amount;
                        extractedAny = true;
                    }
                    else if (eff.Kind == EventEffectKind.GrantResource && eff.TargetScope == EventEffectTargetScope.Self)
                    {
                        summary.SelfDelta.AddResource(eff.ResourceType, eff.Amount);
                        extractedAny = true;
                    }
                    else if (eff.Kind == EventEffectKind.PlaceInfluence)
                    {
                        summary.SelfDelta.PlaceInfluenceCount += Math.Max(1, eff.Amount);
                        if (eff.CostAmount > 0) summary.SelfDelta.AddResource(eff.CostResourceType, -eff.CostAmount);
                        extractedAny = true;
                    }
                }
            }

            // 2. 对 Schema v1 事件（规则由 Lua 执行、描述写在 Choice.Description）做通用结构化条款提取，零卡名特判
            if (!extractedAny)
            {
                string desc = choice?.Description ?? (card.ChoiceDescriptions != null && idx >= 0 && idx < card.ChoiceDescriptions.Count ? card.ChoiceDescriptions[idx] : string.Empty);
                if (!string.IsNullOrWhiteSpace(desc))
                {
                    // 取规则正文部分（中文冒号后若存在规则正文则仅解析规则正文，避免误读剧情引语中的数字）
                    int colonIdx = desc.LastIndexOf('：');
                    if (colonIdx < 0) colonIdx = desc.LastIndexOf(':');
                    string body = colonIdx >= 0 && colonIdx + 1 < desc.Length ? desc.Substring(colonIdx + 1) : desc;
                    extractedAny = ApplyGenericRuleTextToSummary(body, summary, defaultAsCost: false, view: view, selfPlayerId: selfPlayerId);
                }
            }

            if (extractedAny)
            {
                if (summary.SelfDelta.EnterpriseUpgradeCount > 0)
                {
                    summary.MechanismScoreBonus += EvaluateBestEnterpriseUpgradeProgressionDelta(view, selfPlayerId, summary.SelfDelta.EnterpriseUpgradeCount);
                }
                summary.SourceDefinitionId = card.CardId;
                summary.CoverageLevel = ValuationCoverageLevel.Full;
                summary.CoverageGaps.Clear();
            }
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
