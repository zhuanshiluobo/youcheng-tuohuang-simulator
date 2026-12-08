using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using YC.AI.Adapters;
using YC.AI.Contracts;
using YC.AI.Execution;
using YC.AI.Ledger;
using YC.AI.Observation;
using YC.AI.Policies;
using YC.AI.Strategic;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Sessions;
using YC.Domain.Maps;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Coordination
{
    public sealed class BotSeatRuntime
    {
        public int PlayerId;
        public IBotPolicy Policy;
        public Random BotRandom;
        public StrategicContext StrategicContext = new StrategicContext();
        public InteractionLedger Ledger = new InteractionLedger();
        public CurrentOperationIntent OperationIntent = new CurrentOperationIntent();
        public int SubmittedCommands;
        public int RejectedCommands;
        public int FallbackCount;
        public string LastDiagnostic = string.Empty;
        public string LastTurnBucketKey = string.Empty;
        public Dictionary<string, int> TurnCandidateInvokeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> TurnCandidateRejectCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> InteractionInsertionInvokeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public bool TurnMoveCityCostRejected;
    }

    public sealed class BotRunReport
    {
        public bool Succeeded;
        public string FailureReason = string.Empty;
        public BotEpisodeRecord Episode = new BotEpisodeRecord();
    }

    /// <summary>
    /// 席位协调器：唯一控制权、预算与超时回退（不跳过必答），不持有可写规则对象。
    /// </summary>
    public sealed class BotSeatCoordinator
    {
        private readonly Dictionary<int, BotSeatRuntime> seats = new Dictionary<int, BotSeatRuntime>();
        private readonly BotCandidateAdapter candidateAdapter;
        private readonly RandomBaselinePolicy fallbackPolicy = new RandomBaselinePolicy();
        private readonly InteractionLedgerService ledgerService = new InteractionLedgerService();
        private readonly StrategicContextService strategicService;
        private readonly ValueProfileService defaultValueProfile = new ValueProfileService();

        public BotSeatCoordinator(
            IMapQueryService mapQuery,
            GameContentDefinitions publicDefinitions = null,
            IGameplayTextCatalog textCatalog = null,
            YC.Domain.Effects.EffectRegistry effectRegistry = null)
        {
            candidateAdapter = new BotCandidateAdapter(mapQuery, publicDefinitions, textCatalog, effectRegistry);
            strategicService = new StrategicContextService(mapQuery, defaultValueProfile, textCatalog, effectRegistry);
        }

        public void RegisterBotSeat(int playerId, IBotPolicy policy, int botRngSeed, string gameId = "")
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            seats[playerId] = new BotSeatRuntime
            {
                PlayerId = playerId,
                Policy = policy,
                BotRandom = new Random(botRngSeed),
                StrategicContext = new StrategicContext { SeatPlayerId = playerId },
                Ledger = new InteractionLedger { GameId = gameId ?? string.Empty, ObserverPlayerId = playerId }
            };
        }

        public bool IsBotControlled(int playerId) => seats.ContainsKey(playerId);

        public IReadOnlyDictionary<int, BotSeatRuntime> Seats => seats;

        public bool TryStepSingleSeat(
            GameSession session,
            int playerId,
            out BotDecision decision,
            out BotCommandSubmissionOutcome outcome,
            Action<BotSeatRuntime, BotObservation> beforeDecision = null,
            Action<BotSeatRuntime, BotObservation, BotCandidate, BotCommandSubmissionOutcome> afterSubmission = null)
        {
            decision = null;
            outcome = null;
            if (!seats.TryGetValue(playerId, out var runtime)) return false;

            var view = session.ProjectFor(GameStateViewer.Player(playerId));
            var observation = BotObservationBuilder.Build(view, playerId);

            // 自动同步 P4 交互账本（直接记账+去重）与 P5 长期上下文（按当前规则环境与席位企业家解析生效的第三层参数包）
            var tacticalPolicy = runtime.Policy as TacticalDecisionService;
            var profileSvc = tacticalPolicy != null
                ? tacticalPolicy.ResolveProfileForObservation(observation, runtime.StrategicContext)
                : defaultValueProfile;
            ledgerService.SyncFromView(runtime.Ledger, view, profileSvc);
            if (tacticalPolicy != null && tacticalPolicy.Options.EnableStrategicBonus)
            {
                strategicService.UpdateIfNeeded(runtime.StrategicContext, observation, profileSvc);
                // 路线姿态或企业家刚更新后重新解析一次生效第三层配置，保证候选枚举立即可见最新配置
                profileSvc = tacticalPolicy.ResolveProfileForObservation(observation, runtime.StrategicContext);
            }

            beforeDecision?.Invoke(runtime, observation);

            var candidates = candidateAdapter.EnumerateCandidates(
                observation,
                runtime.OperationIntent,
                allowOptionalInsertions: true,
                valueProfileService: profileSvc,
                strategicContext: runtime.StrategicContext);
            if (candidates.Count == 0) return false;

            string turnBucket = $"{observation.Round}:{observation.Phase}:{observation.ActionRound}";
            if (!string.Equals(runtime.LastTurnBucketKey, turnBucket, StringComparison.Ordinal))
            {
                runtime.LastTurnBucketKey = turnBucket;
                runtime.TurnCandidateInvokeCounts.Clear();
                runtime.TurnCandidateRejectCounts.Clear();
                runtime.InteractionInsertionInvokeCounts.Clear();
                runtime.TurnMoveCityCostRejected = false;
            }

            List<BotCandidate> selectable;
            if (observation.OpenRequests.Count == 0)
            {
                selectable = candidates.Where(c =>
                    (!runtime.TurnMoveCityCostRejected || c.CommandKind != GameCommandKind.MoveCity) &&
                    (!runtime.TurnCandidateRejectCounts.TryGetValue(c.CandidateId, out int rej) || rej < 1) &&
                    (!runtime.TurnCandidateInvokeCounts.TryGetValue(c.CandidateId, out int cnt) || cnt < 6)).ToList();
            }
            else
            {
                selectable = candidates.Where(c =>
                    c.Category != "settlement.optional_insertion" ||
                    !runtime.InteractionInsertionInvokeCounts.TryGetValue(c.CandidateId, out int cnt) ||
                    cnt < 1).ToList();
            }
            if (selectable.Count == 0) selectable = candidates;

            BotDecision chosenDecision = null;
            try
            {
                chosenDecision = runtime.Policy.SelectDecision(
                    observation,
                    selectable,
                    runtime.StrategicContext,
                    runtime.Ledger,
                    runtime.OperationIntent,
                    runtime.BotRandom);
            }
            catch (Exception ex)
            {
                runtime.FallbackCount++;
                runtime.LastDiagnostic = "policy_exception:" + ex.Message;
                chosenDecision = null;
            }

            BotCandidate selected = chosenDecision == null
                ? null
                : selectable.FirstOrDefault(c => c.CandidateId == chosenDecision.SelectedCandidateId);

            if (selected == null)
            {
                runtime.FallbackCount++;
                chosenDecision = fallbackPolicy.SelectDecision(
                    observation,
                    selectable,
                    runtime.StrategicContext,
                    runtime.Ledger,
                    runtime.OperationIntent,
                    runtime.BotRandom);
                chosenDecision.FallbackReason = string.IsNullOrEmpty(runtime.LastDiagnostic) ? "empty_policy_selection" : runtime.LastDiagnostic;
                selected = selectable.First(c => c.CandidateId == chosenDecision.SelectedCandidateId);
            }

            decision = chosenDecision;

            outcome = BotCommandAdapter.SubmitWithRevalidation(session, observation, selected);
            afterSubmission?.Invoke(runtime, observation, selected, outcome);
            if (outcome.Submitted) runtime.SubmittedCommands++;
            if (!outcome.Accepted)
            {
                runtime.RejectedCommands++;
                runtime.LastDiagnostic = $"{outcome.ErrorCode}:{outcome.Reason}";
                // 被规则拒绝的候选项单独计入拒绝计数，避免重复命中同一非法候选而卡死，同时不误伤合法可多次触发的快速能力
                if (observation.OpenRequests.Count == 0)
                {
                    runtime.TurnCandidateRejectCounts.TryGetValue(selected.CandidateId, out int prevRej);
                    runtime.TurnCandidateRejectCounts[selected.CandidateId] = prevRej + 1;
                    if (selected.CommandKind == GameCommandKind.MoveCity &&
                        (outcome.ErrorCode == CommandErrorCode.InsufficientResource ||
                         (observation.Self?.Resources?.OriginiumShard ?? 0) < 2))
                    {
                        runtime.TurnMoveCityCostRejected = true;
                    }
                }
                else if (selected.Category == "settlement.optional_insertion")
                {
                    runtime.InteractionInsertionInvokeCounts.TryGetValue(selected.CandidateId, out int prev);
                    runtime.InteractionInsertionInvokeCounts[selected.CandidateId] = prev + 1;
                }
            }
            else
            {
                if (observation.OpenRequests.Count == 0)
                {
                    runtime.TurnCandidateInvokeCounts.TryGetValue(selected.CandidateId, out int prev);
                    runtime.TurnCandidateInvokeCounts[selected.CandidateId] = prev + 1;
                }
                else if (selected.Category == "settlement.optional_insertion")
                {
                    runtime.InteractionInsertionInvokeCounts.TryGetValue(selected.CandidateId, out int prev);
                    runtime.InteractionInsertionInvokeCounts[selected.CandidateId] = prev + 1;
                }
                UpdateOperationIntentAfterCommit(runtime.OperationIntent, observation, selected);
            }

            return outcome.Accepted;
        }

        public BotRunReport RunHeadlessEpisode(
            GameSession session,
            int seed,
            int maxCommands = 3000,
            bool recordDecisions = false,
            Action<BotSeatRuntime, BotObservation> beforeDecision = null,
            Action<BotSeatRuntime, BotObservation, BotCandidate, BotCommandSubmissionOutcome> afterSubmission = null)
        {
            if (session == null) throw new ArgumentNullException(nameof(session));
            var sw = Stopwatch.StartNew();
            var report = new BotRunReport
            {
                Episode = new BotEpisodeRecord
                {
                    GameId = session.State.GameId,
                    Seed = seed,
                    PlayerCount = session.State.Players.Count,
                    RuleModeId = session.State.RuleConfiguration?.RuleModeId ?? "standard"
                }
            };
            foreach (var kv in seats)
            {
                report.Episode.SeatPolicies[kv.Key] = kv.Value.Policy.PolicyId;
                kv.Value.Ledger.GameId = session.State.GameId;
            }

            var orderedSeats = seats.Keys.OrderBy(id => id).ToList();
            int steps = 0;
            while (steps < maxCommands)
            {
                var state = session.State;
                if ((state.Round == 8 && state.Phase == GamePhase.FinalScoring && state.FinalScoring?.IsResolved == true) ||
                    state.Phase == GamePhase.GameOver)
                {
                    report.Succeeded = true;
                    break;
                }

                if (state.EffectRuntime.Status == EffectRuntimeStatus.PausedFault ||
                    !string.IsNullOrEmpty(state.EffectRuntime.LastFaultCode) ||
                    state.EffectRuntime.EffectNodes.Any(n => n.Status == EffectNodeStatus.Faulted))
                {
                    report.FailureReason = "effect_fault:" + state.EffectRuntime.LastFaultCode + ":" + state.EffectRuntime.LastFaultMessage;
                    report.Episode.FaultCode = state.EffectRuntime.LastFaultCode;
                    break;
                }

                bool progressed = false;
                // 优先调度当前存在未决开放交互（含旁路响应）的席位，避免主操作玩家在他人待选择期间提交常规行动触发 PendingChoiceRequired 并误伤当轮候选
                bool AnyOpenForSeat(int seatId) => state.EffectRuntime.InteractionRequests.Any(r =>
                    r.Status == "open" && r.AnsweringPlayerId == seatId &&
                    !r.Kind.StartsWith(YC.Domain.State.InteractionRequest.MainlineCompletionInteractionPrefix, StringComparison.Ordinal) &&
                    r.Kind != "collection.task");
                bool anySeatHasOpen = orderedSeats.Any(AnyOpenForSeat);

                foreach (int pid in orderedSeats.OrderByDescending(id => AnyOpenForSeat(id) ? 1 : 0))
                {
                    bool hasOpenForSeat = AnyOpenForSeat(pid);
                    if (anySeatHasOpen && !hasOpenForSeat)
                    {
                        continue;
                    }
                    if (!hasOpenForSeat && state.Phase != GamePhase.ResourceCollection && state.CurrentPlayerId != pid)
                    {
                        continue;
                    }

                    if (TryStepSingleSeat(session, pid, out var decision, out var outcome, beforeDecision, afterSubmission))
                    {
                        steps++;
                        if (decision != null)
                        {
                            if (decision.Breakdown.CoverageRatio >= 0.99) report.Episode.FullValuationCount++;
                            else if (decision.Breakdown.CoverageRatio > 0) report.Episode.PartialValuationCount++;
                            else report.Episode.UncoveredValuationCount++;
                            if (!string.IsNullOrEmpty(decision.FallbackReason)) report.Episode.FallbackCount++;
                            if (recordDecisions) report.Episode.Decisions.Add(decision);
                        }
                        progressed = true;
                        break;
                    }
                    else if (outcome != null && outcome.Submitted && !outcome.Accepted && !outcome.NeedsRefresh)
                    {
                        // 尝试回退一次随机合法候选，防止同一坏候选死循环
                        var view = session.ProjectFor(GameStateViewer.Player(pid));
                        var obs = BotObservationBuilder.Build(view, pid);
                        var retryProfile = (seats[pid].Policy as TacticalDecisionService)?.ValueProfile ?? defaultValueProfile;
                        var all = candidateAdapter.EnumerateCandidates(obs, seats[pid].OperationIntent, allowOptionalInsertions: true, valueProfileService: retryProfile);
                        foreach (var alt in all.Where(c => c.CandidateId != decision?.SelectedCandidateId))
                        {
                            var retry = BotCommandAdapter.SubmitWithRevalidation(session, obs, alt);
                            if (retry.Accepted)
                            {
                                steps++;
                                report.Episode.FallbackCount++;
                                progressed = true;
                                break;
                            }
                        }
                        if (progressed) break;
                    }
                }

                if (!progressed)
                {
                    string openDetails = string.Join(";", state.EffectRuntime.InteractionRequests
                        .Where(r => r.Status == "open")
                        .Select(r => $"{r.Kind}(id={r.GetStableInteractionId()},schema={r.AnswerSchema},p={r.AnsweringPlayerId},cands={r.CandidateIds.Count},min={r.MinSelections},max={r.MaxSelections},decl={r.AllowDecline})"));
                    string seatDiags = string.Join(";", seats.Values.Where(s => !string.IsNullOrEmpty(s.LastDiagnostic)).Select(s => $"P{s.PlayerId}:{s.LastDiagnostic}"));
                    report.FailureReason = $"no_legal_progress:round={state.Round},phase={state.Phase},current={state.CurrentPlayerId},win={state.EffectRuntime.ActiveSettlementWindowId},open=[{openDetails}],diags=[{seatDiags}]";
                    break;
                }
            }

            if (!report.Succeeded && string.IsNullOrEmpty(report.FailureReason))
            {
                report.FailureReason = $"command_budget_exhausted:{maxCommands}";
            }

            sw.Stop();
            var finalState = session.State;
            report.Episode.TotalCommands = steps;
            report.Episode.CompletedRounds = finalState.Round;
            report.Episode.ElapsedSeconds = sw.Elapsed.TotalSeconds;
            foreach (var p in finalState.Players)
            {
                report.Episode.FinalScores[p.PlayerId] = p.Score;
            }
            if (finalState.FinalScoring != null && finalState.FinalScoring.IsResolved)
            {
                report.Episode.WinnerPlayerIds.AddRange(finalState.FinalScoring.WinnerPlayerIds);
            }
            return report;
        }

        private static void UpdateOperationIntentAfterCommit(
            CurrentOperationIntent intent,
            BotObservation observation,
            BotCandidate selected)
        {
            if (intent == null || selected == null) return;
            if (selected.Category == "end_action" || selected.Category == "collect_resource")
            {
                intent.Clear();
                return;
            }

            if (selected.Category == "payment.choice" || selected.Category == "build_facility")
            {
                intent.OperationId = selected.CandidateId;
                intent.ActionKind = selected.Category;
                intent.StartedRound = observation.Round;
                intent.StartedRevision = observation.StateRevision;
                intent.SelectedSteps.Add(selected.CandidateId);
                intent.CommittedCost = selected.KnownCost ?? new AssetDelta();
                intent.ExpectedSummary = selected.EffectSummary ?? new CandidateEffectSummary();
            }
            else if (observation.OpenRequests.Count == 0)
            {
                intent.Clear();
            }
        }
    }
}
