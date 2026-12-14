using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using YC.Application.Sessions;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Multiplayer;
using YC.Infrastructure.Persistence;

namespace YC.Presentation
{
    public sealed class MatchSaveController : MonoBehaviour
    {
        public static MatchSaveController Instance { get; private set; }
        private MatchSaveStore store;
        private GameSession session;
        private GameLaunchContext context;
        private MatchSaveData preparedLocalSource;
        private string preparedLocalArchive, preparedLocalContinuation, preparedLocalContentHash;
        private long preparedLocalContentGeneration;
        private GameSessionBootstrapper.Result preparedLocalResult;
        private int generation, dirty, saved;
        private bool saving, manualSaving, leaving, allowQuit;
        private int autoSaveFailureCount;
        private float retryAt;
        private string lastFailure;
        private long observationSaveId;
        private MatchSavePerformanceOptions performance = default;
        private int tracedSaveOperations;
        private int peakAutomaticWindowSaves;
        private MatchSaveWeakObservation weakObservation;
        private long weakOnlyOperationId;
        private float traceUntil;
        private bool purgedWithCapabilities;

        // 热座窗口边界跟踪（对齐联机正式操作窗口与终局边界）。
        private HashSet<string> localOpenFormalWindows = new HashSet<string>(StringComparer.Ordinal);
        private bool localTerminalObserved;
        private bool localPendingAutoSave;

        // 联机自动保存点采用“最新替换单槽”，避免慢盘时积压写过时窗口。
        private SimulationWindowSavePoint pendingOnlineAutoSave;

        public bool AutomaticSavingEnabled => !performance.DisableAutomatic;
        public MatchSaveQueueStatistics PerformanceSaveStatistics => store == null ? default : store.ReadQueueStatistics();
        public int TracedSaveOperations => tracedSaveOperations;
        public int PendingAutomaticWindowSaves => pendingOnlineAutoSave != null ? 1 : 0;
        public int PeakAutomaticWindowSaves => peakAutomaticWindowSaves;
        public bool SavePerformanceDiagnosticsRequested => performance.Trace;
        public MatchSaveWeakSnapshot ReadSaveWeakObservation()
        {
            var queue = PerformanceSaveStatistics;
            return weakObservation == null ? MatchSaveWeakSnapshot.Disabled(performance.Weak, performance.DisableAutomatic, queue) : weakObservation.ReadSnapshot(queue);
        }

        private SimulationPublishedSnapshot completedOnlineSnapshot;
        private MatchSaveData completedOnlineHeader;
        private int completedOnlineSaveGeneration = -1;
        private MirrorCommandTransport saveTransport;
        private Action<SimulationCommandAppliedDto> networkApplied;
        private Action<SimulationWindowSavePoint> networkWindowSaved;
        private int hostMutationVersion, savedHostMutationVersion;
        private Action<DeterministicSimulationCoordinator> networkRecovered;
        private MatchCommandReplayRecorder replayRecorder;
        private Action<YC.Domain.Commands.GameCommand, int, int> localCommandCommitted;
        private CancellationTokenSource saveLifetime = new CancellationTokenSource();

        public bool CanSave
        {
            get
            {
                if (session == null || context == null) return false;
                if (context.Mode == LaunchMode.Local) return true;
                if (context.Mode != LaunchMode.Host && context.Mode != LaunchMode.Client) return false;
                if (context.IsCompletedSessionDetached) return completedOnlineSnapshot != null;
                var transport = MirrorCommandTransport.Instance;
                var coordinator = transport?.SimulationCoordinator;
                return transport != null && transport.IsInitialLoadingStateInstalled &&
                    coordinator != null && coordinator.TryReadPublishedSnapshot(out var snapshot) && snapshot.CanCreateOnlineSave;
            }
        }

        public bool HasUnconfirmedOnlineProgress
        {
            get
            {
                if (context == null || (context.Mode != LaunchMode.Host && context.Mode != LaunchMode.Client) ||
                    context.IsCompletedSessionDetached) return false;
                var coordinator = MirrorCommandTransport.Instance?.SimulationCoordinator;
                return coordinator != null && coordinator.TryReadPublishedSnapshot(out var snapshot) &&
                    snapshot.CanCreateOnlineSave && snapshot.LastAppliedSequence > snapshot.OnlineSaveConfirmedSequence;
            }
        }

        public string CurrentGameId => context?.Mode == LaunchMode.Local ? session?.State.GameId : context?.GameId;
        public string LastFailure => lastFailure;
        public bool HasSaves
        {
            get
            {
                TryPurgeOutdatedSaves();
                return store.HasSaves();
            }
        }
        public Func<string> BotStateProvider { get; set; }

        public static MatchSaveController Ensure()
        {
            if (Instance != null) return Instance;
            return new GameObject(nameof(MatchSaveController)).AddComponent<MatchSaveController>();
        }

        private void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            var saveRoot = Path.Combine(UnityEngine.Application.persistentDataPath, "MatchSaves");
#if YC_EOS_ACCEPTANCE
            if (YC.PlayerJourney.EosAcceptanceRun.Root != null)
                saveRoot = Path.Combine(YC.PlayerJourney.EosAcceptanceRun.Root, "saves");
#endif
#if UNITY_EDITOR || DEVELOPMENT_BUILD || YC_CROSSPLAY_FIXTURE
            var arguments = Environment.GetCommandLineArgs();
            saveRoot = PerformanceSavePath.Select(saveRoot, arguments);
            performance = MatchSavePerformanceOptions.Parse(arguments, saveRoot, UnityEngine.Application.dataPath);
            if ((performance.Trace || performance.Weak && !performance.DisableAutomatic) && !NetworkExecutionObservation.Enabled)
                throw new InvalidOperationException("保存诊断需要同时启用 --yc-network-observation 与 --yc-network-observation-output=<绝对JSONL路径>。");
#endif
            Instance = this; DontDestroyOnLoad(gameObject);
            store = new MatchSaveStore(saveRoot, performance.Performance);
            if (performance.Weak && !performance.DisableAutomatic) weakObservation = new MatchSaveWeakObservation();
            if (performance.Trace) traceUntil = Time.unscaledTime + 300f;
            UnityEngine.Application.wantsToQuit += WantsToQuit;
        }

        private void OnDestroy()
        {
            if (Instance != this) return;
            ClearPreparedLocalRestore(); Unbind(); saveLifetime.Dispose(); UnityEngine.Application.wantsToQuit -= WantsToQuit; Instance = null;
        }

        private void TryPurgeOutdatedSaves()
        {
            if (store == null || purgedWithCapabilities) return;
            var capabilities = OnlineRoomServiceProvider.ContentCapabilities;
            if (capabilities != null)
            {
                store.PurgeOutdatedSaves(config =>
                {
                    if (config == null || !capabilities.TryValidate(config, out _)) return null;
                    return capabilities.GetContentPackHash(config);
                });
                purgedWithCapabilities = true;
            }
            else
            {
                store.PurgeOutdatedSaves(null);
            }
        }

        public async Task<List<MatchSaveSlot>> ListSlotsAsync()
        {
            await PurgeWithCapabilitiesAsync();
            return await store.ListAsync();
        }

        public async Task<List<MatchSaveSlot>> ListSlotPreviewsAsync()
        {
            await PurgeWithCapabilitiesAsync();
            return await store.ListPreviewsAsync();
        }

        private Task PurgeWithCapabilitiesAsync()
        {
            if (store == null || purgedWithCapabilities) return Task.CompletedTask;
            var capabilities = OnlineRoomServiceProvider.ContentCapabilities;
            if (capabilities != null)
            {
                purgedWithCapabilities = true;
                return store.PurgeOutdatedSavesAsync(config =>
                {
                    if (config == null || !capabilities.TryValidate(config, out _)) return null;
                    return capabilities.GetContentPackHash(config);
                });
            }
            return store.PurgeOutdatedSavesAsync(null);
        }

        public Task Delete(int slot) => store.DeleteAsync(slot);
        public Task DeleteByIdAsync(string saveId) => store.DeleteByIdAsync(saveId);
        public MatchSaveData Read(int slot) => ReadCore(slot, null);
        public MatchSaveData ReadWithValidation(int slot, MatchSaveData.ValidationScope validation)
        {
            if (validation == null) throw new ArgumentNullException(nameof(validation));
            return ReadCore(slot, validation);
        }

        public Task<MatchSaveData> ReadForMenuLoadAsync(int slot, MatchSaveData.ValidationScope validation)
        {
            if (validation == null) throw new ArgumentNullException(nameof(validation));
            return ReadForMenuLoadInternalAsync(() => store.ReadForResume(slot, validation, out _), validation);
        }

        public Task<MatchSaveData> ReadForMenuLoadByIdAsync(string saveId, MatchSaveData.ValidationScope validation)
        {
            if (validation == null) throw new ArgumentNullException(nameof(validation));
            return ReadForMenuLoadInternalAsync(() => store.ReadForResumeById(saveId, validation, out _), validation);
        }

        private async Task<MatchSaveData> ReadForMenuLoadInternalAsync(Func<MatchSaveData> reader, MatchSaveData.ValidationScope validation)
        {
            ClearPreparedLocalRestore();
            var data = await Task.Run(reader);
            if (data.Mode == LaunchMode.Local)
            {
                var prepared = GameSessionBootstrapper.RestoreWithValidation(null, data, validation);
                preparedLocalSource = data; preparedLocalArchive = data.ArchiveJson;
                preparedLocalContinuation = data.ContinuationJson;
                preparedLocalContentHash = ExternalContentRuntime.Pack.ContentHash;
                preparedLocalContentGeneration = ExternalContentRuntime.ContentGeneration;
                preparedLocalResult = prepared;
            }
            else
            {
                if (data.LocalTestNetwork != LocalMirrorTestMode.IsEnabled)
                    throw new InvalidOperationException("此存档的联机后端与当前模式不一致。");
                var options = ResumeRoomOptions.FromSaveWithValidation(data, validation);
                var content = OnlineRoomServiceProvider.ContentCapabilities;
                if (content == null || !content.TryValidate(options.Configuration, out _) ||
                    content.GetContentPackHash(options.Configuration) != data.ContentHash)
                    throw new InvalidOperationException("存档的内容版本或扩展配置与本机不一致。");
            }
            return data;
        }

        private MatchSaveData ReadCore(int slot, MatchSaveData.ValidationScope validation)
        {
            ClearPreparedLocalRestore();
            var data = store.ReadForResume(slot, validation, out _);
            var prepared = validation == null ? GameSessionBootstrapper.Restore(null, data) : GameSessionBootstrapper.RestoreWithValidation(null, data, validation);
            if (data.Mode == LaunchMode.Local)
            {
                preparedLocalSource = data; preparedLocalArchive = data.ArchiveJson;
                preparedLocalContinuation = data.ContinuationJson;
                preparedLocalContentHash = ExternalContentRuntime.Pack.ContentHash;
                preparedLocalContentGeneration = ExternalContentRuntime.ContentGeneration;
                preparedLocalResult = prepared;
            }
            return data;
        }

        internal GameSessionBootstrapper.Result TakePreparedLocalRestore(MatchSaveData data, string installedContentHash)
        {
            var result = preparedLocalResult;
            bool matches = result != null && ReferenceEquals(data, preparedLocalSource) && data.Mode == LaunchMode.Local &&
                ReferenceEquals(data.ArchiveJson, preparedLocalArchive) && ReferenceEquals(data.ContinuationJson, preparedLocalContinuation) &&
                data.LocalPlayerId == result.LocalPlayerId && preparedLocalContentHash == installedContentHash &&
                preparedLocalContentGeneration == ExternalContentRuntime.ContentGeneration;
            ClearPreparedLocalRestore();
            if (!matches) return null;
            data.Validate();
            return result;
        }

        internal void ClearPreparedLocalRestore()
        {
            preparedLocalSource = null; preparedLocalArchive = null; preparedLocalContinuation = null;
            preparedLocalContentHash = null; preparedLocalContentGeneration = 0; preparedLocalResult = null;
        }

        public void Bind(GameSession value, GameLaunchContext launch)
        {
            ClearPreparedLocalRestore();
            Unbind();
            if (value == null || launch == null) return;
            if (launch.Mode != LaunchMode.Local && launch.Mode != LaunchMode.Host && launch.Mode != LaunchMode.Client) return;
            TryPurgeOutdatedSaves();
            session = value; context = launch;
            if (NetworkExecutionObservation.Enabled) session.ExecutionTimings.Enabled = true;
            string currentGameId = launch.Mode == LaunchMode.Local ? session.State.GameId : launch.GameId;
            replayRecorder = new MatchCommandReplayRecorder();
            if (!string.IsNullOrEmpty(launch.RestoreData?.ReplayCommandsJson))
            {
                try { replayRecorder.SeedFromJson(launch.RestoreData.ReplayCommandsJson, currentGameId); }
                catch (Exception) { replayRecorder.Reset(currentGameId); }
            }
            else
            {
                replayRecorder.Reset(currentGameId);
            }

            if (launch.Mode == LaunchMode.Local)
            {
                localOpenFormalWindows = ReadOpenFormalWindowIds(session.State);
                localTerminalObserved = SimulationWindowSavePoint.IsSaveTerminal(session.State);
                localPendingAutoSave = launch.RestoreData == null;
                session.StateCommitted += OnLocalStateCommitted;
                localCommandCommitted = (command, round, revision) =>
                    replayRecorder?.Record(command, ResolveReplayActor(launch, command), round, revision);
                session.CommandCommitted += localCommandCommitted;
            }
            else
            {
                saveTransport = MirrorCommandTransport.Instance;
                if (saveTransport == null) throw new InvalidOperationException("联机保存缺少当前运输绑定。");
                int epoch = generation;
                bool Current() => epoch == generation && context == launch && session == value &&
                    ReferenceEquals(MirrorCommandTransport.Instance, saveTransport);
                networkApplied = applied =>
                {
                    if (Current() && applied.GameId == launch.GameId && applied.RuleResult?.Succeeded == true)
                    {
                        hostMutationVersion++;
                        ClearCompletedOnlineSave();
                        var appliedCmd = applied.Command?.ToCommand();
                        int round = session?.State?.Round ?? 0;
                        int rev = session?.State?.EffectRuntime?.StateRevision ?? 0;
                        replayRecorder?.Record(applied.Command, ResolveReplayActor(launch, appliedCmd), round, rev);
                    }
                };
                networkRecovered = coordinator =>
                {
                    if (Current() && coordinator.SessionOptions.GameId == launch.GameId)
                    {
                        hostMutationVersion++;
                        ClearCompletedOnlineSave();
                        if (pendingOnlineAutoSave != null)
                        {
                            autoSaveFailureCount = 0;
                            retryAt = 0f;
                        }
                    }
                };
                networkWindowSaved = point =>
                {
                    if (AutomaticSavingEnabled && !leaving && Current() &&
                        point != null && point.GameId == launch.GameId && point.LocalPlayerId == launch.LocalPlayerId)
                    {
                        pendingOnlineAutoSave = point;
                        autoSaveFailureCount = 0;
                        retryAt = 0f;
                        if (performance.Performance) peakAutomaticWindowSaves = Math.Max(peakAutomaticWindowSaves, 1);
                    }
                };
                saveTransport.SimulationCommandApplied += networkApplied;
                saveTransport.AutomaticSavePointConfirmed += networkWindowSaved;
                saveTransport.SimulationRecoveryCompleted += networkRecovered;
            }
            store.BeginMatch(currentGameId, launch.RestoreData == null);
            weakObservation?.Bind(currentGameId);
            dirty = launch.Mode == LaunchMode.Local && launch.RestoreData == null ? 1 : 0;
            saved = 0;
        }

        private static HashSet<string> ReadOpenFormalWindowIds(GameState state)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            if (state?.EffectRuntime == null) return result;
            foreach (var window in OperationWindowService.ReadOpenWindows(state))
            {
                if (SimulationWindowSavePoint.IsFormalSaveWindow(window))
                    result.Add(window.OperationWindowId);
            }
            return result;
        }

        private void OnLocalStateCommitted()
        {
            dirty++;
            ClearCompletedOnlineSave();
            if (session?.State?.EffectRuntime == null || session.State.EffectRuntime.MainNodes.Count == 0)
            {
                localPendingAutoSave = true;
                autoSaveFailureCount = 0;
                retryAt = 0f;
                return;
            }

            var currentOpen = ReadOpenFormalWindowIds(session.State);
            bool terminalNow = !localTerminalObserved && SimulationWindowSavePoint.IsSaveTerminal(session.State);
            bool windowClosed = localOpenFormalWindows.Any(id => !currentOpen.Contains(id));
            localOpenFormalWindows = currentOpen;
            if (terminalNow) localTerminalObserved = true;
            if (windowClosed || terminalNow)
            {
                localPendingAutoSave = true;
                autoSaveFailureCount = 0;
                retryAt = 0f;
            }
        }

        private void ClearCompletedOnlineSave()
        {
            completedOnlineSnapshot = null; completedOnlineHeader = null; completedOnlineSaveGeneration = -1;
        }

        public void Unbind()
        {
            weakObservation?.CloseGame(CurrentGameId);
            saveLifetime.Cancel(); saveLifetime.Dispose(); saveLifetime = new CancellationTokenSource();
            if (session != null && context?.Mode == LaunchMode.Local)
            {
                session.StateCommitted -= OnLocalStateCommitted;
                if (localCommandCommitted != null) session.CommandCommitted -= localCommandCommitted;
                session.CommandsSuspended = false;
            }
            localCommandCommitted = null;
            replayRecorder = null;
            if (!ReferenceEquals(saveTransport, null))
            {
                saveTransport.SimulationCommandApplied -= networkApplied;
                saveTransport.AutomaticSavePointConfirmed -= networkWindowSaved;
                saveTransport.SimulationRecoveryCompleted -= networkRecovered;
            }
            saveTransport = null; networkApplied = null; networkRecovered = null; networkWindowSaved = null;
            pendingOnlineAutoSave = null;
            localOpenFormalWindows.Clear();
            localTerminalObserved = false;
            localPendingAutoSave = false;
            hostMutationVersion = savedHostMutationVersion = 0;
            generation++; session = null; context = null; dirty = saved = 0;
            saving = manualSaving = leaving = false;
            autoSaveFailureCount = 0;
            ClearCompletedOnlineSave(); lastFailure = null; retryAt = 0f; allowQuit = false; observationSaveId = 0;
        }

        internal bool TryRetainCompletedHostSave(GameLaunchContext launch, out string reason)
        {
            reason = null;
            try
            {
                if (!CanSave || context != launch || (context.Mode != LaunchMode.Host && context.Mode != LaunchMode.Client) ||
                    context.IsCompletedSessionDetached)
                    throw new InvalidOperationException("当前对局没有可保留的联机终局确认存档。");
                var snapshot = ReadOnlineSaveSnapshot();
                if (!snapshot.IsCurrentBoundaryConfirmed) throw new InvalidOperationException("终局窗口尚未由规定副本完整确认。");
                if (!snapshot.FinalScoringResolved || snapshot.Phase != GamePhase.FinalScoring && snapshot.Phase != GamePhase.GameOver)
                    throw new InvalidOperationException("终局状态尚未形成同局一致的正式确认检查点。");
                completedOnlineSnapshot = snapshot;
                completedOnlineHeader = CreateOnlineSaveHeader();
                completedOnlineSaveGeneration = generation;
                return true;
            }
            catch (Exception error)
            {
                ClearCompletedOnlineSave();
                reason = lastFailure = error.Message;
                return false;
            }
        }

        private SimulationPublishedSnapshot ReadOnlineSaveSnapshot()
        {
            var coordinator = MirrorCommandTransport.Instance?.SimulationCoordinator;
            if (coordinator == null || !coordinator.TryReadPublishedSnapshot(out var snapshot) ||
                snapshot.GameId != context.GameId || snapshot.LocalPlayerId != context.LocalPlayerId || !snapshot.CanCreateOnlineSave)
                throw new InvalidOperationException("联机正式确认保存点尚未就绪。");
            return snapshot;
        }

        private SimulationPublishedSnapshot ReadRetainedOnlineSnapshot()
        {
            var snapshot = completedOnlineSnapshot;
            if (snapshot == null || completedOnlineHeader == null || completedOnlineSaveGeneration != generation ||
                (context.Mode != LaunchMode.Host && context.Mode != LaunchMode.Client) ||
                snapshot.GameId != context.GameId || snapshot.LocalPlayerId != context.LocalPlayerId ||
                !snapshot.FinalScoringResolved || !snapshot.CanCreateOnlineSave ||
                snapshot.Phase != GamePhase.FinalScoring && snapshot.Phase != GamePhase.GameOver)
                throw new InvalidOperationException("终局确认存档已失效，不能跳过保存退出。");
            return snapshot;
        }

        private async void LateUpdate()
        {
            if (!AutomaticSavingEnabled || saving || leaving || Time.unscaledTime < retryAt) return;
            if (session == null || context == null) return;
            bool isOnline = context.Mode == LaunchMode.Host || context.Mode == LaunchMode.Client;
            if (isOnline)
            {
                if (pendingOnlineAutoSave == null) return;
            }
            else
            {
                if (!CanSave || (!localPendingAutoSave && dirty == saved)) return;
            }
            int epoch = generation;
            var attemptedOnlinePoint = isOnline ? pendingOnlineAutoSave : null;
            bool ok = isOnline ? await SaveAutomaticWindow() : await SaveCore(-1, true);
            if (!ok && epoch == generation)
            {
                if (isOnline && !ReferenceEquals(pendingOnlineAutoSave, attemptedOnlinePoint))
                {
                    // 写盘期间已有更新的全员确认保存点替换进来，立即下一帧尝试新点，不沿用旧点退避。
                    autoSaveFailureCount = 0;
                    retryAt = 0f;
                    return;
                }
                autoSaveFailureCount++;
                if (autoSaveFailureCount == 1) retryAt = Time.unscaledTime + 2f;
                else if (autoSaveFailureCount == 2) retryAt = Time.unscaledTime + 6f;
                else if (autoSaveFailureCount == 3) retryAt = Time.unscaledTime + 15f;
                else if (autoSaveFailureCount == 4) retryAt = Time.unscaledTime + 30f;
                else
                {
                    // 达到有限退避上限，等待下一次新边界产生再恢复自动保存。
                    Debug.LogWarning($"[MatchSave] 自动保存连续失败 {autoSaveFailureCount} 次，暂放弃当前保存点（原因：{lastFailure}），等待下一次窗口边界恢复。");
                    if (isOnline)
                    {
                        if (ReferenceEquals(pendingOnlineAutoSave, attemptedOnlinePoint))
                            pendingOnlineAutoSave = null;
                    }
                    else
                    {
                        localPendingAutoSave = false;
                        saved = dirty;
                    }
                }
            }
        }

        private async Task<bool> SaveAutomaticWindow()
        {
            var point = pendingOnlineAutoSave;
            if (!AutomaticSavingEnabled || saving || point == null) return false;
            int epoch = generation; saving = true;
            bool wantsWeakCandidate = weakObservation?.NeedsCandidate == true;
            var identity = CanTraceSave() || wantsWeakCandidate ? SaveObservationContext() : default;
            identity.GameId = point.GameId; identity.Sequence = point.GlobalSequence; identity.SimulationEpoch = point.SimulationEpoch; identity.Revision = -1;
            var observation = CanTraceSave() ? NetworkExecutionObservation.Begin("save.total", identity) : default;
            observationSaveId = identity.OperationId = observation.Id != 0 ? observation.Id : wantsWeakCandidate ? --weakOnlyOperationId : 0;
            observation.Context = identity;
            var weak = wantsWeakCandidate && weakObservation.BeginCandidate(identity.OperationId, point.GameId, LaunchMode.Host) ? weakObservation : null;
            long weakId = weak?.CandidateId ?? 0;
            var trace = CreateSaveTraceWithWeak(identity, weak);
            IMatchSaveTrace operationTrace = trace ?? (IMatchSaveTrace)weak;
            MatchSaveTraceScope.Point(trace, "save.kind.host.automatic");
            bool weakSuccess = false, weakCancelled = false;
            try
            {
                var header = CreateOnlineSaveHeader();
                await store.SavePreparedWithValidationAsync(
                    validation => MatchSaveData.CreateFromWindowSavePointAsync(header, point, validation),
                    point.GameId, point.ContentHash, -1, saveLifetime.Token, operationTrace, weak);
                if (epoch != generation) return false;
                // 仅当写盘期间没有更新的确认点替换进来时才清零挂起项。
                if (ReferenceEquals(pendingOnlineAutoSave, point)) pendingOnlineAutoSave = null;
                autoSaveFailureCount = 0;
                lastFailure = null;
                weakSuccess = true;
                MatchSaveTraceScope.Point(trace, "save.complete"); return true;
            }
            catch (Exception error)
            {
                weakCancelled = error is OperationCanceledException;
                MatchSaveTraceScope.Point(trace, error is OperationCanceledException ? "save.cancel" : "save.fail");
                if (epoch == generation) lastFailure = error.Message;
                if (!weakCancelled)
                    Debug.LogWarning($"[MatchSave] 联机自动保存失败（Round={point.Round}, Seq={point.GlobalSequence}, Mode={context?.Mode}）：{error.GetType().Name}: {error.Message}");
                return false;
            }
            finally
            {
                if (epoch == generation) { saving = false; observationSaveId = 0; }
                weak?.ControllerFinished(weakId, weakSuccess, weakCancelled, PerformanceSaveStatistics);
                if (trace != null) observation.Context.Revision = trace.SourceRevision;
                else if (weak != null) observation.Context.Revision = weak.CandidateRevision;
                observation.Dispose();
            }
        }

        public MatchSaveData Capture()
        {
            if (!CanSave) throw new InvalidOperationException("当前对局无法保存。");
            if (context.Mode != LaunchMode.Local)
                throw new InvalidOperationException("联机存档必须通过异步保存入口从固定确认点生成。");
            return CaptureLiveSession();
        }

        private MatchSaveData CaptureLiveSession(GameSessionRecoveryExport frozen = null)
        {
            using var captureObservation = NetworkExecutionObservation.Begin("save.capture", SaveObservationContext(), true, session.ExecutionTimings);
            var export = frozen ?? session.CaptureStableSavePoint();
            var source = export.Archive.Snapshot.State;
            string archive = HostRecoveryService.SerializeArchive(export.Archive);
            string continuation = SimulationConfirmedRecoveryInstaller.SerializeContinuation(export.Continuation);
            var data = new MatchSaveData { SavedUtcTicks = DateTime.UtcNow.Ticks, Mode = context.Mode,
                LocalPlayerId = context.LocalPlayerId, LocalTestNetwork = LocalMirrorTestMode.IsEnabled,
                MapId = source.MapId, GameId = source.GameId, Round = source.Round,
                ContentHash = source.ContentPackHash, Preview = MatchSaveData.CreatePreviewFromState(source),
                ArchiveJson = archive, ContinuationJson = continuation,
                SimulationBaselineJson = null, SimulationCheckpointJson = null,
                ReplayCommandsJson = replayRecorder?.Serialize(), BotStateJson = BotStateProvider?.Invoke() };
            foreach (var player in source.Players)
            {
                var seat = context.Players.Find(s => s.PlayerId == player.PlayerId);
                data.Seats.Add(new MatchSaveSeat { PlayerId = player.PlayerId, Color = player.Color,
                    PlayerName = seat?.PlayerName ?? player.Name, SteamId = seat?.SteamId ?? 0, OperatorId = seat?.OperatorId,
                    IsBot = seat?.IsBot == true, BotProfile = seat?.BotProfile?.Clone() });
            }
            data.HostSteamId = data.Seats.Find(s => s.PlayerId == data.LocalPlayerId)?.SteamId ?? 0;
            data.Validate(); return data;
        }

        private MatchSaveData CreateOnlineSaveHeader()
        {
            var seats = CopySaveSeats();
            return new MatchSaveData { Mode = LaunchMode.Host, GameId = context.GameId,
                LocalPlayerId = context.LocalPlayerId, LocalTestNetwork = LocalMirrorTestMode.IsEnabled,
                HostSteamId = seats.Find(value => value.PlayerId == context.LocalPlayerId)?.SteamId ?? 0,
                Seats = seats, SavedUtcTicks = DateTime.UtcNow.Ticks,
                ReplayCommandsJson = replayRecorder?.Serialize(), BotStateJson = BotStateProvider?.Invoke() };
        }

        private MatchSaveData CreateLocalSaveHeader(GameSessionRecoveryExport capture)
        {
            var source = capture.Archive.Snapshot.State;
            var header = new MatchSaveData { SavedUtcTicks = DateTime.UtcNow.Ticks, Mode = LaunchMode.Local,
                GameId = source.GameId, ContentHash = source.ContentPackHash, LocalPlayerId = context.LocalPlayerId,
                LocalTestNetwork = LocalMirrorTestMode.IsEnabled };
            foreach (var player in source.Players)
            {
                var seat = context.Players.Find(s => s.PlayerId == player.PlayerId);
                header.Seats.Add(new MatchSaveSeat { PlayerId = player.PlayerId, Color = player.Color,
                    PlayerName = seat?.PlayerName ?? player.Name, SteamId = seat?.SteamId ?? 0, OperatorId = seat?.OperatorId,
                    IsBot = seat?.IsBot == true, BotProfile = seat?.BotProfile?.Clone() });
            }
            header.HostSteamId = header.Seats.Find(s => s.PlayerId == header.LocalPlayerId)?.SteamId ?? 0;
            header.ReplayCommandsJson = replayRecorder?.Serialize();
            header.BotStateJson = BotStateProvider?.Invoke();
            return header;
        }

        private List<MatchSaveSeat> CopySaveSeats()
        {
            var seats = new List<MatchSaveSeat>();
            foreach (var seat in context.Players)
                seats.Add(new MatchSaveSeat { PlayerId = seat.PlayerId, Color = seat.Color,
                    PlayerName = seat.PlayerName, SteamId = seat.SteamId, OperatorId = seat.OperatorId,
                    IsBot = seat.IsBot, BotProfile = seat.BotProfile?.Clone() });
            return seats;
        }

        private static string ResolveReplayActor(GameLaunchContext launch, YC.Domain.Commands.GameCommand command)
        {
            if (command != null && launch?.Players != null &&
                launch.Players.Exists(seat => seat != null && seat.IsBot && seat.PlayerId == command.PlayerId))
                return "bot";
            return MatchCommandReplayRecorder.InferActor(command);
        }

        public Task<bool> SaveNewManualAsync() => SaveManualCoreAsync(null);
        public Task<bool> SaveManualByIdAsync(string targetSaveId) => SaveManualCoreAsync(targetSaveId);
        public Task<bool> Save(int slot = -1) => SaveCore(slot, false);

        private Task<bool> SaveManualCoreAsync(string targetSaveId)
            => SaveDispatchAsync(slot: -1, automatic: false, useExplicitManualTarget: true, targetSaveId: targetSaveId);

        private Task<bool> SaveCore(int slot, bool automatic)
            => SaveDispatchAsync(slot: slot, automatic: automatic, useExplicitManualTarget: false, targetSaveId: null);

        private async Task<bool> SaveDispatchAsync(int slot, bool automatic, bool useExplicitManualTarget, string targetSaveId)
        {
            if (automatic && !AutomaticSavingEnabled) return false;
            if (automatic ? saving : manualSaving) { lastFailure = "正在写入存档，请稍候。"; return false; }

            var epoch = generation; int version = dirty, hostVersion = hostMutationVersion;
            if (automatic) saving = true; else manualSaving = true;
            var observationContext = SaveObservationContext(slot);
            var saveObservation = NetworkExecutionObservation.Begin("save.total", observationContext);
            observationSaveId = observationContext.OperationId = saveObservation.Id;
            saveObservation.Context = observationContext;
            var weak = automatic && weakObservation != null && weakObservation.BeginCandidate(observationContext.OperationId, observationContext.GameId, context.Mode) ? weakObservation : null;
            long weakId = weak?.CandidateId ?? 0;
            var trace = CreateSaveTraceWithWeak(observationContext, weak);
            IMatchSaveTrace operationTrace = trace ?? (IMatchSaveTrace)weak;
            bool weakSuccess = false, weakCancelled = false;
            MatchSaveTraceScope.Point(trace, automatic ? "save.kind.local.automatic" : "save.kind.manual");
            try
            {
                Task write;
                if (context?.Mode == LaunchMode.Host || context?.Mode == LaunchMode.Client)
                {
                    var snapshot = context.IsCompletedSessionDetached ? ReadRetainedOnlineSnapshot() : ReadOnlineSaveSnapshot();
                    var header = context.IsCompletedSessionDetached ? GameStateCloneService.DeepClone(completedOnlineHeader) : CreateOnlineSaveHeader();
                    header.SavedUtcTicks = DateTime.UtcNow.Ticks;
                    using (NetworkExecutionObservation.Begin("save.enqueue_sync", observationContext))
                    {
                        write = useExplicitManualTarget
                            ? store.SavePreparedManualAsync(
                                validation => MatchSaveData.CreateFromOnlineSnapshotAsync(header, snapshot, validation),
                                snapshot.GameId, snapshot.ContentHash, targetSaveId, saveLifetime.Token, operationTrace, weak)
                            : store.SavePreparedWithValidationAsync(
                                validation => MatchSaveData.CreateFromOnlineSnapshotAsync(header, snapshot, validation),
                                snapshot.GameId, snapshot.ContentHash, slot, saveLifetime.Token, operationTrace, weak);
                    }
                }
                else
                {
                    GameSessionRecoveryExport export;
                    MatchSaveTraceScope.Point(trace, "save.capture.begin");
                    try
                    {
                        using (NetworkExecutionObservation.Begin("save.capture", observationContext, true, session.ExecutionTimings))
                            export = await session.CaptureStableSavePointAsync(saveLifetime.Token);
                    }
                    finally { MatchSaveTraceScope.Point(trace, "save.capture.end"); }
                    if (epoch != generation) return false;
                    MatchSaveTraceScope.Source(operationTrace, export.Archive.Snapshot.State.EffectRuntime?.StateRevision ?? 0);
                    var header = CreateLocalSaveHeader(export);
                    using (NetworkExecutionObservation.Begin("save.enqueue_sync", observationContext))
                    {
                        write = useExplicitManualTarget
                            ? store.SavePreparedManualAsync(
                                validation => MatchSaveData.CreateFromLocalCaptureAsync(header, export, validation),
                                header.GameId, header.ContentHash, targetSaveId, saveLifetime.Token, operationTrace, weak)
                            : store.SavePreparedWithValidationAsync(
                                validation => MatchSaveData.CreateFromLocalCaptureAsync(header, export, validation),
                                header.GameId, header.ContentHash, slot, saveLifetime.Token, operationTrace, weak);
                    }
                }
                NetworkExecutionObservation.ObserveCompletion(write, observationContext);
                using (NetworkExecutionObservation.Begin("save.await_resume", observationContext)) await write;
                if (epoch != generation) return false;
                if (automatic)
                {
                    saved = version;
                    localPendingAutoSave = false;
                    autoSaveFailureCount = 0;
                }
                savedHostMutationVersion = hostVersion;
                lastFailure = null;
                weakSuccess = true;
                MatchSaveTraceScope.Point(trace, "save.complete");
                return true;
            }
            catch (Exception error)
            {
                weakCancelled = error is OperationCanceledException;
                MatchSaveTraceScope.Point(trace, error is OperationCanceledException ? "save.cancel" : "save.fail");
                if (epoch == generation) lastFailure = error.Message;
                if (!weakCancelled && automatic)
                    Debug.LogWarning($"[MatchSave] 本地自动保存失败：{error.GetType().Name}: {error.Message}");
                return false;
            }
            finally
            {
                if (epoch == generation)
                {
                    if (automatic) saving = false; else manualSaving = false;
                    observationSaveId = 0;
                }
                weak?.ControllerFinished(weakId, weakSuccess, weakCancelled, PerformanceSaveStatistics);
                if (trace != null) saveObservation.Context.Revision = trace.SourceRevision;
                else if (weak != null) saveObservation.Context.Revision = weak.CandidateRevision;
                saveObservation.Dispose();
            }
        }

        private MatchSavePerformanceTrace CreateSaveTrace(NetworkExecutionObservation.Context identity)
            => CreateSaveTraceWithWeak(identity, null);
        private MatchSavePerformanceTrace CreateSaveTraceWithWeak(NetworkExecutionObservation.Context identity, MatchSaveWeakObservation weak)
        {
            if (!CanTraceSave()) return null;
            tracedSaveOperations++; return new MatchSavePerformanceTrace(identity, weak);
        }
        private bool CanTraceSave() => performance.Trace && NetworkExecutionObservation.Enabled && tracedSaveOperations < 32 && Time.unscaledTime <= traceUntil;
        private NetworkExecutionObservation.Context SaveObservationContext(int slot = -1)
        {
            if (!NetworkExecutionObservation.Enabled) return default;
            var identity = MirrorCommandTransport.Instance != null ? MirrorCommandTransport.Instance.ReadObservationContext() : default;
            identity.GameId = context?.Mode == LaunchMode.Local ? session?.State.GameId : context?.GameId;
            identity.Mode = context?.Mode.ToString();
            identity.PlayerId = context?.LocalPlayerId ?? -1;
            if (context?.Mode == LaunchMode.Local) identity.Revision = session?.State.EffectRuntime?.StateRevision ?? 0;
            identity.Frame = Time.frameCount; identity.Slot = slot;
            identity.OperationId = observationSaveId;
            return identity;
        }

        public async void RequestLeave(Action action)
        {
            if (leaving) return;
            if (session == null || context == null) { action(); return; }
            var epoch = generation; leaving = true;
            if (context.Mode == LaunchMode.Local) session.CommandsSuspended = true;
            saveLifetime.Cancel();
            pendingOnlineAutoSave = null;
            localPendingAutoSave = false;
            try
            {
                await store.FlushAsync();
            }
            catch (Exception) { }
            while (epoch == generation && context?.Mode == LaunchMode.Local && session != null &&
                session.ReadSaveCaptureSafety() == SaveCaptureSafety.Executing)
                await Task.Yield();
            if (epoch != generation) return;
            Unbind(); action();
        }

        private bool WantsToQuit()
        {
            if (allowQuit || session == null || context == null) return true;
            RequestLeave(() => { allowQuit = true; StartCoroutine(QuitAfterLeave()); }); return false;
        }

        private System.Collections.IEnumerator QuitAfterLeave()
        {
            yield return null;
            if (allowQuit) UnityEngine.Application.Quit();
        }
    }
}
