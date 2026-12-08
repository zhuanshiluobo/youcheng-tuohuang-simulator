using System;
using System.Collections.Generic;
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

            if (!botController.Coordinator.TryPrepareDecision(view, botPlayerId, out var prepared, out _))
            {
                return;
            }

            if (!BotCommandAdapter.PreVerifyCandidate(prepared.Observation, prepared.SelectedCandidate, out string preReason))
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
                return;
            }

            if (coordinator.TrySubmitBotCommand(prepared.MintedCommand, out var submitResult) &&
                submitResult?.Succeeded == true)
            {
                botController.Coordinator.RecordSubmissionOutcome(
                    botPlayerId,
                    prepared,
                    accepted: true);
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
            var autoRouteSeats = botSeats
                .Where(s => MapRouteStrategy((s.BotProfile ?? BotSeatProfileCatalog.CreateDefault()).RouteStyleId) == BotRouteStrategyId.Auto)
                .ToList();
            var assignedAutoRoutes = autoRouteSeats.Count >= 2
                ? BotDifficultyCatalog.AssignRoutesForBots(autoRouteSeats.Count, ComputeStableSeed(gameId + ":route_mix"))
                : null;
            var autoRouteByPlayer = new Dictionary<int, BotRouteStrategyId>();
            if (assignedAutoRoutes != null)
            {
                for (int i = 0; i < autoRouteSeats.Count && i < assignedAutoRoutes.Length; i++)
                {
                    autoRouteByPlayer[autoRouteSeats[i].PlayerId] = assignedAutoRoutes[i];
                }
            }

            foreach (var seat in botSeats)
            {
                var profile = seat.BotProfile ?? BotSeatProfileCatalog.CreateDefault();
                var diff = MapDifficulty(profile.DifficultyId);
                var rel = MapRelationStyle(profile.RelationStyleId);
                var configuredRoute = MapRouteStrategy(profile.RouteStyleId);
                var effectiveRoute = autoRouteByPlayer.TryGetValue(seat.PlayerId, out var mixedRoute)
                    ? mixedRoute
                    : configuredRoute;

                var bundle = BotDifficultyCatalog.CreateBundle(diff, rel, effectiveRoute);
                if (configuredRoute == BotRouteStrategyId.Auto && (diff == BotDifficultyId.Hard || diff == BotDifficultyId.Normal))
                {
                    bundle.ScoringOptions.EnableDynamicRouteStance = true;
                }
                ApplyEffectOverrides(bundle.ValueProfile, profile.EffectValueOverrides);
                var policyId = $"room_bot.{profile.DifficultyId}.{profile.RouteStyleId}.{profile.RelationStyleId}";
                var policy = new TacticalDecisionService(mapQuery, bundle.ValueProfile, bundle.ScoringOptions, policyId);
                var botSeed = ComputeStableSeed(gameId + ":" + seat.PlayerId);

                var seatConfig = new BotSeatConfiguration
                {
                    PlayerId = seat.PlayerId,
                    Difficulty = diff,
                    Style = rel,
                    RouteStrategy = effectiveRoute,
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
            if (commandSubmission?.UsesNetworkProjection == true && commandSubmission.PublishedState != null)
            {
                restoredRev = commandSubmission.PublishedState.StateRevision;
                if (commandSubmission.PublishedState.Events != null && commandSubmission.PublishedState.Events.Count > 0)
                {
                    maxEventSeq = commandSubmission.PublishedState.Events.Max(e => e?.Sequence ?? 0);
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
