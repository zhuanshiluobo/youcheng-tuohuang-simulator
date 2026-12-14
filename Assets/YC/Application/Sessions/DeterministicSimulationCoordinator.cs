using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using YC.Domain.Commands;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Application.Sessions
{
    /// <summary>默认同步协调；显式联机模式分离主线程编序与单owner规则执行。</summary>
    public sealed partial class DeterministicSimulationCoordinator
    {
        // 仅开发性能诊断；完整输入在原owner上独立快照，不属于规则/网络协议。
        public sealed class PerformanceReplayPoint
        {
            private readonly GameSessionRecoveryPoint point;
            internal PerformanceReplayPoint(GameSessionRecoveryPoint point) { this.point = point; }
            public GameSessionRecoveryExport Export() => point.ExportDetached();
        }
        public readonly struct PerformanceReplaySample
        {
            public readonly OrderedOperationCommandDto Ordered;
            public readonly Dictionary<string, long> Before, After;
            public readonly long StartedTick, EndedTick, Frequency, AppliedThrough;
            public readonly int OwnerThreadId;
            public readonly bool IsHost, IsWindowRule;
            public readonly EffectStepTiming.Sample[] EffectSteps;
            public readonly int OmittedEffectSteps;
            public readonly EffectStepTiming.MemorySample RuleMemory;
            public readonly string DiagnosticError;
            public readonly string LocalRuleFaultCode, LocalRuleFaultMessage;
            public readonly OperationCommandReplicaResult Result;
            public readonly PerformanceReplayPoint BeforePoint, AfterPoint;
            internal PerformanceReplaySample(OrderedOperationCommandDto ordered, Dictionary<string, long> before, Dictionary<string, long> after,
                long started, long ended, long appliedThrough, bool host, OperationCommandReplicaResult result,
                PerformanceReplayPoint beforePoint, PerformanceReplayPoint afterPoint, string diagnosticError = null,
                bool isWindowRule = false, EffectStepTiming steps = null, string localRuleFaultCode = null, string localRuleFaultMessage = null)
            {
                Ordered = ordered; Before = before; After = after; StartedTick = started; EndedTick = ended;
                Frequency = Stopwatch.Frequency; AppliedThrough = appliedThrough; IsHost = host;
                OwnerThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
                IsWindowRule = isWindowRule;
                EffectSteps = steps?.ToArray();
                RuleMemory = steps?.Memory;
                OmittedEffectSteps = steps?.Omitted ?? 0;
                LocalRuleFaultCode = localRuleFaultCode;
                LocalRuleFaultMessage = localRuleFaultMessage;
                Result = result; BeforePoint = beforePoint; AfterPoint = afterPoint; DiagnosticError = diagnosticError;
            }
        }
        private Func<PerformanceReplaySample, bool> performanceReplayObserver;
        private long performanceReplayTarget;
        private bool captureRuleMemory;
        public void ConfigurePerformanceReplayCapture(Func<PerformanceReplaySample, bool> observer, long targetSequence = 32)
            => ConfigurePerformanceReplayCapture(observer, targetSequence, false);
        public void ConfigurePerformanceReplayCapture(Func<PerformanceReplaySample, bool> observer, long targetSequence, bool measureRuleMemory)
        {
            performanceReplayTarget = targetSequence;
            captureRuleMemory = measureRuleMemory && targetSequence < 0;
            if (observer != null) session.ExecutionTimings.Enabled = true;
            System.Threading.Volatile.Write(ref performanceReplayObserver, observer);
        }
        private void DisablePerformanceReplayCapture() => System.Threading.Interlocked.Exchange(ref performanceReplayObserver, null);

        // 仅诊断累计；关闭时不读时钟，值类型作用域不分配堆对象。
        internal ProtocolExecutionSample ObserveWindowRule(OrderedOperationCommandDto ordered) =>
            performanceReplayTarget < 0 && System.Threading.Volatile.Read(ref performanceReplayObserver) != null
                ? new ProtocolExecutionSample(session.ExecutionTimings, "window.rule", this, ordered) : default;

        internal readonly struct ProtocolExecutionSample : IDisposable
        {
            private readonly ExecutionTimingCounters counters;
            private readonly string phase;
            private readonly long started;
            private readonly DeterministicSimulationCoordinator replayOwner;
            private readonly Func<PerformanceReplaySample, bool> replay;
            private readonly OrderedOperationCommandDto ordered;
            private readonly Dictionary<string, long> before;
            private readonly PerformanceReplayPoint beforePoint;
            private readonly EffectStepTiming steps;

            internal ProtocolExecutionSample(ExecutionTimingCounters counters, string phase,
                DeterministicSimulationCoordinator owner = null, OrderedOperationCommandDto command = null)
            {
                this = default;
                this.phase = phase;
                this.counters = counters.Enabled ? counters : null;
                var observer = owner == null ? null : System.Threading.Volatile.Read(ref owner.performanceReplayObserver);
                if (observer != null)
                {
                    try
                    {
                        ordered = OperationCommandCanonicalizer.SnapshotOrdered(command);
                        before = counters.Snapshot(); replayOwner = owner; replay = observer;
                        if (command.GlobalCommandSequence == owner.performanceReplayTarget)
                            beforePoint = new PerformanceReplayPoint(owner.session.ReadLatestBackgroundRecoveryPoint());
                        if (owner.performanceReplayTarget < 0) steps = new EffectStepTiming(owner.captureRuleMemory);
                    }
                    catch (Exception error)
                    {
                        owner.DisablePerformanceReplayCapture(); replay = null;
                        try { observer(new PerformanceReplaySample(null, null, null, 0, 0, 0, owner.options.IsHost, null, null, null, error.Message)); } catch { }
                    }
                }
                // 复用既有pump.apply时钟；诊断输入/计数准备不计入ApplyOrdered。
                started = this.counters == null ? 0 : Stopwatch.GetTimestamp();
            }

            public void Dispose() => Dispose(null);
            internal void Dispose(OperationCommandReplicaResult result)
            {
                long ended = counters != null && counters.Enabled ? Stopwatch.GetTimestamp() : 0;
                steps?.Dispose();
                if (counters != null && counters.Enabled) counters.AddSample(phase, ended - started);
                if (replay == null) return;
                PerformanceReplaySample sample;
                try
                {
                    var after = counters.Snapshot();
                    var point = ordered.GlobalCommandSequence == replayOwner.performanceReplayTarget
                        ? new PerformanceReplayPoint(replayOwner.session.ReadLatestBackgroundRecoveryPoint()) : null;
                    var independentResult = result == null ? null : new OperationCommandReplicaResult {
                        Status = result.Status, ErrorCode = result.ErrorCode, Reason = result.Reason, ExpectedGlobalSequence = result.ExpectedGlobalSequence,
                        RuleResult = GameSession.CopyCommandResult(result.RuleResult), Outcomes = result.Outcomes.Select(OperationCommandCanonicalizer.SnapshotOutcome).ToList()
                    };
                    var runtime = replayOwner.session.RuleState.EffectRuntime;
                    bool paused = runtime?.Status == EffectRuntimeStatus.PausedFault;
                    sample = new PerformanceReplaySample(ordered, before, after, started, ended, replayOwner.replica.LastAppliedSequence,
                        replayOwner.options.IsHost, independentResult, beforePoint, point, isWindowRule: phase == "window.rule", steps: steps,
                        localRuleFaultCode: paused ? runtime.LastFaultCode : null, localRuleFaultMessage: paused ? runtime.LastFaultMessage : null);
                }
                catch (Exception error)
                {
                    replayOwner.DisablePerformanceReplayCapture();
                    try { replay(new PerformanceReplaySample(null, null, null, started, ended, 0, replayOwner.options.IsHost, null, null, null, error.Message)); } catch { }
                    return;
                }
                try { if (!replay(sample)) replayOwner.DisablePerformanceReplayCapture(); }
                catch { replayOwner.DisablePerformanceReplayCapture(); }
            }
        }

        // 仅显式诊断订阅；不保存命令/状态，关闭时不读时钟或分配。
        public readonly struct WaitStageObservation
        {
            public readonly string Stage, Edge, GameId, CommandId;
            public readonly long Tick, Sequence, SimulationEpoch, PublishedVersion, PublishedSequence, VisibleVersion, VisibleSequence;
            public readonly int MembershipVersion, PlayerId, OrderedQueueCount, KnownCount, PendingAdmissions;
            public readonly bool IsHost, IsWorker;
            public readonly long HashStreamTicks, CanonicalBytes;
            public readonly long LoopGeneration, WorkId, PublicationVersion, PublicationSequence, PublicationCommitVersion, WaitTicks;
            public readonly int IncomingCount, OutgoingCount, ActionIdentity, FrameIdentity, SnapshotIdentity, UiStateIdentity, UiViewIdentity, NotificationCount, PlayerCount, WaitCount, Completed;
            internal WaitStageObservation(DeterministicSimulationCoordinator owner, string stage, string edge, string commandId, long sequence,
                long tick, LoopWaitStageData loop = default, long hashStreamTicks = 0, long canonicalBytes = 0)
            {
                Stage = stage; Edge = edge; CommandId = commandId; Sequence = sequence; Tick = tick;
                HashStreamTicks = hashStreamTicks; CanonicalBytes = canonicalBytes;
                GameId = owner.options.GameId; SimulationEpoch = owner.options.SimulationEpoch;
                MembershipVersion = owner.options.MembershipVersion; PlayerId = owner.options.LocalPlayerId; IsHost = owner.options.IsHost;
                IsWorker = owner.background != null && owner.background.IsWorkerThread;
                bool main = owner.background == null || owner.background.IsMainThread;
                OrderedQueueCount = owner.background == null || IsWorker ? owner.queue.Count : -1;
                KnownCount = main ? owner.backgroundKnown.Count : -1;
                PendingAdmissions = main ? owner.backgroundAdmissions.Count : -1;
                var published = owner.background?.Latest;
                PublishedVersion = published?.Version ?? 0; PublishedSequence = published?.LastAppliedSequence ?? 0;
                var visible = main ? owner.visibleBackground : null;
                VisibleVersion = visible?.Version ?? 0; VisibleSequence = visible?.LastAppliedSequence ?? 0;
                LoopGeneration = loop.Generation; WorkId = loop.WorkId; PublicationVersion = loop.Version; PublicationSequence = loop.Sequence; PublicationCommitVersion = loop.CommitVersion;
                IncomingCount = loop.Incoming; OutgoingCount = loop.Outgoing; ActionIdentity = loop.ActionId; FrameIdentity = loop.FrameId; SnapshotIdentity = loop.SnapshotId;
                UiStateIdentity = loop.UiStateId; UiViewIdentity = loop.UiViewId; NotificationCount = loop.Notifications; PlayerCount = loop.Players; WaitCount = loop.WaitCount; WaitTicks = loop.WaitTicks; Completed = loop.Completed;
            }
        }
        internal readonly struct LoopWaitStageData
        {
            internal readonly long Generation, WorkId, Version, Sequence, CommitVersion, WaitTicks;
            internal readonly int Incoming, Outgoing, ActionId, FrameId, SnapshotId, UiStateId, UiViewId, Notifications, Players, WaitCount, Completed;
            internal LoopWaitStageData(long generation, long workId, long version, long sequence, long commitVersion,
                int incoming, int outgoing, int actionId, int frameId, int snapshotId, int uiStateId, int uiViewId,
                int notifications, int players, int waitCount, long waitTicks, int completed)
            {
                Generation = generation; WorkId = workId; Version = version; Sequence = sequence; CommitVersion = commitVersion;
                Incoming = incoming; Outgoing = outgoing; ActionId = actionId; FrameId = frameId; SnapshotId = snapshotId;
                UiStateId = uiStateId; UiViewId = uiViewId; Notifications = notifications; Players = players;
                WaitCount = waitCount; WaitTicks = waitTicks; Completed = completed;
            }
        }
        // gate内只调用这个无回调采样器；真正预算/格式化/observer均在锁外。
        internal long CaptureWaitStageTick() => System.Threading.Volatile.Read(ref waitStageObserver) == null ? 0 : Stopwatch.GetTimestamp();
        internal void DisableWaitStageObservation() => System.Threading.Interlocked.Exchange(ref waitStageObserver, null);
        internal void RecordLoopWaitStage(string stage, string edge, long sampledTick, LoopWaitStageData loop)
        {
            var observer = System.Threading.Volatile.Read(ref waitStageObserver);
            if (sampledTick == 0 || observer == null) return;
            long now = Stopwatch.GetTimestamp();
            if (now - waitStageStarted >= Stopwatch.Frequency * MaximumWaitStageSeconds ||
                System.Threading.Interlocked.Increment(ref waitStageRecords) > MaximumWaitStageRecords)
            { DisableWaitStageObservation(); return; }
            try { observer(new WaitStageObservation(this, stage, edge, null, loop.Sequence, sampledTick, loop)); }
            catch { DisableWaitStageObservation(); }
        }

        private Action<WaitStageObservation> waitStageObserver;
        private long waitStageStarted;
        private int waitStageRecords;
        private const int MaximumWaitStageRecords = 8192;
        private const int MaximumWaitStageSeconds = 300;

        public void ConfigureWaitStageObservation(Action<WaitStageObservation> observer)
        {
            background?.EnsureMainThread();
            System.Threading.Volatile.Write(ref waitStageObserver, null);
            waitStageStarted = observer == null ? 0 : Stopwatch.GetTimestamp();
            System.Threading.Interlocked.Exchange(ref waitStageRecords, 0);
            System.Threading.Volatile.Write(ref waitStageObserver, observer);
        }
        private void RecordWaitStage(string stage, string edge, string commandId, long sequence, long hashStreamTicks = 0, long canonicalBytes = 0)
        {
            var observer = System.Threading.Volatile.Read(ref waitStageObserver);
            if (observer == null) return;
            long tick = Stopwatch.GetTimestamp();
            if (tick - waitStageStarted >= Stopwatch.Frequency * MaximumWaitStageSeconds ||
                System.Threading.Interlocked.Increment(ref waitStageRecords) > MaximumWaitStageRecords)
            { System.Threading.Interlocked.Exchange(ref waitStageObserver, null); return; }
            // 诊断异常不能传播到协议/规则；不在执行队列gate中调用此方法。
            try { observer(new WaitStageObservation(this, stage, edge, commandId, sequence, tick, default, hashStreamTicks, canonicalBytes)); }
            catch { System.Threading.Interlocked.Exchange(ref waitStageObserver, null); }
        }
        public readonly struct WaitStageScope : IDisposable
        {
            private readonly DeterministicSimulationCoordinator owner;
            private readonly string stage, commandId;
            private readonly long sequence;
            internal WaitStageScope(DeterministicSimulationCoordinator owner, string stage, string commandId, long sequence)
            {
                this.owner = owner; this.stage = stage; this.commandId = commandId; this.sequence = sequence;
                owner.RecordWaitStage(stage, "begin", commandId, sequence);
            }
            public void Dispose() { owner?.RecordWaitStage(stage, "end", commandId, sequence); }
        }
        private WaitStageScope BeginWaitStage(string stage, OrderedOperationCommandDto command)
            => System.Threading.Volatile.Read(ref waitStageObserver) == null ? default :
                new WaitStageScope(this, stage, command?.Command?.CommandId, command?.GlobalCommandSequence ?? 0);
        public WaitStageScope BeginMainThreadWaitStage()
        {
            if (System.Threading.Volatile.Read(ref waitStageObserver) == null) return default;
            background?.EnsureMainThread();
            // 只观察有待交付/待准入/待本机结果的drain，避免每空闲帧写日志。
            if (background == null || background.Latest?.Version == visibleBackground?.Version &&
                backgroundAdmissions.Count == 0 && backgroundPendingLocal == null) return default;
            return new WaitStageScope(this, "main.drain", null, 0);
        }
        public void RecordTransportWaitStage(string stage, string commandId, long sequence)
        { if (System.Threading.Volatile.Read(ref waitStageObserver) != null) RecordWaitStage(stage, "point", commandId, sequence); }

        private sealed class WindowRecord
        {
            internal OperationWindowDescriptorDto Descriptor;
            internal List<int> Available;
            internal bool Open, Permitted, ClosureCaptured;
            internal bool FormalForSave;
            internal long PermissionFence;
        }
        private readonly GameSession session;
        private readonly DeterministicSimulationSessionOptions options;
        private readonly OrderedCommandSequencer sequencer;
        private readonly DeterministicCommandReplica replica;
        private readonly SortedDictionary<long, OrderedOperationCommandDto> queue = new SortedDictionary<long, OrderedOperationCommandDto>();
        private readonly Dictionary<string, WindowRecord> windows = new Dictionary<string, WindowRecord>(StringComparer.Ordinal);
        private readonly SortedDictionary<long, SimulationBoundaryDto> boundaries = new SortedDictionary<long, SimulationBoundaryDto>();
        private readonly SortedDictionary<long, SimulationBoundaryDto> announcements = new SortedDictionary<long, SimulationBoundaryDto>();
        private readonly Dictionary<long, Dictionary<string, string>> ready = new Dictionary<long, Dictionary<string, string>>();
        private readonly Dictionary<long, SimulationWindowPermitDto> permits = new Dictionary<long, SimulationWindowPermitDto>();
        private readonly SortedDictionary<long, CommandValidationPrefixDto> validations = new SortedDictionary<long, CommandValidationPrefixDto>();
        private OperationCommandProposalDto pendingLocal;
        private readonly Dictionary<int, string> botPendingCommandIds = new Dictionary<int, string>();
        private readonly object botPendingGate = new object();
        private SimulationProtocolFaultDto lastFault;
        private long nextLocalSubmission = 1, validatedThrough, publishedValidation;
        private bool begun, stopped, pumping, requiresRecovery;
        private bool recoveryFrozen, deferNotifications;
        private readonly List<Action> deferredNotifications = new List<Action>();
        private GameSessionRecoveryPoint confirmedPoint;
        private List<SimulationWindowFactDto> confirmedWindows;
        private int requestContractVersion;
        private readonly int checkpointStateRevision;

        public int RequestContractVersion => requestContractVersion;
        /// <summary>运输在明确协商后、StartBackgroundExecution之前配置；0保持旧strict语义。</summary>
        public void ConfigureRequestContractValidation(int version)
        {
            if (background != null) throw new InvalidOperationException("request_contract_configuration_after_start");
            if (version != 0 && version != OperationCommandProtocol.RequestContractVersion)
                throw new ArgumentException("request_contract_version_unsupported");
            requestContractVersion = version;
        }

        public event Action<SimulationCommandAppliedDto> SimulationCommandApplied;
        public event Action<CommandValidationPrefixDto> CommandValidationPrefixAdvanced;
        public event Action<SimulationWindowPermissionDto> OperationWindowPermissionChanged;
        public event Action<SimulationProtocolFaultDto> SimulationProtocolFaulted;
        public event Action<SimulationProposalResultDto> SimulationProposalRejected;
        // 仅此前Pending的最终准入结果；运输向原verified actor转发，不把Pending当Rejected。
        public event Action<SimulationProposalResultDto> SimulationProposalResultProduced;
        // 运输只消费这些原件事件；任何事件都不执行第二次业务提交。
        public event Action<OrderedOperationCommandDto> OrderedCommandProduced;
        public event Action<SimulationBoundaryDto> BoundaryProduced;
        public event Action<SimulationWindowReadyDto> WindowReadyProduced;
        public event Action<SimulationWindowPermitDto> WindowPermitProduced;
        public event Action<SimulationMissingRangeRequestDto> MissingRangeRequested;

        public long LastAppliedSequence => OnBackgroundMainThread ? visibleBackground?.LastAppliedSequence ?? options.CheckpointGlobalSequence : replica.LastAppliedSequence;
        public long LastSequencedSequence => sequencer?.LastSequencedSequence ?? LastAppliedSequence;
        public long ValidatedThroughSequence => OnBackgroundMainThread ? visibleBackground?.ValidatedThroughSequence ?? options.CheckpointGlobalSequence : validatedThrough;
        public bool IsStopped => OnBackgroundMainThread ? background.IsStopping || background.Fatal != null || background.Latest?.IsStopped == true : stopped;
        public bool RequiresRecovery => OnBackgroundMainThread ? backgroundMainFault != null || background.Latest?.RequiresRecovery == true : requiresRecovery;
        public bool HasPendingLocalApplication => OnBackgroundMainThread ? backgroundPendingLocal != null : pendingLocal != null;
        public bool IsRecoveringConfirmedPrefix => OnBackgroundMainThread ? backgroundRecoveryRequested || background.Latest?.IsRecoveringConfirmedPrefix == true : recoveryFrozen;
        public DeterministicSimulationSessionOptions SessionOptions => options.Snapshot();

        public DeterministicSimulationCoordinator(GameSession session, DeterministicSimulationSessionOptions options)
            : this(session, options, null, null) { }

        private DeterministicSimulationCoordinator(GameSession session, DeterministicSimulationSessionOptions options,
            SimulationRecoveryBaselineDto baseline, GameState preparedState)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));
            this.options = (options ?? throw new ArgumentNullException(nameof(options))).Snapshot();
            var value = this.options;
            var identityState = preparedState ?? session.RuleState;
            saveTerminalObserved = SaveTerminal(identityState);
            lastObservedSaveRound = identityState.Round;
            checkpointStateRevision = identityState.EffectRuntime?.StateRevision ?? 0;
            OperationCommandCanonicalizer.ValidateIdentity(value.GameId, value.SimulationEpoch, value.MembershipVersion);
            if (identityState.GameId != value.GameId || identityState.ContentPackHash != value.ContentPackHash ||
                value.FrozenPlayerIds == null || value.FrozenPlayerIds.Count == 0 || value.FrozenPlayerIds.Count > 256 ||
                value.FrozenPlayerIds.Any(id => id <= 0) || value.FrozenPlayerIds.Distinct().Count() != value.FrozenPlayerIds.Count ||
                !value.FrozenPlayerIds.OrderBy(id => id).SequenceEqual(identityState.Players.Select(player => player.PlayerId).OrderBy(id => id)) ||
                !value.FrozenPlayerIds.Contains(value.LocalPlayerId) || value.RequiredReplicaIds == null ||
                value.BotPlayerIds != null && (value.BotPlayerIds.Distinct().Count() != value.BotPlayerIds.Count ||
                    value.BotPlayerIds.Any(id => !value.FrozenPlayerIds.Contains(id)) || value.IsBotPlayer(value.LocalPlayerId)) ||
                !value.RequiredReplicaIds.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(
                    value.FrozenPlayerIds.Where(id => !value.IsBotPlayer(id)).Select(DeterministicSimulationSessionOptions.ReplicaIdForPlayer).OrderBy(id => id, StringComparer.Ordinal)) ||
                value.RequiredReplicaIds.Count == 0 ||
                value.MaximumQueuedCommands <= 0 || value.MaximumLogCommands <= 0 || value.MaximumRegisteredWindows <= 0 ||
                value.MaximumBoundaryFacts <= 0 || value.MaximumWindowBatchCommands <= 0 || value.MaximumWindowBatchCommands > 4096 || value.PumpCommandsPerFrame <= 0)
                throw new ArgumentException("simulation_options_invalid");
            replica = baseline != null ? DeterministicCommandReplica.FromConfirmedRecovery(session, value, baseline, identityState) : new DeterministicCommandReplica(session, value.SimulationEpoch, value.MembershipVersion, value.MaximumQueuedCommands, value.MaximumLogCommands,
                value.CheckpointGlobalSequence, value.CheckpointPrefixDigest, null, value.MaximumRegisteredWindows);
            if (value.IsHost) sequencer = baseline != null ? OrderedCommandSequencer.FromConfirmedRecovery(value, baseline) : new OrderedCommandSequencer(value.GameId, value.SimulationEpoch, value.MembershipVersion, value.MaximumLogCommands,
                value.CheckpointGlobalSequence, value.CheckpointPrefixDigest, value.MaximumRegisteredWindows);
            publishedValidation = validatedThrough = value.CheckpointGlobalSequence;
            if (baseline != null)
            {
                nextLocalSubmission = baseline.NextSubmissionSequences[value.LocalPlayerId];
                foreach (var fact in baseline.Windows)
                    windows.Add(fact.Window.OperationWindowId, new WindowRecord { Descriptor = OperationCommandCanonicalizer.SnapshotRecoveryWindow(fact).Window,
                        Available = new List<int>(fact.AvailablePlayerIds), Open = !fact.IsClosed, ClosureCaptured = fact.IsClosed, PermissionFence = validatedThrough,
                        FormalForSave = FormalSaveWindow(identityState.EffectRuntime.OperationWindows.Find(w => w.OperationWindowId == fact.Window.OperationWindowId)) });
                begun = true; recoveryFrozen = true;
            }
        }

        public static DeterministicSimulationCoordinator FromConfirmedRecovery(GameSession session, DeterministicSimulationSessionOptions targetOptions,
            SimulationRecoveryBaselineDto baseline, GameState preparedState)
            => new DeterministicSimulationCoordinator(session, targetOptions, OperationCommandCanonicalizer.SnapshotRecoveryBaseline(baseline), preparedState);

        public void Begin()
        {
            if (OnBackgroundMainThread) { PostBackground(Begin); return; }
            if (begun || stopped) return;
            begun = true;
            try
            {
                deferNotifications = true;
                confirmedPoint = session.EnableConfirmedRecoveryCapture();
                RefreshWindows(true); CaptureBoundary();
                CaptureBoundarySaveCheckpoint(options.CheckpointGlobalSequence);
                if (latestPermittedSaveCheckpoint == null && pendingBoundaryCheckpoints.TryGetValue(options.CheckpointGlobalSequence, out var initialCheckpoint))
                    latestPermittedSaveCheckpoint = initialCheckpoint;
                CaptureConfirmedFacts(null); FlushNotifications();
            }
            catch (Exception exception) { Fault("simulation_begin_failed", exception.Message); }
            finally { deferNotifications = false; deferredNotifications.Clear(); }
        }

        public bool HasPendingBotCommand(int botPlayerId)
        {
            lock (botPendingGate) return botPendingCommandIds.ContainsKey(botPlayerId);
        }

        private bool TryTrackBotPending(int botPlayerId, string commandId)
        {
            lock (botPendingGate)
            {
                if (botPendingCommandIds.ContainsKey(botPlayerId)) return false;
                botPendingCommandIds[botPlayerId] = commandId;
                return true;
            }
        }

        private void ClearBotPending(int playerId, string commandId = null)
        {
            lock (botPendingGate)
            {
                if (!botPendingCommandIds.TryGetValue(playerId, out var existing)) return;
                if (commandId == null || string.Equals(existing, commandId, StringComparison.Ordinal))
                    botPendingCommandIds.Remove(playerId);
            }
        }

        public bool TryQueryBotView(int botPlayerId, Action<GameStateView> reply)
        {
            if (reply == null || !begun || stopped || !options.IsHost || !options.IsBotPlayer(botPlayerId)) return false;
            if (background == null)
            {
                reply(session.ProjectFor(GameStateViewer.Player(botPlayerId)));
                return true;
            }
            if (OnBackgroundMainThread)
            {
                var loop = background;
                return loop.TryEnqueue(() =>
                {
                    if (!begun || stopped) { loop.AddNotification(() => reply(null)); return; }
                    var view = session.ProjectFor(GameStateViewer.Player(botPlayerId));
                    loop.AddNotification(() => reply(view));
                });
            }
            reply(session.ProjectFor(GameStateViewer.Player(botPlayerId)));
            return true;
        }

        public bool TrySubmitBotCommand(GameCommand command, out CommandResult result)
        {
            result = null;
            if (!begun || stopped || recoveryFrozen || coordinatedReconnectBarrier || !options.IsHost ||
                command == null || !options.IsBotPlayer(command.PlayerId))
            {
                result = CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.WrongPhase, "当前模拟不接受该人机命令。"));
                return false;
            }
            if (HasPendingBotCommand(command.PlayerId))
            {
                result = CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.WrongPhase, "上一条人机命令尚未执行。"));
                return false;
            }
            if (TrySubmitWindowExecution(command, out result)) return true;
            if (!TryCreateBotProposal(command, out var proposal, out var validation))
            {
                result = CommandResult.Invalid(validation);
                return false;
            }
            var admission = AdmitProposal(command.PlayerId, proposal);
            if (admission.Status == OperationAdmissionStatus.Rejected ||
                admission.Status == OperationAdmissionStatus.Backpressure ||
                admission.Status == OperationAdmissionStatus.MissingSubmission)
            {
                ClearBotPending(command.PlayerId, proposal.Command.CommandId);
                result = CommandResult.Invalid(ValidationResult.Failure(admission.ErrorCode, admission.Reason));
                return false;
            }
            result = CommandResult.SuccessResult(null, "人机命令已受理。");
            return true;
        }

        private bool TryCreateBotProposal(GameCommand command, out OperationCommandProposalDto proposal, out ValidationResult validation)
        {
            if (OnBackgroundMainThread) return TryCreateBackgroundProposalCore(command, true, out proposal, out validation);
            return TryCreateProposalCore(command, true, out proposal, out validation);
        }

        public bool TryCreateLocalProposal(GameCommand command, out OperationCommandProposalDto proposal, out ValidationResult validation)
        {
            if (OnBackgroundMainThread) return TryCreateBackgroundProposalCore(command, false, out proposal, out validation);
            return TryCreateProposalCore(command, false, out proposal, out validation);
        }

        private bool TryCreateProposalCore(GameCommand command, bool isHostBot, out OperationCommandProposalDto proposal, out ValidationResult validation)
        {
            proposal = null;
            validation = new ValidationResult(false, CommandErrorCode.WrongPhase, "当前模拟未就绪或已停止。");
            if (!begun || stopped || recoveryFrozen || coordinatedReconnectBarrier || command == null) return false;
            if (isHostBot)
            {
                if (!options.IsHost || !options.IsBotPlayer(command.PlayerId) || sequencer == null)
                { validation = new ValidationResult(false, CommandErrorCode.InvalidPlayer, "无效的人机提交者。"); return false; }
                if (HasPendingBotCommand(command.PlayerId))
                { validation = new ValidationResult(false, CommandErrorCode.WrongPhase, "上一条人机命令尚未执行。"); return false; }
            }
            else
            {
                if (pendingLocal != null) { validation = new ValidationResult(false, CommandErrorCode.WrongPhase, "上一条本地命令尚未执行。"); return false; }
                if (command.PlayerId != options.LocalPlayerId) { validation = new ValidationResult(false, CommandErrorCode.InvalidPlayer, "只能提交本人命令。"); return false; }
            }
            int revision = session.RuleState.EffectRuntime?.StateRevision ?? 0;
            if (command.Parameters != null && command.Parameters.TryGetValue("expectedRevision", out var expected) &&
                (!int.TryParse(expected, out var expectedRevision) || expectedRevision != revision))
            { validation = new ValidationResult(false, CommandErrorCode.StateRevisionMismatch, "选择基于旧版本，请保留原选择并刷新。"); return false; }
            if (!OperationWindowService.TryResolveCommandContext(session.RuleState, command, out var context, out validation)) return false;
            if (!windows.TryGetValue(context.OperationWindowId, out var window) || !window.Open || !window.Permitted || window.Descriptor.WindowGeneration != context.WindowGeneration || !window.Available.Contains(command.PlayerId))
            { validation = new ValidationResult(false, CommandErrorCode.WrongPhase, "当前操作窗口尚未汇合就绪，或该玩家已无当前操作资格。"); return false; }
            try
            {
                long submissionSequence = isHostBot ? sequencer.ReadNextSubmissionSequence(command.PlayerId) : nextLocalSubmission;
                proposal = OperationCommandCanonicalizer.SnapshotProposal(new OperationCommandProposalDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch,
                    MembershipVersion = options.MembershipVersion, ClientSubmissionSequence = submissionSequence, ObservedGlobalSequence = LastAppliedSequence,
                    ObservedStateRevision = revision, OperationWindowId = context.OperationWindowId, WindowGeneration = context.WindowGeneration, Command = GameCommandDto.FromCommand(command) });
                OperationCommandCanonicalizer.CanonicalProposalDigest(proposal);
                if (isHostBot)
                {
                    if (!TryTrackBotPending(command.PlayerId, proposal.Command.CommandId))
                    { proposal = null; validation = new ValidationResult(false, CommandErrorCode.WrongPhase, "上一条人机命令尚未执行。"); return false; }
                }
                else pendingLocal = OperationCommandCanonicalizer.SnapshotProposal(proposal);
                validation = ValidationResult.Success; return true;
            }
            catch (ArgumentException exception) { proposal = null; validation = new ValidationResult(false, CommandErrorCode.UnknownCommand, exception.Message); return false; }
        }

        public SimulationProposalResultDto AdmitProposal(int verifiedSourcePlayerId, OperationCommandProposalDto proposal)
        {
            if (OnBackgroundMainThread) return AdmitBackgroundProposal(verifiedSourcePlayerId, proposal);
            var result = new SimulationProposalResultDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion,
                Status = OperationAdmissionStatus.Rejected, ErrorCode = CommandErrorCode.WrongPhase, Reason = "当前模拟不受理提案。",
                HostSequencedThrough = LastSequencedSequence, ExpectedClientSubmissionSequence = sequencer?.ReadNextSubmissionSequence(verifiedSourcePlayerId) ?? 1 };
            if (!begun || stopped || recoveryFrozen || coordinatedReconnectBarrier || sequencer == null) return result;
            try { result.Proposal = OperationCommandCanonicalizer.SnapshotProposal(proposal); OperationCommandCanonicalizer.CanonicalProposalDigest(result.Proposal); }
            catch (ArgumentException exception) { result.ErrorCode = CommandErrorCode.UnknownCommand; result.Reason = exception.Message; return result; }
            var owned = result.Proposal;
            if (!Identity(owned.GameId, owned.SimulationEpoch, owned.MembershipVersion) || !options.FrozenPlayerIds.Contains(verifiedSourcePlayerId) || owned.Command.PlayerId != verifiedSourcePlayerId)
            { result.ErrorCode = CommandErrorCode.InvalidPlayer; result.Reason = "提案身份或实际来源不匹配。"; return result; }
            if (sequencer.TryReadAdmittedProposal(verifiedSourcePlayerId, owned, out var previous)) return AdmissionResult(result, previous);
            if (owned.ObservedGlobalSequence != sequencer.LastSequencedSequence || LastAppliedSequence == sequencer.LastSequencedSequence && owned.ObservedStateRevision != (session.RuleState.EffectRuntime?.StateRevision ?? 0))
            { result.ErrorCode = CommandErrorCode.StateRevisionMismatch; result.RequiresRefresh = true; result.Reason = "已编序前缀已越过提案观察位置，请补原日志并刷新选择。"; return result; }
            if (!windows.TryGetValue(owned.OperationWindowId, out var window) || !window.Open || !window.Permitted || window.Descriptor.WindowGeneration != owned.WindowGeneration || !window.Available.Contains(verifiedSourcePlayerId))
            { result.Reason = "当前窗口未许可，或该玩家无当前操作资格。"; return result; }
            if (queue.Count >= options.MaximumQueuedCommands) { result.Status = OperationAdmissionStatus.Backpressure; result.Reason = "待执行队列已满，尚未分配全局号。"; return result; }
            var admission = sequencer.AdmitProposal(verifiedSourcePlayerId, owned);
            AdmissionResult(result, admission);
            if (admission.Status == OperationAdmissionStatus.Accepted)
            {
                // 先交运输广播，随后入本机队列；业务只有 Pump 执行。
                OrderedCommandProduced?.Invoke(OperationCommandCanonicalizer.SnapshotOrdered(admission.OrderedCommand));
                ReceiveOrdered(admission.OrderedCommand);
            }
            return result;
        }

        private SimulationProposalResultDto AdmissionResult(SimulationProposalResultDto result, OperationCommandAdmissionResult admission)
        {
            result.Status = admission.Status; result.Reason = admission.Reason; result.ExpectedClientSubmissionSequence = admission.ExpectedClientSubmissionSequence;
            result.HostSequencedThrough = LastSequencedSequence; result.OrderedCommand = admission.OrderedCommand;
            result.ErrorCode = admission.Accepted ? CommandErrorCode.None : CommandErrorCode.WrongPhase;
            if (admission.ErrorCode == "submission_conflict" || admission.ErrorCode == "command_id_conflict") Fault(admission.ErrorCode, admission.Reason);
            return result;
        }

        public void ReceiveProposalResult(SimulationProposalResultDto result)
        {
            if (OnBackgroundMainThread) { ReceiveBackgroundProposalResult(result); return; }
            if (stopped || result == null || result.ProtocolVersion != OperationCommandProtocol.Version || !Identity(result.GameId, result.SimulationEpoch, result.MembershipVersion) || pendingLocal == null || result.Proposal == null) return;
            try
            {
                if (OperationCommandCanonicalizer.CanonicalProposalDigest(pendingLocal) != OperationCommandCanonicalizer.CanonicalProposalDigest(result.Proposal)) return;
                if (result.Status == OperationAdmissionStatus.Accepted || result.Status == OperationAdmissionStatus.Duplicate)
                { if (result.OrderedCommand != null) ReceiveOrdered(result.OrderedCommand); return; }
                if (result.ExpectedClientSubmissionSequence > 0) nextLocalSubmission = result.ExpectedClientSubmissionSequence;
                pendingLocal = null; SimulationProposalRejected?.Invoke(result);
                if (result.RequiresRefresh) RequestMissing(LastAppliedSequence + 1);
            }
            catch (ArgumentException exception) { Fault("proposal_result_invalid", exception.Message); }
        }

        public OperationCommandReplicaResult ReceiveOrdered(OrderedOperationCommandDto command)
        {
            using var waitOrdered = BeginWaitStage("ordered.accept", command);
            if (OnBackgroundMainThread) return ReceiveBackgroundOrdered(command);
            if (stopped || recoveryFrozen) return Reply(OperationReplicaStatus.Stopped, "simulation_stopped");
            if (!begun || command == null || !Identity(command.GameId, command.SimulationEpoch, command.MembershipVersion)) return Reply(OperationReplicaStatus.Rejected, "ordered_identity_mismatch");
            try
            {
                var owned = OperationCommandCanonicalizer.SnapshotOrdered(command);
                if (OperationCommandCanonicalizer.CanonicalOrderedCommandDigest(owned) != owned.OrderedCommandDigest || !options.FrozenPlayerIds.Contains(owned.Command.PlayerId))
                    return FaultReply("ordered_invalid", "编序载荷摘要或玩家无效。", owned);
                var applied = replica.GetAppliedCommand(owned.GlobalCommandSequence);
                if (applied != null) return applied.OrderedCommandDigest == owned.OrderedCommandDigest ? Reply(OperationReplicaStatus.Duplicate, "") : FaultReply("ordered_sequence_conflict", "已执行同号命令冲突。", owned);
                if (owned.GlobalCommandSequence <= options.CheckpointGlobalSequence) return Reply(OperationReplicaStatus.Rejected, "ordered_before_base");
                if (queue.TryGetValue(owned.GlobalCommandSequence, out var queued))
                    return queued.OrderedCommandDigest == owned.OrderedCommandDigest ? Reply(OperationReplicaStatus.Duplicate, "") : FaultReply("ordered_sequence_conflict", "待执行同号命令冲突。", owned);
                if (queue.Count >= options.MaximumQueuedCommands) return FaultReply("queue_capacity", "原命令队列容量已满，保留原件等待恢复。", owned);
                if (owned.ObservedGlobalSequence >= owned.GlobalCommandSequence) return FaultReply("observed_prefix_invalid", "编序观察前缀无效。", owned);
                queue.Add(owned.GlobalCommandSequence, owned);
                if (pendingLocal != null && owned.Command.PlayerId == options.LocalPlayerId && owned.Command.CommandId == pendingLocal.Command.CommandId)
                {
                    if (owned.ProposalDigest != OperationCommandCanonicalizer.CanonicalProposalDigest(pendingLocal)) return FaultReply("local_proposal_conflict", "本机原提案与编序结果不一致。", owned);
                    nextLocalSubmission = owned.ClientSubmissionSequence + 1;
                }
                if (owned.GlobalCommandSequence > LastAppliedSequence + 1) RequestMissing(LastAppliedSequence + 1);
                return Reply(OperationReplicaStatus.Buffered, "queued");
            }
            catch (ArgumentException exception) { return FaultReply("ordered_invalid", exception.Message, null); }
        }

        public int Pump(int maximumCommands)
        {
            if (OnBackgroundMainThread) return DrainMainThreadNotifications(maximumCommands);
            if (maximumCommands <= 0) throw new ArgumentOutOfRangeException(nameof(maximumCommands));
            if (stopped || !begun || pumping || recoveryFrozen && !options.IsHost || queue.Count == 0) return 0;
            if (session.RuleState.GameId != options.GameId || session.RuleState.ContentPackHash != options.ContentPackHash)
            { Fault("simulation_identity_changed", "运行中会话局或内容身份发生变化。"); return 0; }
            using var pumpSample = new ProtocolExecutionSample(session.ExecutionTimings, "pump.total");
            pumping = true; int count = 0;
            try
            {
                while (!stopped && count < maximumCommands && queue.TryGetValue(LastAppliedSequence + 1, out var command))
                {
                    using var waitCommand = BeginWaitStage("pump.command", command);
                    OperationCommandReplicaResult result = null;
                    using (BeginWaitStage("pump.apply", command))
                    {
                        var applySample = new ProtocolExecutionSample(session.ExecutionTimings, "pump.apply", this, command);
                        try { result = replica.ApplyOrdered(command, 1); }
                        finally { applySample.Dispose(result); }
                    }
                    if (result.Status != OperationReplicaStatus.Applied)
                    {
                        using (BeginWaitStage("pump.notifications", command))
                        using (new ProtocolExecutionSample(session.ExecutionTimings, "pump.notifications"))
                        {
                            if (result.RuleResult != null) PublishApplied(command, result.RuleResult);
                            Fault(result.ErrorCode, result.Reason, command, result.RuleResult);
                        }
                        break;
                    }
                    count++;
                    // 保存边界在消费者回调之前，防止回调把后续状态当旧前缀。
                    deferNotifications = true;
                    using (BeginWaitStage("pump.windows", command))
                    using (new ProtocolExecutionSample(session.ExecutionTimings, "pump.windows"))
                    {
                        bool boundary;
                        using (BeginWaitStage("pump.refresh_windows", command))
                            boundary = RefreshWindows(false);
                        if (boundary || announcements.ContainsKey(LastAppliedSequence))
                        {
                            using (BeginWaitStage("pump.capture_boundary", command))
                                CaptureBoundary(observedCommand: command);
                        }
                    }
                    if (stopped) throw new InvalidOperationException("confirmed_protocol_facts_failed");
                    using (BeginWaitStage("pump.facts", command))
                    using (new ProtocolExecutionSample(session.ExecutionTimings, "pump.facts"))
                        CaptureConfirmedFacts(command.Command.CommandId);
                    if (options.IsHost) { validatedThrough = LastAppliedSequence; if (boundaries.ContainsKey(validatedThrough)) TryPermit(validatedThrough); }
                    queue.Remove(command.GlobalCommandSequence);
                    if (pendingLocal?.Command.CommandId == command.Command.CommandId) pendingLocal = null;
                    if (options.IsHost && options.IsBotPlayer(command.Command.PlayerId)) ClearBotPending(command.Command.PlayerId, command.Command.CommandId);
                    using (BeginWaitStage("pump.notifications", command))
                    using (new ProtocolExecutionSample(session.ExecutionTimings, "pump.notifications"))
                    {
                        FlushNotifications();
                        PublishApplied(command, result.RuleResult);
                    }
                    using (BeginWaitStage("pump.validation", command))
                    using (new ProtocolExecutionSample(session.ExecutionTimings, "pump.validation"))
                        ConsumeValidation();
                }
                PublishHostValidation();
                return count;
            }
            catch (Exception exception)
            {
                Fault("simulation_pump_exception", exception.Message);
                // 后台固定帧须保留事实失败通知；默认同步路径保持原时点。
                if (background != null) FlushNotifications();
                return count;
            }
            finally { pumping = false; deferNotifications = false; deferredNotifications.Clear(); }
        }

        private bool RefreshWindows(bool initial)
        {
            var actual = OperationWindowService.ReadOpenWindows(session.RuleState);
            var openIds = new HashSet<string>(actual.Select(window => window.OperationWindowId), StringComparer.Ordinal);
            bool boundary = initial;
            var closedForSave = new List<string>();
            foreach (var record in windows.Values.Where(record => record.Open && !openIds.Contains(record.Descriptor.OperationWindowId)))
            { record.Open = false; record.Permitted = false; record.Available.Clear(); boundary = true; if (record.FormalForSave) closedForSave.Add(record.Descriptor.OperationWindowId); PublishPermission(record); }
            foreach (var window in actual)
            {
                string contract = OperationCommandCanonicalizer.CanonicalWindowContractDigest(window);
                if (!windows.TryGetValue(window.OperationWindowId, out var record))
                {
                    if (windows.Count >= options.MaximumRegisteredWindows) throw new InvalidOperationException("window_registration_capacity");
                    var descriptor = OperationWindowProjection.ToDescriptor(session.RuleState, window, options.SimulationEpoch, options.MembershipVersion, LastAppliedSequence, 0,
                        options.RequiredReplicaIds, OperationCommandCanonicalizer.EmptyPrefixDigest, contract);
                    replica.RegisterWindow(descriptor); sequencer?.RegisterWindow(descriptor);
                    record = new WindowRecord { Descriptor = descriptor, Open = true, Available = window.AvailablePlayerIds.OrderBy(id => id).ToList(), PermissionFence = LastAppliedSequence, FormalForSave = FormalSaveWindow(window) };
                    windows.Add(window.OperationWindowId, record); boundary = true; PublishPermission(record);
                }
                else
                {
                    if (!record.Open || window.WindowGeneration != record.Descriptor.WindowGeneration || record.Descriptor.WindowContractDigest != contract)
                        throw new InvalidOperationException("window_contract_changed");
                    var available = window.AvailablePlayerIds.OrderBy(id => id).ToList();
                    if (available.Except(record.Available).Any()) { record.Permitted = false; record.PermissionFence = LastAppliedSequence; boundary = true; }
                    if (!record.Available.SequenceEqual(available)) { record.Available = available; PublishPermission(record); }
                }
            }
            bool terminal = SaveTerminal(session.RuleState) && !saveTerminalObserved;
            saveTerminalObserved |= SaveTerminal(session.RuleState);
            bool roundAdvanced = !initial && session.RuleState.Round > lastObservedSaveRound;
            if (session.RuleState.Round > lastObservedSaveRound) lastObservedSaveRound = session.RuleState.Round;
            if (!initial) CaptureWindowSaveCandidate(closedForSave, terminal, roundAdvanced);
            return boundary || terminal || roundAdvanced;
        }

        private SimulationBoundaryDto BuildLocalBoundary(long fence, string prefix, string ruleDigest)
        {
            var boundary = new SimulationBoundaryDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion,
                GlobalFenceSequence = fence, CommandPrefixDigest = prefix, RuleStateDigestVersion = RuleStateDigestService.DigestVersion, RuleStateDigest = ruleDigest };
            foreach (var record in windows.Values.Where(record => record.Open || !record.ClosureCaptured))
            {
                var progress = replica.ReadWindowProgress(record.Descriptor.OperationWindowId);
                boundary.Windows.Add(new SimulationWindowFactDto { Window = record.Descriptor, AvailablePlayerIds = new List<int>(record.Available), IsClosed = !record.Open,
                    IsNewWindow = record.Open && record.Descriptor.OpenedAtGlobalSequence == fence,
                    RequiresPermit = record.Open && !record.Permitted && record.PermissionFence == fence,
                    FinalCommandSequence = progress.LastWindowCommandSequence, CommandCount = progress.CommandCount, WindowPrefixDigest = progress.PrefixDigest });
                if (!record.Open) record.ClosureCaptured = true;
            }
            boundary.FactDigest = OperationCommandCanonicalizer.CanonicalBoundaryDigest(boundary);
            return OperationCommandCanonicalizer.SnapshotBoundary(boundary);
        }

        private void CaptureBoundary(WindowExecutionSeal locallyVerifiedSeal = null, OrderedOperationCommandDto observedCommand = null)
        {
            long fence = LastAppliedSequence;
            if (boundaries.ContainsKey(fence)) return;
            if (boundaries.Count >= options.MaximumBoundaryFacts) throw new InvalidOperationException("boundary_capacity");
            replica.TryReadAppliedPrefix(fence, out var prefix);
            // 只在副本刚从同一个 GameSession 校验完整封口、且没有回调或后继行动的调用栈内复用。
            // 其他入口及不同前缀仍按当前状态计算，跨消息不保存这项证明。
            string ruleDigest = locallyVerifiedSeal != null && locallyVerifiedSeal.GlobalSequence == fence &&
                locallyVerifiedSeal.PrefixDigest == prefix ? locallyVerifiedSeal.RuleDigest : ComputeBoundaryRuleDigest(observedCommand);
            var boundary = BuildLocalBoundary(fence, prefix, ruleDigest);
            boundaries.Add(fence, boundary);
            CaptureBoundarySaveCheckpoint(fence);
            if (announcements.TryGetValue(fence, out var announced) && announced.FactDigest != boundary.FactDigest) { Fault("boundary_mismatch", "同前缀窗口或规则摘要不一致。"); return; }
            if (options.IsHost) { var notice = ReadBoundary(fence); Emit(() => Deliver(BoundaryProduced, notice)); }
            var localReady = new SimulationWindowReadyDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion,
                PlayerId = options.LocalPlayerId, ReplicaId = DeterministicSimulationSessionOptions.ReplicaIdForPlayer(options.LocalPlayerId),
                Boundary = ReadBoundary(fence), GlobalFenceSequence = fence, BoundaryFactDigest = boundary.FactDigest };
            if (options.IsHost) { ReceiveWindowReady(options.LocalPlayerId, localReady); TryPermit(fence); }
            else Emit(() => Deliver(WindowReadyProduced, localReady));
            if (permits.TryGetValue(fence, out var permit)) ApplyPermit(permit);
        }

        public bool ReceiveBoundary(SimulationBoundaryDto boundary)
        {
            if (OnBackgroundMainThread)
            {
                if (boundary == null || !Identity(boundary.GameId, boundary.SimulationEpoch, boundary.MembershipVersion)) return false;
                try { var owned = OperationCommandCanonicalizer.SnapshotBoundary(boundary); PostBackground(() => ReceiveBoundary(owned)); return !IsStopped; }
                catch (Exception exception) { BackgroundMainFault("boundary_invalid", exception.Message); return false; }
            }
            if (!begun || stopped || options.IsHost || boundary == null || !Identity(boundary.GameId, boundary.SimulationEpoch, boundary.MembershipVersion)) return false;
            try
            {
                var owned = OperationCommandCanonicalizer.SnapshotBoundary(boundary); long fence = owned.GlobalFenceSequence;
                if (announcements.TryGetValue(fence, out var previous) && previous.FactDigest != owned.FactDigest) { Fault("boundary_conflict", "同前缀边界广播冲突。"); return false; }
                if (!announcements.ContainsKey(fence)) { if (announcements.Count >= options.MaximumBoundaryFacts) throw new InvalidOperationException("boundary_capacity"); announcements.Add(fence, owned); }
                if (fence > LastAppliedSequence) { RequestMissing(LastAppliedSequence + 1); return true; }
                if (!boundaries.ContainsKey(fence))
                { if (fence != LastAppliedSequence) { Fault("boundary_history_missing", "已越过边界但无原前缀快照，禁止改用当前状态。"); return false; } CaptureBoundary(); }
                if (boundaries[fence].FactDigest != owned.FactDigest) { Fault("boundary_mismatch", "同前缀窗口或规则摘要不一致。"); return false; }
                var readyNotice = new SimulationWindowReadyDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion,
                    PlayerId = options.LocalPlayerId, ReplicaId = DeterministicSimulationSessionOptions.ReplicaIdForPlayer(options.LocalPlayerId),
                    Boundary = ReadBoundary(fence), GlobalFenceSequence = fence, BoundaryFactDigest = boundaries[fence].FactDigest };
                Emit(() => Deliver(WindowReadyProduced, readyNotice)); return true;
            }
            catch (Exception exception) { Fault("boundary_invalid", exception.Message); return false; }
        }

        public bool ReceiveWindowReady(int verifiedSourcePlayerId, SimulationWindowReadyDto value)
        {
            if (OnBackgroundMainThread)
            {
                if (value == null || !Identity(value.GameId, value.SimulationEpoch, value.MembershipVersion)) return false;
                try
                {
                    var owned = new SimulationWindowReadyDto
                    {
                        ProtocolVersion = value.ProtocolVersion, GameId = value.GameId, SimulationEpoch = value.SimulationEpoch,
                        MembershipVersion = value.MembershipVersion, PlayerId = value.PlayerId, ReplicaId = value.ReplicaId,
                        Boundary = value.Boundary == null ? null : OperationCommandCanonicalizer.SnapshotBoundary(value.Boundary),
                        GlobalFenceSequence = value.GlobalFenceSequence, BoundaryFactDigest = value.BoundaryFactDigest
                    };
                    PostBackground(() => ReceiveWindowReady(verifiedSourcePlayerId, owned)); return !IsStopped;
                }
                catch (Exception exception) { BackgroundMainFault("ready_invalid", exception.Message); return false; }
            }
            if (!begun || stopped || !options.IsHost || value == null || value.ProtocolVersion != OperationCommandProtocol.Version || !Identity(value.GameId, value.SimulationEpoch, value.MembershipVersion) ||
                verifiedSourcePlayerId != value.PlayerId || !options.FrozenPlayerIds.Contains(value.PlayerId) || value.ReplicaId != DeterministicSimulationSessionOptions.ReplicaIdForPlayer(value.PlayerId)) return false;
            try
            {
                long fence;
                string factDigest;
                if (value.Boundary != null)
                {
                    var fact = OperationCommandCanonicalizer.SnapshotBoundary(value.Boundary);
                    if (!Identity(fact.GameId, fact.SimulationEpoch, fact.MembershipVersion) || fact.GlobalFenceSequence > LastSequencedSequence) return false;
                    fence = fact.GlobalFenceSequence;
                    factDigest = fact.FactDigest;
                }
                else
                {
                    if (string.IsNullOrEmpty(value.BoundaryFactDigest) || value.GlobalFenceSequence < options.CheckpointGlobalSequence || value.GlobalFenceSequence > LastSequencedSequence) return false;
                    fence = value.GlobalFenceSequence;
                    factDigest = OperationCommandCanonicalizer.NormalizeDigest(value.BoundaryFactDigest);
                }
                if (permits.TryGetValue(fence, out var existingPermit))
                {
                    if (existingPermit.Boundary.FactDigest != factDigest) { Fault("ready_rule_mismatch", "规定副本的准确前缀规则摘要或窗口尾号不一致。"); return false; }
                    return true;
                }
                if (!ready.TryGetValue(fence, out var group))
                { if (ready.Count >= options.MaximumBoundaryFacts) throw new InvalidOperationException("ready_capacity"); group = new Dictionary<string, string>(StringComparer.Ordinal); ready.Add(fence, group); }
                if (group.TryGetValue(value.ReplicaId, out var previous) && previous != factDigest) { Fault("ready_conflict", "同副本同前缀就绪载荷冲突。"); return false; }
                group[value.ReplicaId] = factDigest; TryPermit(fence); return !stopped;
            }
            catch (Exception exception) { Fault("ready_invalid", exception.Message); return false; }
        }

        private void TryPermit(long fence)
        {
            if (!options.IsHost || stopped || recoveryFrozen || permits.ContainsKey(fence) || LastAppliedSequence < fence || !boundaries.TryGetValue(fence, out var boundary) || !ready.TryGetValue(fence, out var group)) return;
            foreach (var pair in group) if (pair.Value != boundary.FactDigest) { Fault("ready_rule_mismatch", "规定副本的准确前缀规则摘要或窗口尾号不一致。"); return; }
            if (!options.RequiredReplicaIds.All(group.ContainsKey)) return;
            if (validatedThrough < fence || !replica.TryReadAppliedPrefix(fence, out var hostPrefix) || hostPrefix != boundary.CommandPrefixDigest) return;
            foreach (var fact in boundary.Windows.Where(fact => fact.IsClosed))
            {
                var accepted = sequencer.ReadWindowProgress(fact.Window.OperationWindowId);
                if (accepted.LastWindowCommandSequence != fact.FinalCommandSequence || accepted.CommandCount != fact.CommandCount || accepted.PrefixDigest != fact.WindowPrefixDigest)
                { Fault("closed_window_tail_conflict", "窗口关闭前缀后仍存在已接受尾段，不能放行后继。"); return; }
            }
            var permit = new SimulationWindowPermitDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion,
                Boundary = ReadBoundary(fence), HostValidatedThroughSequence = fence, HostValidationPrefixDigest = hostPrefix,
                ReadyReplicaIds = options.RequiredReplicaIds.OrderBy(id => id, StringComparer.Ordinal).ToList() };
            permits.Add(fence, permit); ready.Remove(fence); AdvancePermittedSaveCheckpoint(fence); PublishWindowSavePoints(); ApplyPermit(permit); var notice = ClonePermit(permit); Emit(() => Deliver(WindowPermitProduced, notice));
            TryGrantWindowExecution(permit);
        }

        public bool ReceiveWindowPermit(SimulationWindowPermitDto permit)
        {
            if (OnBackgroundMainThread)
            {
                if (permit == null || permit.ProtocolVersion != OperationCommandProtocol.Version || !Identity(permit.GameId, permit.SimulationEpoch, permit.MembershipVersion)) return false;
                try { var owned = ClonePermit(permit); PostBackground(() => ReceiveWindowPermit(owned)); return !IsStopped; }
                catch (Exception exception) { BackgroundMainFault("permit_invalid", exception.Message); return false; }
            }
            if (!begun || stopped || options.IsHost || permit == null || permit.ProtocolVersion != OperationCommandProtocol.Version || !Identity(permit.GameId, permit.SimulationEpoch, permit.MembershipVersion)) return false;
            try
            {
                var owned = ClonePermit(permit);
                if (!Identity(owned.Boundary.GameId, owned.Boundary.SimulationEpoch, owned.Boundary.MembershipVersion)) return false;
                if (owned.HostValidatedThroughSequence != owned.Boundary.GlobalFenceSequence || owned.HostValidationPrefixDigest != owned.Boundary.CommandPrefixDigest)
                    throw new ArgumentException("permit_host_prefix_mismatch");
                if (owned.ReadyReplicaIds == null || !owned.ReadyReplicaIds.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(options.RequiredReplicaIds.OrderBy(id => id, StringComparer.Ordinal))) throw new ArgumentException("permit_replicas_mismatch");
                long fence = owned.Boundary.GlobalFenceSequence;
                if (permits.TryGetValue(fence, out var previous) && previous.Boundary.FactDigest != owned.Boundary.FactDigest) throw new ArgumentException("permit_conflict");
                if (!permits.ContainsKey(fence)) { if (permits.Count >= options.MaximumBoundaryFacts) throw new InvalidOperationException("permit_capacity"); permits.Add(fence, owned); }
                if (!boundaries.ContainsKey(fence)) return ReceiveBoundary(owned.Boundary);
                return ApplyPermit(owned);
            }
            catch (Exception exception) { Fault("permit_invalid", exception.Message); return false; }
        }

        private bool ApplyPermit(SimulationWindowPermitDto permit)
        {
            long fence = permit.Boundary.GlobalFenceSequence;
            if (!boundaries.TryGetValue(fence, out var boundary) || boundary.FactDigest != permit.Boundary.FactDigest) { Fault("permit_boundary_mismatch", "许可未绑定本地保存的同前缀事实。"); return false; }
            if (!options.IsHost) { AdvancePermittedSaveCheckpoint(fence); PublishWindowSavePoints(); }
            foreach (var fact in boundary.Windows.Where(fact => fact.RequiresPermit && !fact.IsClosed))
                if (windows.TryGetValue(fact.Window.OperationWindowId, out var record) && record.Open && record.PermissionFence == fence)
                { record.Permitted = true; PublishPermission(record); }
            return true;
        }

        public bool ReceiveValidationPrefix(CommandValidationPrefixDto prefix)
        {
            if (OnBackgroundMainThread)
            {
                if (prefix == null || !Identity(prefix.GameId, prefix.SimulationEpoch, prefix.MembershipVersion)) return false;
                try { var owned = SimulationPublishedSnapshot.CopyValidation(prefix); PostBackground(() => ReceiveValidationPrefix(owned)); return !IsStopped; }
                catch (Exception exception) { BackgroundMainFault("validation_invalid", exception.Message); return false; }
            }
            if (!begun || stopped || options.IsHost || prefix == null || !Identity(prefix.GameId, prefix.SimulationEpoch, prefix.MembershipVersion)) return false;
            try
            {
                if (prefix.ProtocolVersion != OperationCommandProtocol.Version || prefix.DigestVersion != OperationCommandCanonicalizer.DigestVersion || prefix.ValidatedThroughSequence < options.CheckpointGlobalSequence ||
                    prefix.Outcomes == null || prefix.Outcomes.Count > options.MaximumLogCommands) throw new ArgumentException("validation_invalid");
                OperationCommandCanonicalizer.NormalizeDigest(prefix.PrefixDigest);
                var owned = new CommandValidationPrefixDto { GameId = prefix.GameId, SimulationEpoch = prefix.SimulationEpoch, MembershipVersion = prefix.MembershipVersion,
                    ValidatedThroughSequence = prefix.ValidatedThroughSequence, PrefixDigest = prefix.PrefixDigest, Outcomes = prefix.Outcomes.Select(OperationCommandCanonicalizer.SnapshotOutcome).ToList() };
                if (validations.TryGetValue(owned.ValidatedThroughSequence, out var previous) && (previous.PrefixDigest != owned.PrefixDigest || !SameOutcomes(previous.Outcomes, owned.Outcomes))) throw new ArgumentException("validation_conflict");
                if (owned.ValidatedThroughSequence <= validatedThrough) return VerifyValidation(owned, false);
                if (!validations.ContainsKey(owned.ValidatedThroughSequence)) { if (validations.Count >= options.MaximumLogCommands) throw new InvalidOperationException("validation_capacity"); validations.Add(owned.ValidatedThroughSequence, owned); }
                ConsumeValidation(); return !stopped;
            }
            catch (Exception exception) { Fault("validation_invalid", exception.Message); return false; }
        }

        private void ConsumeValidation()
        {
            if (options.IsHost || stopped) return;
            foreach (var pair in validations.Where(pair => pair.Key <= LastAppliedSequence).ToList())
            {
                if (!VerifyValidation(pair.Value, true)) return;
                validations.Remove(pair.Key);
            }
        }

        private bool VerifyValidation(CommandValidationPrefixDto value, bool advance)
        {
            if (!replica.TryReadAppliedPrefix(value.ValidatedThroughSequence, out var digest) || digest != value.PrefixDigest) { Fault("validation_prefix_mismatch", "Host核验前缀与本地实际执行日志不一致。"); return false; }
            long previous = -1;
            foreach (var outcome in value.Outcomes)
            {
                var command = replica.GetAppliedCommand(outcome.GlobalCommandSequence); var result = replica.GetAppliedRuleResult(outcome.GlobalCommandSequence);
                if (outcome.GlobalCommandSequence <= previous || outcome.GlobalCommandSequence > value.ValidatedThroughSequence || command == null || result == null ||
                    command.Command.CommandId != outcome.CommandId || command.Command.PlayerId != outcome.PlayerId || command.OperationWindowId != outcome.OperationWindowId ||
                    command.WindowCommandSequence != outcome.WindowCommandSequence || outcome.Succeeded != result.Succeeded || outcome.ErrorCode != result.Validation.ErrorCode || outcome.Reason != result.Validation.Reason)
                { Fault("validation_outcome_mismatch", "Host核验结果没有对应本地原提交结果。"); return false; }
                if (!replica.TryReadAppliedStateRevision(outcome.GlobalCommandSequence, out int localRevision) || localRevision != outcome.StateRevision)
                { Fault("validation_revision_mismatch", "核验结果版本不一致。"); return false; }
                previous = outcome.GlobalCommandSequence;
            }
            if (advance && value.ValidatedThroughSequence > validatedThrough) { validatedThrough = value.ValidatedThroughSequence; Emit(() => Deliver(CommandValidationPrefixAdvanced, value)); }
            return true;
        }

        private static bool SameOutcomes(List<OperationCommandOutcomeDto> left, List<OperationCommandOutcomeDto> right) =>
            left.Count == right.Count && left.Zip(right, (a, b) => a.CommandId == b.CommandId && a.PlayerId == b.PlayerId && a.GlobalCommandSequence == b.GlobalCommandSequence &&
                a.OperationWindowId == b.OperationWindowId && a.WindowCommandSequence == b.WindowCommandSequence && a.Succeeded == b.Succeeded && a.ErrorCode == b.ErrorCode && a.Reason == b.Reason && a.StateRevision == b.StateRevision).All(equal => equal);

        public OperationCommandRangeDto ReadMissingRange(long fromSequence, int maximumCount)
        { if (sequencer == null) throw new InvalidOperationException("simulation_not_host"); return sequencer.ReadRange(fromSequence, maximumCount); }

        public SimulationBoundaryDto ReadBoundary(long fenceSequence) => OnBackgroundMainThread ? visibleBackground?.ReadBoundary(fenceSequence) : boundaries.TryGetValue(fenceSequence, out var boundary) ? OperationCommandCanonicalizer.SnapshotBoundary(boundary) : null;
        public IReadOnlyList<SimulationWindowPermissionDto> ReadWindowPermissions() => OnBackgroundMainThread ? TryReadPublishedSnapshot(out var snapshot) ? snapshot.ReadWindowPermissions() : new List<SimulationWindowPermissionDto>().AsReadOnly() : windows.Values.Select(Permission).ToList().AsReadOnly();
        public IReadOnlyList<OrderedOperationCommandDto> ReadPendingTail() => OnBackgroundMainThread ? ReadBackgroundPendingTail() :
            queue.Values.Concat(ReadUnconfirmedWindowTail()).GroupBy(c => c.GlobalCommandSequence).Select(g => OperationCommandCanonicalizer.SnapshotOrdered(g.First())).OrderBy(c => c.GlobalCommandSequence).ToList().AsReadOnly();
        public OperationCommandProposalDto ReadPendingLocalProposal() => OnBackgroundMainThread ? backgroundPendingLocal == null ? null : OperationCommandCanonicalizer.SnapshotProposal(backgroundPendingLocal) : pendingLocal == null ? null : OperationCommandCanonicalizer.SnapshotProposal(pendingLocal);
        public CommandValidationPrefixDto ReadLocalValidationPrefix() => OnBackgroundMainThread ? visibleBackground?.ReadLocalValidationPrefix() : options.IsHost ? replica.CreateValidationPrefix(0, validatedThrough) : replica.CreateValidationPrefix();
        public bool IsBoundaryPermitted(long fence) => OnBackgroundMainThread ? visibleBackground?.IsBoundaryPermitted(fence) == true && !IsStopped : !stopped && boundaries.TryGetValue(fence, out var boundary) && permits.TryGetValue(fence, out var permit) && boundary.FactDigest == permit.Boundary.FactDigest;
        public SimulationProtocolFaultDto LastFault => OnBackgroundMainThread ? SimulationPublishedSnapshot.CopyFault(backgroundMainFault) ?? background.Latest?.ReadFault() : CloneFault(lastFault);
        public void BeginConfirmedRecovery()
        {
            if (OnBackgroundMainThread) { backgroundRecoveryRequested = true; RetirePendingAdmissions("原会话进入确认前缀恢复，原等待提案未获准入。"); PostBackground(BeginConfirmedRecovery); return; }
            if (recoveryFrozen) return; recoveryFrozen = true; foreach (var record in windows.Values.Where(record => record.Open)) PublishPermission(record);
        }

        private void CaptureConfirmedFacts(string commandId)
        {
            if (!options.IsHost) return;
            var point = confirmedPoint;
            if (commandId != null && !session.TryReadCommittedRecoveryPoint(commandId, out point)) throw new InvalidOperationException("confirmed_capture_missing");
            if (point == null) throw new InvalidOperationException("confirmed_capture_missing");
            var facts = new List<SimulationWindowFactDto>();
            foreach (var record in windows.Values)
            {
                var progress = replica.ReadWindowProgress(record.Descriptor.OperationWindowId);
                facts.Add(OperationCommandCanonicalizer.SnapshotRecoveryWindow(new SimulationWindowFactDto {
                    Window = record.Descriptor, AvailablePlayerIds = new List<int>(record.Available), IsClosed = !record.Open,
                    FinalCommandSequence = progress.LastWindowCommandSequence, CommandCount = progress.CommandCount, WindowPrefixDigest = progress.PrefixDigest }));
            }
            confirmedPoint = point; confirmedWindows = facts;
        }

        public bool TryCreateConfirmedRecoveryCheckpoint(long expectedConfirmedSequence, long targetEpoch,
            out SimulationRecoveryCheckpointDto checkpoint, out SimulationRecoveryResultDto result)
        {
            if (OnBackgroundMainThread) { checkpoint = null; result = new SimulationRecoveryResultDto { ErrorCode = "recovery_requires_published_snapshot", Reason = "联机恢复请异步准备固定检查点。" }; return false; }
            return TryExportCheckpoint(expectedConfirmedSequence, targetEpoch, true, out checkpoint, out result);
        }

        /// <summary>只在所有已接收命令均确认且没有执行中的提交时捕获；存档不会冻结或改动在线模拟。</summary>
        public bool TryCreateSaveCheckpoint(out SimulationRecoveryCheckpointDto checkpoint, out SimulationRecoveryResultDto result)
        {
            if (OnBackgroundMainThread) { checkpoint = null; result = new SimulationRecoveryResultDto { ErrorCode = "save_requires_published_snapshot", Reason = "联机保存请异步准备固定确认点。" }; return false; }
            if (stopped || requiresRecovery || recoveryFrozen || pendingLocal != null || queue.Count != 0 ||
                LastAppliedSequence != validatedThrough || LastSequencedSequence != validatedThrough)
            {
                checkpoint = null;
                result = new SimulationRecoveryResultDto { ErrorCode = "save_confirmation_pending", Reason = "请等待当前命令完成规则确认后保存。" };
                return false;
            }
            return TryExportCheckpoint(validatedThrough, options.SimulationEpoch + 1, false, out checkpoint, out result);
        }

        /// <summary>联机通用存档点（Host/Client 均可用）：若当前未全确认则回退至最近全员许可确认点。</summary>
        public bool TryCreateOnlineSaveCheckpoint(out SimulationRecoveryCheckpointDto checkpoint, out SimulationRecoveryResultDto result)
        {
            if (OnBackgroundMainThread) { checkpoint = null; result = new SimulationRecoveryResultDto { ErrorCode = "save_requires_published_snapshot", Reason = "联机保存请异步准备固定确认点。" }; return false; }
            if (options.IsHost && TryCreateSaveCheckpoint(out checkpoint, out result)) return true;
            if (stopped || requiresRecovery || recoveryFrozen || !begun || latestPermittedSaveCheckpoint == null)
            {
                checkpoint = null;
                result = new SimulationRecoveryResultDto { ErrorCode = "save_confirmation_pending", Reason = "当前尚无全员确认检查点。" };
                return false;
            }
            try
            {
                checkpoint = latestPermittedSaveCheckpoint.CreateAsync(options.SimulationEpoch + 1).GetAwaiter().GetResult();
                result = new SimulationRecoveryResultDto { Succeeded = true, CheckpointId = checkpoint.Baseline.CheckpointId };
                return true;
            }
            catch (Exception ex)
            {
                checkpoint = null;
                result = new SimulationRecoveryResultDto { ErrorCode = "confirmed_checkpoint_export_failed", Reason = ex.Message };
                return false;
            }
        }

        private bool TryExportCheckpoint(long expectedConfirmedSequence, long targetEpoch, bool requireFrozen,
            out SimulationRecoveryCheckpointDto checkpoint, out SimulationRecoveryResultDto result)
        {
            checkpoint = null; result = new SimulationRecoveryResultDto();
            try
            {
                if (!options.IsHost || requireFrozen && !recoveryFrozen || pumping || !begun) throw new InvalidOperationException("recovery_not_frozen_host");
                if (!stopped && queue.Count != 0) throw new InvalidOperationException("recovery_original_queue_pending");
                if (expectedConfirmedSequence != validatedThrough || confirmedPoint == null || confirmedWindows == null) throw new InvalidOperationException("checkpoint_not_retained");
                if (options.SimulationEpoch >= long.MaxValue || targetEpoch != options.SimulationEpoch + 1) throw new ArgumentException("recovery_epoch_invalid");
                var exported = session.ExportConfirmedRecoveryPoint(confirmedPoint);
                var prefix = replica.CreateValidationPrefix(0, validatedThrough);
                var baseline = new SimulationRecoveryBaselineDto { GameId = options.GameId, SourceSimulationEpoch = options.SimulationEpoch,
                    SimulationEpoch = targetEpoch, MembershipVersion = options.MembershipVersion, ConfirmedGlobalSequence = validatedThrough,
                    CommandPrefixDigest = prefix.PrefixDigest, ContentPackHash = options.ContentPackHash, RuleDigestVersion = RuleStateDigestService.DigestVersion,
                    RuleStateDigest = RuleStateDigestService.Compute(exported.Archive.Snapshot.State), FrozenPlayerIds = new List<int>(options.FrozenPlayerIds),
                    RequiredReplicaIds = new List<string>(options.RequiredReplicaIds), ConfirmedCommands = replica.ReadConfirmedReceipts(validatedThrough) };
                foreach (int player in options.FrozenPlayerIds) baseline.NextSubmissionSequences.Add(player, 1);
                foreach (var receipt in baseline.ConfirmedCommands) baseline.NextSubmissionSequences[receipt.Outcome.PlayerId] = receipt.ClientSubmissionSequence + 1;
                foreach (var source in confirmedWindows)
                {
                    var fact = OperationCommandCanonicalizer.SnapshotRecoveryWindow(source); fact.Window.SimulationEpoch = targetEpoch;
                    fact.Window.BaseWindowSequence = fact.FinalCommandSequence; fact.Window.PrefixDigest = fact.WindowPrefixDigest;
                    fact.IsNewWindow = false; fact.RequiresPermit = !fact.IsClosed; baseline.Windows.Add(fact);
                }
                baseline.MetadataDigest = OperationCommandCanonicalizer.CanonicalRecoveryMetadataDigest(baseline);
                baseline.CheckpointId = OperationCommandCanonicalizer.RecoveryCheckpointId(baseline);
                var target = options.Snapshot(); target.SimulationEpoch = targetEpoch; target.CheckpointGlobalSequence = validatedThrough; target.CheckpointPrefixDigest = baseline.CommandPrefixDigest;
                OperationCommandCanonicalizer.ValidateRecoveryBaseline(target, baseline, exported.Archive.Snapshot.State);
                checkpoint = new SimulationRecoveryCheckpointDto { Baseline = baseline, Archive = exported.Archive, Continuation = exported.Continuation };
                result.Succeeded = true; result.CheckpointId = baseline.CheckpointId; return true;
            }
            catch (Exception exception) { result.ErrorCode = exception.Message == "checkpoint_not_retained" ? "checkpoint_not_retained" : "confirmed_checkpoint_export_failed"; result.Reason = exception.Message; return false; }
        }

        // 仅全员 Installed 后调用；生产失败保留停止态，不能靠安装跳过失败尾段。
        public void CompleteConfirmedRecovery(bool resumeAllowed)
        {
            if (OnBackgroundMainThread) { backgroundCompleteRequested = true; PostBackground(() => CompleteConfirmedRecovery(resumeAllowed)); return; }
            if (!recoveryFrozen) return;
            confirmedPoint = session.EnableConfirmedRecoveryCapture();
            if (options.IsHost) CaptureConfirmedFacts(null);
            if (!resumeAllowed) { stopped = requiresRecovery = true; return; }
            recoveryFrozen = false;
            CaptureBoundary();
            CaptureBoundarySaveCheckpoint(options.CheckpointGlobalSequence);
            if (latestPermittedSaveCheckpoint == null && pendingBoundaryCheckpoints.TryGetValue(options.CheckpointGlobalSequence, out var resumedCheckpoint))
                latestPermittedSaveCheckpoint = resumedCheckpoint;
        }
        public void Stop() { if (background != null) { RequestStop(); return; } stopped = true; }
        public void PeerDisconnected(int playerId)
        {
            if (OnBackgroundMainThread) { PostBackground(() => PeerDisconnected(playerId)); return; }
            if (!options.IsHost || stopped || !options.FrozenPlayerIds.Contains(playerId)) return;
            if (windowExecution != null)
            {
                windowExecution.SetConnected(false);
                Fault("window_execution_peer_disconnected", "窗口未汇合时规定副本断线，保留未确认尾巴并等待明确恢复。"); return;
            }
            string id = DeterministicSimulationSessionOptions.ReplicaIdForPlayer(playerId);
            foreach (var group in ready.Values) group.Remove(id);
        }
        public void ReceiveRemoteFault(SimulationProtocolFaultDto fault)
        {
            if (OnBackgroundMainThread) { var owned = SimulationPublishedSnapshot.CopyFault(fault); PostBackground(() => ReceiveRemoteFault(owned)); return; }
            if (!stopped && fault != null && fault.ProtocolVersion == OperationCommandProtocol.Version && Identity(fault.GameId, fault.SimulationEpoch, fault.MembershipVersion)) Fault(fault.FaultCode, fault.Diagnostic, null, null, fault);
        }

        private bool Identity(string gameId, long epoch, int membership) => gameId == options.GameId && epoch == options.SimulationEpoch && membership == options.MembershipVersion;
        private SimulationWindowPermissionDto Permission(WindowRecord record) => new SimulationWindowPermissionDto { Window = OperationCommandCanonicalizer.SnapshotWindow(record.Descriptor, options.GameId, options.SimulationEpoch, options.MembershipVersion),
            AvailablePlayerIds = new List<int>(record.Available), IsOpen = record.Open, IsPermitted = record.Permitted && !stopped && !recoveryFrozen,
            CanSubmitForLocalPlayer = record.Open && record.Permitted && !stopped && !recoveryFrozen &&
                ReadWindowExecutionFrame()?.BlocksSubmission != true && record.Available.Contains(options.LocalPlayerId), GlobalFenceSequence = record.PermissionFence };
        private void PublishPermission(WindowRecord record) { windowPermissionVersion++; var notice = Permission(record); Emit(() => Deliver(OperationWindowPermissionChanged, notice)); }
        private void Emit(Action notification)
        { if (deferNotifications) deferredNotifications.Add(notification); else if (background != null && background.IsWorkerThread) background.AddNotification(notification); else notification(); }
        private void FlushNotifications()
        { var notifications = deferredNotifications.ToArray(); deferredNotifications.Clear(); deferNotifications = false; foreach (var notification in notifications) Emit(notification); }
        private SimulationWindowPermitDto ClonePermit(SimulationWindowPermitDto value) => new SimulationWindowPermitDto { ProtocolVersion = value.ProtocolVersion, GameId = value.GameId, SimulationEpoch = value.SimulationEpoch,
            MembershipVersion = value.MembershipVersion, Boundary = OperationCommandCanonicalizer.SnapshotBoundary(value.Boundary), HostValidatedThroughSequence = value.HostValidatedThroughSequence,
            HostValidationPrefixDigest = value.HostValidationPrefixDigest, ReadyReplicaIds = value.ReadyReplicaIds == null ? null : new List<string>(value.ReadyReplicaIds) };
        private void RequestMissing(long from)
        { var notice = new SimulationMissingRangeRequestDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion, FromSequence = from }; Emit(() => Deliver(MissingRangeRequested, notice)); }
        private OperationCommandReplicaResult Reply(OperationReplicaStatus status, string code) => new OperationCommandReplicaResult { Status = status, ErrorCode = code, ExpectedGlobalSequence = LastAppliedSequence + 1 };
        private OperationCommandReplicaResult FaultReply(string code, string reason, OrderedOperationCommandDto command) { Fault(code, reason, command); return Reply(OperationReplicaStatus.Stopped, code); }
        private void Fault(string code, string reason, OrderedOperationCommandDto command = null, CommandResult result = null, SimulationProtocolFaultDto remote = null)
        {
            if (stopped) return;
            stopped = requiresRecovery = true;
            PublishHostValidation();
            lastFault = CloneFault(remote) ?? new SimulationProtocolFaultDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion,
                FaultCode = code, Diagnostic = reason, FailureGlobalSequence = command?.GlobalCommandSequence ?? 0, Command = command?.Command,
                ErrorCode = result?.Validation?.ErrorCode ?? CommandErrorCode.UnknownCommand, LocalRuleResult = result, RequiresRecovery = true };
            lastFault.Command = CloneCommand(lastFault.Command); lastFault.RequiresRecovery = true;
            foreach (var record in windows.Values.Where(record => record.Open)) PublishPermission(record);
            var faultNotice = CloneFault(lastFault); if (background != null) faultNotice = SimulationPublishedSnapshot.CopyFault(faultNotice);
            Emit(() => Deliver(SimulationProtocolFaulted, faultNotice));
        }

        private static GameCommandDto CloneCommand(GameCommandDto value) => value == null ? null : new GameCommandDto { CommandId = value.CommandId, Kind = value.Kind, PlayerId = value.PlayerId,
            SourceId = value.SourceId, TargetId = value.TargetId, OptionIds = value.OptionIds == null ? null : new List<string>(value.OptionIds),
            Parameters = value.Parameters == null ? null : value.Parameters.Select(parameter => parameter == null ? null : new GameCommandParameterDto { Key = parameter.Key, Value = parameter.Value }).ToList() };
        private static SimulationProtocolFaultDto CloneFault(SimulationProtocolFaultDto value) => value == null ? null : new SimulationProtocolFaultDto {
            ProtocolVersion = value.ProtocolVersion, GameId = value.GameId, SimulationEpoch = value.SimulationEpoch, MembershipVersion = value.MembershipVersion,
            FaultCode = value.FaultCode, Diagnostic = value.Diagnostic, FailureGlobalSequence = value.FailureGlobalSequence, Command = CloneCommand(value.Command),
            ErrorCode = value.ErrorCode, RequiresRecovery = value.RequiresRecovery, LocalRuleResult = value.LocalRuleResult };

        private void PublishHostValidation()
        {
            if (!options.IsHost || validatedThrough <= publishedValidation) return;
            using var validationSample = new ProtocolExecutionSample(session.ExecutionTimings, "pump.validation");
            var prefix = replica.CreateValidationPrefix(publishedValidation, validatedThrough); publishedValidation = validatedThrough;
            Emit(() => Deliver(CommandValidationPrefixAdvanced, prefix));
        }

        private string ComputeBoundaryRuleDigest(OrderedOperationCommandDto observedCommand)
        {
            using var timing = observedCommand == null ? default : BeginWaitStage("pump.boundary_rule_digest", observedCommand);
            using (new ProtocolExecutionSample(session.ExecutionTimings, "boundary.digest"))
            {
                if (observedCommand != null && System.Threading.Volatile.Read(ref waitStageObserver) != null)
                {
                    string digest = session.ReadRuleDigest(true, out bool computed, out long ticks, out long bytes);
                    if (!computed)
                    {
                        RecordWaitStage("pump.boundary_digest_reused", "sample", observedCommand.Command?.CommandId, observedCommand.GlobalCommandSequence, 0, 0);
                        return digest;
                    }
                    RecordWaitStage("pump.boundary_hash", "sample", observedCommand.Command?.CommandId, observedCommand.GlobalCommandSequence, ticks, bytes);
#if UNITY_ANDROID && ENABLE_IL2CPP && !UNITY_EDITOR
                    if (RuleStateDigestService.LastTimedHashUsedAndroid)
                        RecordWaitStage("pump.android_sha256", "sample", observedCommand.Command?.CommandId, observedCommand.GlobalCommandSequence, ticks, bytes);
#endif
                    return digest;
                }
                return session.ReadRuleDigest();
            }
        }
    }
}
