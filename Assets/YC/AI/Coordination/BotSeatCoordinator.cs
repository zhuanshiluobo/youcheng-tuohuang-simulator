using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using YC.AI.Adapters;
using YC.AI.Contracts;
using YC.AI.Diagnostics;
using YC.AI.Execution;
using YC.AI.Ledger;
using YC.AI.Observation;
using YC.AI.Persistence;
using YC.AI.Policies;
using YC.AI.Strategic;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Sessions;
using YC.Domain.Commands;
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
        public SerializableBotRandom BotRandom;
        public StrategicContext StrategicContext = new StrategicContext();
        public InteractionLedger Ledger = new InteractionLedger();
        public CurrentOperationIntent OperationIntent = new CurrentOperationIntent();
        public int SubmittedCommands;
        public int RejectedCommands;
        public int FallbackCount;
        public string LastDiagnostic = string.Empty;
        public string LastTurnBucketKey = string.Empty;
        public int LastTurnRound = -1;
        public GamePhase LastTurnPhase = GamePhase.Setup;
        public int LastTurnCurrentPlayerId = -1;
        public int MintedCommandSequence;
        public Dictionary<string, int> TurnCandidateInvokeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> TurnCandidateRejectCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> InteractionInsertionInvokeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        public bool TurnMoveCityCostRejected;
    }

    [Serializable]
    public sealed class BotDecisionTiming
    {
        public double ObservationMs;
        public double ProfileMs;
        public double LedgerMs;
        public double StrategicMs;
        public double EnumerateMs;
        public double FilterMs;
        public double ScoreMs;
        public double MintMs;
        public double TotalMs;
        public int AllCandidateCount;
        public int SelectableCandidateCount;
    }

    public sealed class BotPreparedDecision
    {
        public int PlayerId;
        public BotObservation Observation;
        public IReadOnlyList<BotCandidate> AllCandidates;
        public IReadOnlyList<BotCandidate> SelectableCandidates;
        public BotCandidate SelectedCandidate;
        public BotDecision Decision;
        public GameCommand MintedCommand;
        public bool UsedFallback;
        public BotDecisionTiming Timing;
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
        private readonly GameContentDefinitions publicDefinitions;
        private readonly RandomBaselinePolicy fallbackPolicy = new RandomBaselinePolicy();
        private readonly InteractionLedgerService ledgerService = new InteractionLedgerService();
        private readonly StrategicContextService strategicService;
        private readonly ValueProfileService defaultValueProfile = new ValueProfileService();
        private readonly BotTraceRecorder traceRecorder;

        public BotSeatCoordinator(
            IMapQueryService mapQuery,
            GameContentDefinitions publicDefinitions = null,
            IGameplayTextCatalog textCatalog = null,
            YC.Domain.Effects.EffectRegistry effectRegistry = null,
            BotTraceRecorder traceRecorder = null)
        {
            this.publicDefinitions = publicDefinitions ?? effectRegistry?.ContentDefinitions;
            candidateAdapter = new BotCandidateAdapter(mapQuery, this.publicDefinitions, textCatalog, effectRegistry);
            strategicService = new StrategicContextService(mapQuery, defaultValueProfile, textCatalog, effectRegistry, this.publicDefinitions);
            this.traceRecorder = traceRecorder;
        }

        public void RegisterBotSeat(int playerId, IBotPolicy policy, int botRngSeed, string gameId = "")
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            seats[playerId] = new BotSeatRuntime
            {
                PlayerId = playerId,
                Policy = policy,
                BotRandom = new SerializableBotRandom(botRngSeed),
                StrategicContext = new StrategicContext { SeatPlayerId = playerId },
                Ledger = new InteractionLedger { GameId = gameId ?? string.Empty, ObserverPlayerId = playerId }
            };
        }

        public bool IsBotControlled(int playerId) => seats.ContainsKey(playerId);

        public IReadOnlyDictionary<int, BotSeatRuntime> Seats => seats;

        public bool TryPrepareDecision(
            GameStateView playerProjectedView,
            int playerId,
            out BotPreparedDecision prepared,
            out string skipReason,
            bool allowOptionalInsertions = true,
            Func<BotCandidate, bool> candidateFilter = null,
            Action<BotSeatRuntime, BotObservation> beforeDecision = null)
        {
            prepared = null;
            skipReason = string.Empty;
            if (playerProjectedView == null)
            {
                skipReason = "view_null";
                return false;
            }
            if (!seats.TryGetValue(playerId, out var runtime))
            {
                skipReason = "seat_not_registered";
                return false;
            }

            long tTotal0 = Stopwatch.GetTimestamp();
            double toMs = 1000.0 / Stopwatch.Frequency;
            var observation = BotObservationBuilder.Build(playerProjectedView, playerId);
            long tObs1 = Stopwatch.GetTimestamp();
            if (observation != null && observation.PublicDefinitions == null)
                observation.PublicDefinitions = publicDefinitions;
            if (!ShouldBotAct(observation))
            {
                skipReason = "not_actionable";
                return false;
            }

            if (!string.Equals(runtime.Ledger?.GameId ?? string.Empty, observation.GameId ?? string.Empty, StringComparison.Ordinal))
            {
                runtime.Ledger = new InteractionLedger { GameId = observation.GameId ?? string.Empty, ObserverPlayerId = playerId };
                runtime.StrategicContext = new StrategicContext { SeatPlayerId = playerId };
                runtime.OperationIntent = new CurrentOperationIntent();
                runtime.TurnCandidateInvokeCounts.Clear();
                runtime.TurnCandidateRejectCounts.Clear();
                runtime.InteractionInsertionInvokeCounts.Clear();
                runtime.TurnMoveCityCostRejected = false;
                runtime.LastTurnBucketKey = string.Empty;
            }

            string turnBucket = $"{observation.Round}:{observation.Phase}:{observation.ActionRound}";
            if (!string.Equals(runtime.LastTurnBucketKey, turnBucket, StringComparison.Ordinal))
            {
                runtime.LastTurnBucketKey = turnBucket;
                runtime.LastTurnRound = observation.Round;
                runtime.LastTurnPhase = observation.Phase;
                runtime.LastTurnCurrentPlayerId = observation.CurrentPlayerId;
                runtime.TurnCandidateInvokeCounts.Clear();
                runtime.TurnCandidateRejectCounts.Clear();
                runtime.InteractionInsertionInvokeCounts.Clear();
                runtime.TurnMoveCityCostRejected = false;
            }

            if (observation.OpenRequests.Count == 0 &&
                runtime.OperationIntent != null &&
                !string.IsNullOrEmpty(runtime.OperationIntent.RequestId))
            {
                runtime.OperationIntent.Clear();
            }

            // 自动同步 P4 交互账本（直接记账+去重）与 P5 长期上下文（按当前规则环境与席位企业家解析生效的第三层参数包）
            long tProf0 = Stopwatch.GetTimestamp();
            var tacticalPolicy = runtime.Policy as TacticalDecisionService;
            var profileSvc = tacticalPolicy != null
                ? tacticalPolicy.ResolveProfileForObservation(observation, runtime.StrategicContext)
                : defaultValueProfile;
            long tProf1 = Stopwatch.GetTimestamp();
            ledgerService.SyncFromView(runtime.Ledger, playerProjectedView, profileSvc);
            long tLedger1 = Stopwatch.GetTimestamp();
            long tStrat0 = tLedger1;
            long tStrat1 = tStrat0;
            if (tacticalPolicy != null && tacticalPolicy.Options.EnableStrategicBonus)
            {
                runtime.StrategicContext = strategicService.UpdateIfNeeded(runtime.StrategicContext, observation, profileSvc);
                tStrat1 = Stopwatch.GetTimestamp();
                // 路线姿态或企业家刚更新后重新解析一次生效第三层配置，保证候选枚举立即可见最新配置
                long tProf2Start = tStrat1;
                profileSvc = tacticalPolicy.ResolveProfileForObservation(observation, runtime.StrategicContext);
                tProf1 += Stopwatch.GetTimestamp() - tProf2Start;
            }

            if (runtime.OperationIntent != null && runtime.OperationIntent.IsActive)
            {
                bool stale = observation.Round != runtime.OperationIntent.StartedRound ||
                             (observation.OpenRequests.Count == 0 && observation.StateRevision != runtime.OperationIntent.StartedRevision);
                if (!stale && observation.OpenRequests.Count > 0 && !string.IsNullOrEmpty(runtime.OperationIntent.SourceEffectId))
                {
                    bool anyMatching = observation.OpenRequests.Any(r => r != null && (
                        r.OwnerEffectId == runtime.OperationIntent.SourceEffectId ||
                        r.SourceNodeId == runtime.OperationIntent.SourceEffectId ||
                        (!string.IsNullOrEmpty(runtime.OperationIntent.RequestId) && r.InteractionId == runtime.OperationIntent.RequestId)));
                    if (!anyMatching)
                        stale = true;
                }
                if (stale)
                {
                    runtime.OperationIntent.Clear();
                }
            }

            beforeDecision?.Invoke(runtime, observation);

            long tEnum0 = Stopwatch.GetTimestamp();
            var candidates = candidateAdapter.EnumerateCandidates(
                observation,
                runtime.OperationIntent,
                allowOptionalInsertions,
                valueProfileService: profileSvc,
                strategicContext: runtime.StrategicContext);
            long tEnum1 = Stopwatch.GetTimestamp();
            if (candidates.Count == 0)
            {
                skipReason = "no_candidates";
                return false;
            }

            List<BotCandidate> selectable;
            if (observation.OpenRequests.Count == 0)
            {
                selectable = candidates.Where(c =>
                    c != null &&
                    (candidateFilter == null || candidateFilter(c)) &&
                    (!runtime.TurnMoveCityCostRejected || c.CommandKind != GameCommandKind.MoveCity) &&
                    !IsMainWindowCandidateRejected(runtime, observation, c.CandidateId) &&
                    (!runtime.TurnCandidateInvokeCounts.TryGetValue(c.CandidateId, out int cnt) || cnt < 6)).ToList();
            }
            else
            {
                bool hasUnpayableSubstitutablePayment = observation.OpenRequests.Any(r =>
                    r != null &&
                    (r.Kind == "effect.resource.payment_confirmation" ||
                     r.Kind == "effect.resource.payment_choice" ||
                     r.Kind == "action.decline_effect") &&
                    r.PromptParameters?.Properties?.Any(p => p.Name == "canPay" && p.Value?.Kind == NormalizedValueKind.Boolean && !p.Value.BooleanValue) == true &&
                    r.PromptParameters?.Properties?.Any(p => p.Name == "canSubstitute" && p.Value?.Kind == NormalizedValueKind.Boolean && p.Value.BooleanValue) == true);
                int maxInsertionCount = hasUnpayableSubstitutablePayment ? 3 : 1;
                selectable = candidates.Where(c =>
                    c != null &&
                    (candidateFilter == null || candidateFilter(c)) &&
                    !IsOpenRequestCandidateRejected(runtime, observation, c) &&
                    (c.Category != "settlement.optional_insertion" ||
                     !runtime.InteractionInsertionInvokeCounts.TryGetValue(BuildInsertionKey(c), out int cnt) ||
                     cnt < maxInsertionCount)).ToList();
            }
            long tFilter1 = Stopwatch.GetTimestamp();

            if (selectable.Count == 0)
            {
                skipReason = "all_candidates_rejected_at_revision";
                return false;
            }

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

            bool usedFallback = false;
            if (selected == null)
            {
                usedFallback = true;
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
            long tScore1 = Stopwatch.GetTimestamp();

            var mintedCommand = GameCommandDto.FromCommand(selected.Command).ToCommand();
            mintedCommand.CommandId = $"bot-p{playerId}-r{observation.StateRevision}-n{++runtime.MintedCommandSequence}-{Guid.NewGuid():N}";
            long tMint1 = Stopwatch.GetTimestamp();

            prepared = new BotPreparedDecision
            {
                PlayerId = playerId,
                Observation = observation,
                AllCandidates = candidates,
                SelectableCandidates = selectable,
                SelectedCandidate = selected,
                Decision = chosenDecision,
                MintedCommand = mintedCommand,
                UsedFallback = usedFallback,
                Timing = new BotDecisionTiming
                {
                    ObservationMs = (tObs1 - tTotal0) * toMs,
                    ProfileMs = (tProf1 - tProf0) * toMs,
                    LedgerMs = (tLedger1 - tProf1) * toMs,
                    StrategicMs = (tStrat1 - tStrat0) * toMs,
                    EnumerateMs = (tEnum1 - tEnum0) * toMs,
                    FilterMs = (tFilter1 - tEnum1) * toMs,
                    ScoreMs = (tScore1 - tFilter1) * toMs,
                    MintMs = (tMint1 - tScore1) * toMs,
                    TotalMs = (tMint1 - tTotal0) * toMs,
                    AllCandidateCount = candidates.Count,
                    SelectableCandidateCount = selectable.Count
                }
            };
            return true;
        }

        public void RecordSubmissionOutcome(int playerId, BotPreparedDecision prepared, BotCommandSubmissionOutcome outcome)
        {
            if (outcome == null) return;
            RecordSubmissionOutcome(
                playerId,
                prepared,
                outcome.Accepted,
                outcome.ErrorCode,
                outcome.Reason,
                outcome.NeedsRefresh);
        }

        public void RecordSubmissionOutcome(
            int playerId,
            BotPreparedDecision prepared,
            bool accepted,
            CommandErrorCode errorCode = CommandErrorCode.None,
            string reason = "",
            bool needsRefresh = false)
        {
            if (prepared?.Observation == null || prepared.SelectedCandidate == null) return;
            if (!seats.TryGetValue(playerId, out var runtime)) return;

            var observation = prepared.Observation;
            var selected = prepared.SelectedCandidate;

            if (accepted)
            {
                runtime.SubmittedCommands++;
                if (observation.OpenRequests.Count == 0)
                {
                    runtime.TurnCandidateInvokeCounts.TryGetValue(selected.CandidateId, out int prev);
                    runtime.TurnCandidateInvokeCounts[selected.CandidateId] = prev + 1;
                }
                else if (selected.Category == "settlement.optional_insertion")
                {
                    string insKey = BuildInsertionKey(selected);
                    runtime.InteractionInsertionInvokeCounts.TryGetValue(insKey, out int prev);
                    runtime.InteractionInsertionInvokeCounts[insKey] = prev + 1;
                }
                UpdateOperationIntentAfterCommit(runtime.OperationIntent, observation, selected);
                traceRecorder?.Record(prepared.Decision);
                return;
            }

            runtime.RejectedCommands++;
            runtime.LastDiagnostic = $"{errorCode}:{reason}";

            if (needsRefresh ||
                errorCode == CommandErrorCode.StateRevisionMismatch ||
                string.Equals(reason, "上一条人机命令尚未执行。", StringComparison.Ordinal))
            {
                return;
            }

            if (observation.OpenRequests.Count == 0)
            {
                string key = BuildMainWindowRejectKey(observation.Round, observation.Phase, observation.ActionRound, selected.CandidateId);
                runtime.TurnCandidateRejectCounts.TryGetValue(key, out int prevRej);
                runtime.TurnCandidateRejectCounts[key] = prevRej + 1;
                if (selected.CommandKind == GameCommandKind.MoveCity &&
                    (errorCode == CommandErrorCode.InsufficientResource ||
                     (observation.Self?.Resources?.OriginiumShard ?? 0) < 2))
                {
                    runtime.TurnMoveCityCostRejected = true;
                }
            }
            else
            {
                string openKey = BuildOpenRequestRejectKey(observation.StateRevision, selected.RequestId, selected.CandidateId);
                runtime.TurnCandidateRejectCounts.TryGetValue(openKey, out int prevRej);
                runtime.TurnCandidateRejectCounts[openKey] = prevRej + 1;
                if (selected.Category == "settlement.optional_insertion")
                {
                    string insKey = BuildInsertionKey(selected);
                    runtime.InteractionInsertionInvokeCounts.TryGetValue(insKey, out int prev);
                    runtime.InteractionInsertionInvokeCounts[insKey] = prev + 1;
                }
            }
        }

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
            const int maxAttemptsPerStep = 64;
            for (int attempt = 0; attempt < maxAttemptsPerStep; attempt++)
            {
                if (!TryPrepareDecision(
                        view,
                        playerId,
                        out var prepared,
                        out string skipReason,
                        allowOptionalInsertions: true,
                        candidateFilter: null,
                        beforeDecision: attempt == 0 ? beforeDecision : null))
                {
                    if (!string.IsNullOrEmpty(skipReason) && skipReason != "not_actionable")
                    {
                        runtime.LastDiagnostic = string.IsNullOrEmpty(runtime.LastDiagnostic) || runtime.LastDiagnostic == skipReason
                            ? skipReason
                            : $"{skipReason}[last={runtime.LastDiagnostic}]";
                    }
                    break;
                }

                decision = prepared.Decision;
                outcome = BotCommandAdapter.SubmitWithRevalidation(
                    session,
                    prepared.Observation,
                    prepared.SelectedCandidate,
                    prepared.MintedCommand);
                afterSubmission?.Invoke(runtime, prepared.Observation, prepared.SelectedCandidate, outcome);
                RecordSubmissionOutcome(playerId, prepared, outcome);

                if (outcome.Accepted)
                {
                    return true;
                }
                if (outcome.NeedsRefresh)
                {
                    break;
                }
            }

            return false;
        }

        private static bool ShouldBotAct(BotObservation observation)
        {
            if (observation == null) return false;
            if (observation.OpenRequests.Count > 0) return true;
            var view = observation.View;
            if (view == null) return false;
            if (view.Phase == GamePhase.GameOver) return false;
            if (view.Phase == GamePhase.ResourceCollection)
            {
                return observation.Self != null && !observation.Self.HasCollectedResourcesThisRound;
            }
            if (view.WaitingForPlayerIds != null && view.WaitingForPlayerIds.Count > 0)
            {
                return false;
            }
            return view.CurrentPlayerId == observation.SeatPlayerId;
        }

        private static string BuildMainWindowRejectKey(int round, GamePhase phase, int actionRound, string candidateId)
        {
            return $"win|{round}|{(int)phase}|{actionRound}|{candidateId ?? string.Empty}";
        }

        private static string BuildOpenRequestRejectKey(int stateRevision, string requestId, string candidateId)
        {
            return $"req|{stateRevision}|{requestId ?? string.Empty}|{candidateId ?? string.Empty}";
        }

        private static string BuildInsertionKey(BotCandidate candidate)
        {
            string id = candidate?.CandidateId ?? string.Empty;
            if (id.Length > 2 && id[0] == 'r')
            {
                int colon = id.IndexOf(':');
                if (colon > 1 && int.TryParse(id.Substring(1, colon - 1), out _))
                {
                    id = id.Substring(colon + 1);
                }
            }
            return id;
        }

        private static bool IsMainWindowCandidateRejected(BotSeatRuntime runtime, BotObservation observation, string candidateId)
        {
            if (runtime == null || observation == null) return false;
            string key = BuildMainWindowRejectKey(observation.Round, observation.Phase, observation.ActionRound, candidateId);
            return runtime.TurnCandidateRejectCounts.TryGetValue(key, out int rej) && rej >= 1;
        }

        private static bool IsOpenRequestCandidateRejected(BotSeatRuntime runtime, BotObservation observation, BotCandidate candidate)
        {
            if (runtime == null || observation == null || candidate == null) return false;
            string key = BuildOpenRequestRejectKey(observation.StateRevision, candidate.RequestId, candidate.CandidateId);
            return runtime.TurnCandidateRejectCounts.TryGetValue(key, out int rej) && rej >= 1;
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
            if (selected.Category == "end_action" || selected.Category == "collect_resource" ||
                selected.EffectSummary?.IsDeclineOrEnd == true)
            {
                intent.Clear();
                return;
            }

            bool hasCommittedStep = selected.Category == "payment.choice" ||
                                    selected.Category == "build_facility" ||
                                    (selected.KnownCost != null && !selected.KnownCost.IsZero());
            if (hasCommittedStep)
            {
                var reqView = string.IsNullOrEmpty(selected.RequestId) || observation?.OpenRequests == null
                    ? null
                    : observation.OpenRequests.FirstOrDefault(r => r != null && r.InteractionId == selected.RequestId);
                string resolvedSourceEffect = !string.IsNullOrEmpty(reqView?.OwnerEffectId)
                    ? reqView.OwnerEffectId
                    : !string.IsNullOrEmpty(reqView?.SourceNodeId)
                        ? reqView.SourceNodeId
                        : selected.SourceId ?? string.Empty;

                if (string.IsNullOrEmpty(intent.OperationId))
                    intent.OperationId = selected.CandidateId;
                intent.RequestId = selected.RequestId ?? string.Empty;
                if (!string.IsNullOrEmpty(resolvedSourceEffect))
                    intent.SourceEffectId = resolvedSourceEffect;
                if (string.IsNullOrEmpty(intent.ActionKind))
                    intent.ActionKind = selected.Category;
                if (intent.StartedRound <= 0)
                    intent.StartedRound = observation?.Round ?? 0;
                if (intent.StartedRevision <= 0)
                    intent.StartedRevision = observation?.StateRevision ?? 0;

                if (!intent.SelectedSteps.Contains(selected.CandidateId))
                    intent.SelectedSteps.Add(selected.CandidateId);
                string strippedKey = BuildInsertionKey(selected);
                if (!string.IsNullOrEmpty(strippedKey) && !intent.SelectedSteps.Contains(strippedKey))
                    intent.SelectedSteps.Add(strippedKey);

                intent.CommittedCost = selected.KnownCost ?? new AssetDelta();
                intent.ExpectedSummary = selected.EffectSummary ?? new CandidateEffectSummary();
            }
            else if (observation != null && observation.OpenRequests.Count > 0 && intent.IsActive)
            {
                if (!string.IsNullOrEmpty(selected.RequestId))
                    intent.RequestId = selected.RequestId;
                if (!intent.SelectedSteps.Contains(selected.CandidateId))
                    intent.SelectedSteps.Add(selected.CandidateId);
            }
            else if (observation == null || observation.OpenRequests.Count == 0)
            {
                intent.Clear();
            }
        }
    }
}
