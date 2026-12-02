using System;
using System.Collections.Generic;
using System.Linq;
using YC.AI.Adapters;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Execution;
using YC.AI.Ledger;
using YC.AI.Observation;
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

namespace YC.Presentation
{
    /// <summary>
    /// 局内人机运行驱动器：负责将房间人机配置接入 YC.AI 决策策略，
    /// 并分别通过本地 GameSession 或联机 Host DeterministicSimulationCoordinator 推进出招。
    /// </summary>
    public sealed class GameplayBotDriver : IDisposable
    {
        public const float DefaultStepIntervalSeconds = 0.25f;

        private readonly GameSession session;
        private readonly LaunchMode launchMode;
        private readonly IMapQueryService mapQuery;
        private readonly CommandSubmissionController commandSubmission;
        private readonly Action onLocalStepCommitted;
        private readonly BotMatchController botController;
        private readonly BotCandidateAdapter candidateAdapter;
        private readonly InteractionLedgerService ledgerService = new InteractionLedgerService();
        private readonly StrategicContextService strategicService;
        private readonly ValueProfileService fallbackValueProfile = new ValueProfileService();
        private readonly RandomBaselinePolicy fallbackPolicy = new RandomBaselinePolicy();
        private readonly HashSet<int> botPlayerIds = new HashSet<int>();
        private readonly HashSet<int> inFlightHostQueries = new HashSet<int>();
        private readonly string gameId;
        private readonly float stepIntervalSeconds;
        private float stepTimer;
        private bool disposed;

        public bool IsEnabled => !disposed && botPlayerIds.Count > 0 && BotMatchController.CanDriveBots(launchMode);
        public int BotCount => botPlayerIds.Count;
        public BotMatchController BotController => botController;

        internal GameplayBotDriver(
            GameSession session,
            GameLaunchContext launchContext,
            IMapQueryService mapQuery,
            CommandSubmissionController commandSubmission,
            GameContentDefinitions publicDefinitions,
            IGameplayTextCatalog textCatalog,
            Action onLocalStepCommitted = null,
            float stepIntervalSeconds = DefaultStepIntervalSeconds)
        {
            this.session = session;
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.commandSubmission = commandSubmission;
            this.onLocalStepCommitted = onLocalStepCommitted;
            this.stepIntervalSeconds = Math.Max(0.01f, stepIntervalSeconds);
            launchMode = launchContext?.Mode ?? LaunchMode.Local;
            gameId = session?.State?.GameId ?? launchContext?.GameId ?? string.Empty;

            botController = new BotMatchController(launchMode, mapQuery, publicDefinitions, textCatalog);
            candidateAdapter = new BotCandidateAdapter(mapQuery, publicDefinitions, textCatalog);
            strategicService = new StrategicContextService(mapQuery, fallbackValueProfile);

            var botSeats = launchContext?.Players?
                .Where(seat => seat != null && seat.IsBot && seat.PlayerId > 0)
                .OrderBy(seat => seat.PlayerId)
                .ToList() ?? new List<PlayerSeat>();

            if (botSeats.Count == 0 || !BotMatchController.CanDriveBots(launchMode))
            {
                return;
            }

            foreach (var seat in botSeats)
            {
                botPlayerIds.Add(seat.PlayerId);
            }

            ConfigurePoliciesAndRestore(botSeats, launchContext?.RestoreData?.BotStateJson);
        }

        public bool IsBotPlayer(int playerId) => botPlayerIds.Contains(playerId);

        public void Tick(float unscaledDeltaTime)
        {
            if (!IsEnabled || session == null) return;
            stepTimer += Math.Max(0f, unscaledDeltaTime);
            if (stepTimer < stepIntervalSeconds) return;
            stepTimer = 0f;

            if (launchMode == LaunchMode.Local)
            {
                StepLocalOnce();
            }
            else if (launchMode == LaunchMode.Host)
            {
                StepHostOnce();
            }
        }

        public bool StepLocalOnce()
        {
            if (!IsEnabled || launchMode != LaunchMode.Local || session == null) return false;
            var state = session.RuleState;
            if (state == null || state.Phase == GamePhase.GameOver ||
                state.EffectRuntime?.Status == EffectRuntimeStatus.PausedFault)
            {
                return false;
            }

            var windows = OperationWindowService.ReadOpenWindows(state);
            var candidateBotId = SelectEligibleBotPlayer(windows, state.CurrentPlayerId, _ => true);
            if (candidateBotId <= 0) return false;

            if (botController.TryStep(session, candidateBotId, out _, out var outcome) && outcome?.Accepted == true)
            {
                onLocalStepCommitted?.Invoke();
                return true;
            }

            return false;
        }

        public bool StepHostOnce()
        {
            if (!IsEnabled || launchMode != LaunchMode.Host) return false;
            var coordinator = commandSubmission?.ActiveSimulationCoordinator;
            if (coordinator == null || !coordinator.TryReadPublishedSnapshot(out var snapshot) || snapshot == null)
            {
                return false;
            }

            if (snapshot.IsStopped || snapshot.IsRecoveringConfirmedPrefix ||
                snapshot.Phase == GamePhase.GameOver || snapshot.FinalScoringResolved ||
                snapshot.WindowExecution?.BlocksSubmission == true)
            {
                return false;
            }

            var permissions = snapshot.ReadWindowPermissions();
            if (permissions == null || permissions.Count == 0) return false;

            var eligibleBotId = SelectEligibleBotPlayer(
                permissions,
                snapshot.CurrentPlayerId,
                snapshot.WindowExecution,
                coordinator);
            if (eligibleBotId <= 0) return false;

            inFlightHostQueries.Add(eligibleBotId);
            if (!coordinator.TryQueryBotView(eligibleBotId, view => OnHostBotViewReady(coordinator, eligibleBotId, view)))
            {
                inFlightHostQueries.Remove(eligibleBotId);
                return false;
            }

            return true;
        }

        public string ExportBotStateJson()
        {
            if (!IsEnabled) return null;
            return botController.ExportBotStateJson(gameId);
        }

        public void Dispose()
        {
            disposed = true;
            inFlightHostQueries.Clear();
        }

        private void OnHostBotViewReady(DeterministicSimulationCoordinator coordinator, int botPlayerId, GameStateView view)
        {
            inFlightHostQueries.Remove(botPlayerId);
            if (disposed || view == null || coordinator == null || coordinator.IsStopped ||
                !botController.Coordinator.Seats.TryGetValue(botPlayerId, out var runtime))
            {
                return;
            }

            var observation = BotObservationBuilder.Build(view, botPlayerId);
            var profileSvc = (runtime.Policy as TacticalDecisionService)?.ValueProfile ?? fallbackValueProfile;
            ledgerService.SyncFromView(runtime.Ledger, view, profileSvc);
            if (runtime.Policy is TacticalDecisionService tacticalPolicy && tacticalPolicy.Options.EnableStrategicBonus)
            {
                strategicService.UpdateIfNeeded(runtime.StrategicContext, observation);
            }

            var candidates = candidateAdapter.EnumerateCandidates(
                observation,
                runtime.OperationIntent,
                allowOptionalInsertions: true,
                valueProfileService: profileSvc);
            if (candidates.Count == 0) return;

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

            var selected = chosenDecision == null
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
                selected = selectable.First(c => c.CandidateId == chosenDecision.SelectedCandidateId);
            }

            if (!BotCommandAdapter.PreVerifyCandidate(observation, selected, out _))
            {
                var preVerified = selectable.FirstOrDefault(c => BotCommandAdapter.PreVerifyCandidate(observation, c, out _));
                if (preVerified == null) return;
                selected = preVerified;
            }

            if (coordinator.TrySubmitBotCommand(selected.Command, out var submitResult))
            {
                runtime.SubmittedCommands++;
                if (submitResult?.Succeeded == true)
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
                }
                return;
            }

            runtime.RejectedCommands++;
            runtime.LastDiagnostic = submitResult?.Validation != null
                ? $"{submitResult.Validation.ErrorCode}:{submitResult.Validation.Reason}"
                : "host_submit_rejected";
            if (observation.OpenRequests.Count == 0)
            {
                runtime.TurnCandidateRejectCounts.TryGetValue(selected.CandidateId, out int prevRej);
                runtime.TurnCandidateRejectCounts[selected.CandidateId] = prevRej + 1;
            }
        }

        private int SelectEligibleBotPlayer(
            IReadOnlyList<OperationWindowState> windows,
            int currentPlayerId,
            Func<int, bool> extraCheck)
        {
            if (windows == null) return -1;
            int fallback = -1;
            for (var i = 0; i < windows.Count; i++)
            {
                var window = windows[i];
                if (window?.AvailablePlayerIds == null) continue;
                for (var j = 0; j < window.AvailablePlayerIds.Count; j++)
                {
                    var pid = window.AvailablePlayerIds[j];
                    if (!botPlayerIds.Contains(pid) || !extraCheck(pid)) continue;
                    if (pid == currentPlayerId) return pid;
                    if (fallback < 0) fallback = pid;
                }
            }
            return fallback;
        }

        private int SelectEligibleBotPlayer(
            IReadOnlyList<SimulationWindowPermissionDto> permissions,
            int currentPlayerId,
            WindowExecutionFrame windowExecution,
            DeterministicSimulationCoordinator coordinator)
        {
            int fallback = -1;
            for (var i = 0; i < permissions.Count; i++)
            {
                var perm = permissions[i];
                if (perm == null || !perm.IsOpen || !perm.IsPermitted || perm.AvailablePlayerIds == null) continue;
                var available = perm.AvailablePlayerIds;
                for (var j = 0; j < available.Count; j++)
                {
                    var pid = available[j];
                    if (!botPlayerIds.Contains(pid)) continue;
                    if (windowExecution != null && windowExecution.IsActive && windowExecution.OwnerPlayerId != pid) continue;
                    if (inFlightHostQueries.Contains(pid) || coordinator.HasPendingBotCommand(pid)) continue;
                    if (pid == currentPlayerId) return pid;
                    if (fallback < 0) fallback = pid;
                }
            }
            return fallback;
        }

        private void ConfigurePoliciesAndRestore(IReadOnlyList<PlayerSeat> botSeats, string savedBotStateJson)
        {
            var gameSeed = ComputeStableSeed(gameId);
            var autoSeats = botSeats
                .Where(s => string.Equals(s.BotProfile?.RouteStyleId ?? BotSeatProfileCatalog.DefaultRouteStyleId, "auto", StringComparison.Ordinal))
                .ToList();
            var autoRoutes = autoSeats.Count > 0
                ? BotDifficultyCatalog.AssignRoutesForBots(autoSeats.Count, gameSeed)
                : Array.Empty<BotRouteStrategyId>();

            var autoIndex = 0;
            var policies = new Dictionary<int, (IBotPolicy policy, int seed)>();
            foreach (var seat in botSeats)
            {
                var profile = seat.BotProfile ?? BotSeatProfileCatalog.CreateDefault();
                var diff = MapDifficulty(profile.DifficultyId);
                var rel = MapRelationStyle(profile.RelationStyleId);
                var route = string.Equals(profile.RouteStyleId, "auto", StringComparison.Ordinal)
                    ? autoRoutes[autoIndex++]
                    : MapRouteStrategy(profile.RouteStyleId);

                var bundle = BotDifficultyCatalog.CreateBundle(diff, rel, route);
                ApplyEffectOverrides(bundle.ValueProfile, profile.EffectValueOverrides);
                var policyId = $"room_bot.{profile.DifficultyId}.{profile.RouteStyleId}.{profile.RelationStyleId}";
                var policy = new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, policyId);
                var botSeed = ComputeStableSeed(gameId + ":" + seat.PlayerId);
                policies[seat.PlayerId] = (policy, botSeed);
                botController.Coordinator.RegisterBotSeat(seat.PlayerId, policy, botSeed, gameId);
            }

            if (string.IsNullOrEmpty(savedBotStateJson)) return;

            var temp = new BotMatchController(launchMode, mapQuery);
            if (!temp.RestoreFromBotStateJson(savedBotStateJson, mapQuery)) return;

            foreach (var seat in botSeats)
            {
                if (temp.Coordinator.Seats.TryGetValue(seat.PlayerId, out var restored) &&
                    botController.Coordinator.Seats.TryGetValue(seat.PlayerId, out var target))
                {
                    target.Ledger = restored.Ledger ?? target.Ledger;
                    target.StrategicContext = restored.StrategicContext ?? target.StrategicContext;
                    target.BotRandom = restored.BotRandom ?? target.BotRandom;
                }
            }
        }

        public static void ApplyEffectOverrides(ValueProfile profile, IDictionary<string, double> overrides)
        {
            if (profile == null || overrides == null || overrides.Count == 0) return;
            foreach (var pair in overrides)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || double.IsNaN(pair.Value) || double.IsInfinity(pair.Value)) continue;
                if (profile.EffectReferenceValues.TryGetValue(pair.Key, out var entry) && entry != null)
                {
                    entry.DefaultValue = pair.Value;
                    entry.MinValue = Math.Min(entry.MinValue, pair.Value);
                    entry.MaxValue = Math.Max(entry.MaxValue, pair.Value);
                }
                else
                {
                    profile.EffectReferenceValues[pair.Key] = new EffectReferenceEntry
                    {
                        EffectKey = pair.Key,
                        DefaultValue = pair.Value,
                        MinValue = pair.Value,
                        MaxValue = pair.Value
                    };
                }
            }
            ValueProfileFactory.ValidateProfile(profile);
        }

        private static BotDifficultyId MapDifficulty(string difficultyId)
        {
            switch (difficultyId)
            {
                case "easy": return BotDifficultyId.Easy;
                case "hard": return BotDifficultyId.Hard;
                default: return BotDifficultyId.Normal;
            }
        }

        private static BotRelationStyleId MapRelationStyle(string relationStyleId)
        {
            switch (relationStyleId)
            {
                case "neutral": return BotRelationStyleId.Neutral;
                case "vindictive": return BotRelationStyleId.Vindictive;
                default: return BotRelationStyleId.Balanced;
            }
        }

        private static BotRouteStrategyId MapRouteStrategy(string routeStyleId)
        {
            switch (routeStyleId)
            {
                case "camp": return BotRouteStrategyId.Camp;
                default: return BotRouteStrategyId.RedZone;
            }
        }

        private static int ComputeStableSeed(string key)
        {
            unchecked
            {
                uint hash = 2166136261;
                if (!string.IsNullOrEmpty(key))
                {
                    for (var i = 0; i < key.Length; i++)
                    {
                        hash ^= key[i];
                        hash *= 16777619;
                    }
                }
                return (int)(hash & 0x7FFFFFFF);
            }
        }
    }
}
