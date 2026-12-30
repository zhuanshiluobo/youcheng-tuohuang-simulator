using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Execution;
using YC.AI.Persistence;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Maps;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Presentation
{
    public sealed class BotHostDecisionMetric
    {
        public string GameId;
        public int PlayerId;
        public int Round;
        public int ActionRound;
        public string Phase;
        public int Revision;
        public string Context;
        public string SelectedCandidateId;
        public string CommandKind;
        public string SourceId;
        public string TargetId;
        public string CommandId;
        public double PrepareMs;
        public double PreVerifyMs;
        public double SubmitMs;
        public double TotalMs;
        public bool Accepted;
        public BotDecisionTiming Timing;
    }

    /// <summary>
    /// 局内人机运行驱动器：负责将房间人机配置接入 YC.AI 决策策略，
    /// 并分别通过本地 GameSession 或联机 Host DeterministicSimulationCoordinator 推进出招。
    /// </summary>
    public sealed class GameplayBotDriver : IDisposable
    {
        public const float DefaultStepIntervalSeconds = 0.25f;
        public static Action<BotHostDecisionMetric> DecisionObserved;

        private readonly GameSession session;
        private readonly LaunchMode launchMode;
        private readonly IMapQueryService mapQuery;
        private readonly CommandSubmissionController commandSubmission;
        private readonly Action onLocalStepCommitted;
        private readonly BotMatchController botController;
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
            float stepIntervalSeconds = DefaultStepIntervalSeconds,
            EffectRegistry effectRegistry = null)
        {
            this.session = session;
            this.mapQuery = mapQuery ?? throw new ArgumentNullException(nameof(mapQuery));
            this.commandSubmission = commandSubmission;
            this.onLocalStepCommitted = onLocalStepCommitted;
            this.stepIntervalSeconds = Math.Max(0.01f, stepIntervalSeconds);
            launchMode = launchContext?.Mode ?? LaunchMode.Local;
            gameId = !string.IsNullOrEmpty(launchContext?.GameId)
                ? launchContext.GameId
                : (commandSubmission?.UsesNetworkProjection == true
                    ? commandSubmission.PublishedState?.GameId
                    : session?.State?.GameId) ?? string.Empty;

            botController = new BotMatchController(launchMode, mapQuery, publicDefinitions, textCatalog, effectRegistry);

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

            ConfigurePoliciesAndRestore(botSeats, launchContext?.RestoreData);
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
            if (disposed || view == null || coordinator == null || coordinator.IsStopped)
            {
                return;
            }

            double toMs = 1000.0 / Stopwatch.Frequency;
            long t0 = Stopwatch.GetTimestamp();
            if (!botController.Coordinator.TryPrepareDecision(view, botPlayerId, out var prepared, out _))
            {
                return;
            }
            long t1 = Stopwatch.GetTimestamp();

            bool preOk = BotCommandAdapter.PreVerifyCandidate(prepared.Observation, prepared.SelectedCandidate, out string preReason);
            long t2 = Stopwatch.GetTimestamp();
            if (!preOk)
            {
                bool isStale = preReason == "interaction_not_open" ||
                               preReason == "interaction_revision_stale" ||
                               preReason == "settlement_end_action_stale";
                botController.Coordinator.RecordSubmissionOutcome(
                    botPlayerId,
                    prepared,
                    accepted: false,
                    errorCode: isStale ? CommandErrorCode.StateRevisionMismatch : CommandErrorCode.InvalidTarget,
                    reason: preReason,
                    needsRefresh: isStale);
                EmitHostDecisionMetric(view, botPlayerId, prepared, (t1 - t0) * toMs, (t2 - t1) * toMs, 0d, (t2 - t0) * toMs, false);
                return;
            }

            bool submitted = coordinator.TrySubmitBotCommand(prepared.MintedCommand, out var submitResult) &&
                submitResult?.Succeeded == true;
            long t3 = Stopwatch.GetTimestamp();
            if (submitted)
            {
                botController.Coordinator.RecordSubmissionOutcome(
                    botPlayerId,
                    prepared,
                    accepted: true);
                EmitHostDecisionMetric(view, botPlayerId, prepared, (t1 - t0) * toMs, (t2 - t1) * toMs, (t3 - t2) * toMs, (t3 - t0) * toMs, true);
                return;
            }

            var errCode = submitResult?.Validation?.ErrorCode ?? CommandErrorCode.UnknownCommand;
            var errReason = submitResult?.Validation?.Reason ?? "host_submit_rejected";
            bool needsRefresh = errCode == CommandErrorCode.StateRevisionMismatch ||
                                string.Equals(errReason, "上一条人机命令尚未执行。", StringComparison.Ordinal);
            botController.Coordinator.RecordSubmissionOutcome(
                botPlayerId,
                prepared,
                accepted: false,
                errorCode: errCode,
                reason: errReason,
                needsRefresh: needsRefresh);
            EmitHostDecisionMetric(view, botPlayerId, prepared, (t1 - t0) * toMs, (t2 - t1) * toMs, (t3 - t2) * toMs, (t3 - t0) * toMs, false);
        }

        private static void EmitHostDecisionMetric(
            GameStateView view,
            int botPlayerId,
            BotPreparedDecision prepared,
            double prepareMs,
            double preVerifyMs,
            double submitMs,
            double totalMs,
            bool accepted)
        {
            var observer = DecisionObserved;
            if (observer == null || prepared == null) return;
            var obs = prepared.Observation;
            var sel = prepared.SelectedCandidate;
            string contextTag = obs?.OpenRequests != null && obs.OpenRequests.Count > 0
                ? "request:" + (!string.IsNullOrEmpty(obs.OpenRequests[0]?.Kind) ? obs.OpenRequests[0].Kind : obs.OpenRequests[0]?.PromptKey ?? "open")
                : "main_action";
            try
            {
                observer(new BotHostDecisionMetric
                {
                    GameId = obs?.GameId ?? view?.GameId,
                    PlayerId = botPlayerId,
                    Round = obs?.Round ?? view?.Round ?? 0,
                    ActionRound = obs?.ActionRound ?? view?.ActionRound ?? 0,
                    Phase = (obs?.Phase ?? view?.Phase ?? GamePhase.Setup).ToString(),
                    Revision = obs?.StateRevision ?? view?.StateRevision ?? -1,
                    Context = contextTag,
                    SelectedCandidateId = sel?.CandidateId,
                    CommandKind = sel?.CommandKind.ToString(),
                    SourceId = sel?.SourceId,
                    TargetId = sel?.TargetId,
                    CommandId = prepared.MintedCommand?.CommandId,
                    PrepareMs = prepareMs,
                    PreVerifyMs = preVerifyMs,
                    SubmitMs = submitMs,
                    TotalMs = totalMs,
                    Accepted = accepted,
                    Timing = prepared.Timing
                });
            }
            catch
            {
                // 诊断回调失败不影响人机正常落子。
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

        private void ConfigurePoliciesAndRestore(IReadOnlyList<PlayerSeat> botSeats, MatchSaveData restoreData)
        {
            foreach (var seat in botSeats)
            {
                var profile = seat.BotProfile ?? BotSeatProfileCatalog.CreateDefault();
                var diff = MapDifficulty(profile.DifficultyId);
                bool isHard = diff == BotDifficultyId.Hard;
                var configuredRoute = BotSeatProfileCatalog.RouteStyleSelectable
                    ? MapRouteStrategy(profile.RouteStyleId)
                    : BotRouteStrategyId.Auto;
                var effectiveRouteId = BotSeatProfileCatalog.RouteStyleSelectable
                    ? profile.RouteStyleId
                    : BotSeatProfileCatalog.DefaultRouteStyleId;
                var effectiveRelationId = BotSeatProfileCatalog.RelationStyleSelectable && isHard
                    ? (string.IsNullOrWhiteSpace(profile.RelationStyleId)
                        ? BotSeatProfileCatalog.DefaultRelationStyleId
                        : profile.RelationStyleId)
                    : BotSeatProfileCatalog.DefaultRelationStyleId;
                var policyId = $"room_bot.{profile.DifficultyId}.{effectiveRouteId}.{effectiveRelationId}";
                var hardPreset = isHard
                    ? BotDifficultyCatalog.MapHardPresetFromRoomStyle(effectiveRelationId)
                    : BotHardModelPresetId.Balanced;
                var policy = isHard
                    ? BotDifficultyCatalog.CreateHardPresetPolicy(
                        hardPreset,
                        configuredRoute,
                        mapQuery,
                        profile.EffectValueOverrides,
                        policyId)
                    : BotDifficultyCatalog.CreatePolicy(
                        diff,
                        BotRelationStyleId.Balanced,
                        configuredRoute,
                        mapQuery,
                        profile.EffectValueOverrides,
                        policyId);
                var botSeed = ComputeStableSeed(gameId + ":" + seat.PlayerId);

                var seatConfig = new BotSeatConfiguration
                {
                    PlayerId = seat.PlayerId,
                    Difficulty = diff,
                    Style = BotRelationStyleId.Balanced,
                    UseHardPreset = isHard,
                    HardPreset = hardPreset,
                    RouteStrategy = configuredRoute,
                    BotRngSeed = botSeed,
                    DisplayName = profile.DisplayName ?? string.Empty,
                    EffectValueOverrides = profile.EffectValueOverrides != null
                        ? new Dictionary<string, double>(profile.EffectValueOverrides, StringComparer.Ordinal)
                        : new Dictionary<string, double>(StringComparer.Ordinal)
                };
                botController.ConfigureBotSeat(seatConfig, mapQuery, gameId, policy);
            }

            string savedBotStateJson = restoreData?.BotStateJson;
            if (string.IsNullOrEmpty(savedBotStateJson))
            {
                if (restoreData != null)
                {
                    // 例如原客户端持存档转任新房主续局：存档不含 Host 私有 BotStateJson，置 Dirty 待首个投影视图冷启动重建战略上下文。
                    foreach (var seat in botSeats)
                    {
                        if (botController.Coordinator.Seats.TryGetValue(seat.PlayerId, out var runtime) &&
                            runtime?.StrategicContext != null)
                        {
                            runtime.StrategicContext.Dirty = true;
                            runtime.StrategicContext.LastUpdatedRevision = 0;
                        }
                    }
                }
                return;
            }

            int? restoredRev = null;
            int? maxEventSeq = null;
            if (commandSubmission?.UsesNetworkProjection == true && commandSubmission.PublishedView != null)
            {
                restoredRev = commandSubmission.PublishedView.StateRevision;
                if (commandSubmission.PublishedView.Events != null && commandSubmission.PublishedView.Events.Count > 0)
                {
                    maxEventSeq = commandSubmission.PublishedView.Events.Max(e => e?.Sequence ?? 0);
                }
            }
            else if (session?.RuleState != null && botSeats.Count > 0)
            {
                var sampleView = session.ProjectFor(GameStateViewer.Player(botSeats[0].PlayerId));
                if (sampleView != null)
                {
                    restoredRev = sampleView.StateRevision;
                    if (sampleView.Events != null && sampleView.Events.Count > 0)
                    {
                        maxEventSeq = sampleView.Events.Max(e => e?.Sequence ?? 0);
                    }
                }
            }

            var dto = BotPersistenceState.Deserialize(savedBotStateJson);
            if (dto?.Seats == null) return;
            var snapBySeat = new Dictionary<int, BotSeatSnapshotDto>();
            foreach (var snap in dto.Seats)
            {
                if (snap != null) snapBySeat[snap.PlayerId] = snap;
            }

            foreach (var seat in botSeats)
            {
                if (snapBySeat.TryGetValue(seat.PlayerId, out var restoredSnap) &&
                    botController.Coordinator.Seats.TryGetValue(seat.PlayerId, out var target))
                {
                    BotPersistenceState.RestoreSeatState(target, restoredSnap, restoredRev, maxEventSeq);
                }
            }
        }

        public static void ApplyEffectOverrides(ValueProfile profile, IDictionary<string, double> overrides)
        {
            BotDifficultyCatalog.ApplyEffectOverrides(profile, overrides);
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
                case "redzone": return BotRouteStrategyId.RedZone;
                default: return BotRouteStrategyId.Auto;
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
