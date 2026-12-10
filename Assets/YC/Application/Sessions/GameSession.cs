using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Commands;
using YC.Domain.Events;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.SpecialActions;
using YC.Domain.State;
using YC.Domain.Rules;
using YC.Domain.Maps;
using YC.Domain.Scoring;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace YC.Application.Sessions
{
    public sealed partial class GameSession
    {
        private readonly List<IGameCommandHandler> commandHandlers = new List<IGameCommandHandler>();
        private PendingActionLog pendingActionLog;
        private Action<string, long> handlerTimingRecorder;
        private ISettlementProjectionProvider settlementProjectionProvider;
        private int orderedRequestContractVersion;
        internal void ConfigureOrderedRequestContractValidation(int version)
        {
            EnsureExecutionOwner();
            if (!HasBackgroundExecutionOwner || version != 0 && version != InteractionRequestValidity.ContractVersion)
                throw new InvalidOperationException("ordered_request_contract_configuration_invalid");
            orderedRequestContractVersion = version;
        }
        private EffectRegistry PaymentProjectionRegistry =>
            (commandHandlers.Find(handler => handler is IPreparedActionConfirmationProvider provider && provider.PaymentRegistry != null)
                as IPreparedActionConfirmationProvider)?.PaymentRegistry;

        // 页面按需查询；只返回公开数字，不能持久化或推动最终计分。
        public RegionControlPreview QueryRegionControlPreview(int playerId, string gameId, string contentHash,
            int stateRevision, EffectRegistry registry)
        {
            EnsureExecutionOwner();
            var state = RuleState;
            if (playerId <= 0 || state.FindPlayer(playerId) == null || registry == null ||
                state.GameId != gameId || state.ContentPackHash != contentHash || registry.ContentPackHash != contentHash ||
                state.EffectRuntime == null || state.EffectRuntime.StateRevision != stateRevision) return null;
            var map = new MapQueryService(StaticMapDefinitions.Resolve(state.MapId));
            var preview = RegionInformationQuery.CreatePreview(PrepareQueryInput(state), map, registry);
            return RuleState.EffectRuntime.StateRevision == stateRevision ? preview : null;
        }

        public GameStateView ProjectFor(GameStateViewer viewer)
        {
            if (IsBackgroundReader)
            {
                if (viewer.Role != GameStateViewerRole.Player || viewer.PlayerId != backgroundPlayerId || View == null)
                    throw new InvalidOperationException("published_view_not_ready_or_wrong_viewer");
                return GameStateCloneService.DeepClone(View);
            }
            return Project(State, viewer);
        }

        internal GameStateView ProjectForPublication(GameStateViewer viewer, GameState detachedUiState)
        {
            if (detachedUiState == null) return Project(State, viewer);
            // 非内置投影提供者可以保留传入对象，单独隔离，不把它的输入交给展示端口。
            var projectionInput = settlementProjectionProvider != null &&
                !(settlementProjectionProvider is YC.Application.Interactions.InvokeSettlementOptionCommandHandler)
                ? GameStateCloneService.DeepClone(detachedUiState) : detachedUiState;
            return Project(projectionInput, viewer);
        }

        private GameStateView Project(GameState input, GameStateViewer viewer)
        {
            // 本次同步只读投影内的多个来源查询共享公共Lua事实；退出即释放，
            // 不跨命令、帧或工作副本缓存规则响应和可变状态。
            using var queryScope = ReadOnlyStateQueryScope.Begin(input);
            return GameStateViewProjector.Project(input, viewer, settlementProjectionProvider?.GetSettlementOptions(input, viewer),
                settlementProjectionProvider?.GetAbilityActions(input, viewer), PaymentProjectionRegistry);
        }

        /// <summary>为私密传输构造单个玩家视图；传输层仍须认证连接和席位。</summary>
        public GameStateView ProjectForPlayerWithContent(int playerId, EffectRegistry registry)
        {
            EnsureExecutionOwner();
            var state = State;
            if (playerId <= 0 || state.FindPlayer(playerId) == null || registry == null ||
                string.IsNullOrEmpty(state.ContentPackHash) || registry.ContentPackHash != state.ContentPackHash)
                throw new InvalidOperationException("private_view_content_or_player_invalid");
            if (state.SetupRecipe?.Preparation?.Enterprise != null)
            {
                var ids = state.ContentDefinitions?.EnterpriseDefinitionIds;
                if (ids == null || ids.Count == 0 || ids.Any(id => {
                    var definition = registry.EnterpriseDefinitions?.FindEnterprise(id);
                    return definition == null || string.IsNullOrWhiteSpace(definition.DisplayNameKey);
                })) throw new InvalidOperationException("private_view_enterprise_catalog_incomplete");
            }
            var viewer = GameStateViewer.Player(playerId);
            using var queryScope = ReadOnlyStateQueryScope.Begin(state);
            return GameStateViewProjector.Project(state, viewer, settlementProjectionProvider?.GetSettlementOptions(state, viewer),
                settlementProjectionProvider?.GetAbilityActions(state, viewer), registry);
        }

        /// <summary>完整模拟状态的展示入口；只更新观察者投影，不提交规则或裁剪 State。</summary>
        public GameStateView RefreshLocalProjection(GameStateViewer viewer)
        {
            EnsureExecutionOwner();
            var view = ProjectFor(viewer);
            View = view;
            return view;
        }

        private GameState activeState;
        // 仅供会话内部和模拟协议的同步只读检查。可写处理器总是取得命令工作副本。
        internal GameState RuleState => IsBackgroundReader ? State : activeState;
        public GameState State
        {
            get
            {
                if (IsBackgroundReader)
                    return Volatile.Read(ref backgroundReadState) ?? throw new InvalidOperationException("simulation_snapshot_not_ready");
                return OwnsCurrentBackgroundCommit ? GameStateCloneService.DeepClone(activeState) : activeState;
            }
            private set => activeState = value;
        }
        public event Action StateCommitted;
        public event Action<GameCommand, int, int> CommandCommitted;
        private volatile bool commandsSuspended;
        public bool CommandsSuspended { get => commandsSuspended; set => commandsSuspended = value; }
        public GameStateView View { get; private set; }
        public ExecutionTimingCounters ExecutionTimings { get; } = new ExecutionTimingCounters();

        private readonly struct ExecutionSample : IDisposable
        {
            private readonly ExecutionTimingCounters counters;
            private readonly string phase;
            private readonly long started;

            public ExecutionSample(ExecutionTimingCounters counters, string phase)
            {
                this.counters = counters.Enabled ? counters : null;
                this.phase = this.counters == null ? null : phase;
                started = this.counters == null ? 0 : Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                if (counters != null && counters.Enabled)
                    counters.AddSample(phase, Stopwatch.GetTimestamp() - started);
            }
        }

        public GameSession(GameState initialState)
        {
            State = initialState ?? throw new ArgumentNullException(nameof(initialState));
            ClearInvalidPendingChoice();
        }

        public void RegisterHandler(IGameCommandHandler handler)
        {
            EnsureExecutionOwner();
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }

            commandHandlers.Add(handler);
            if (handler is ISettlementProjectionProvider provider) settlementProjectionProvider = provider;
        }

        public void ReplaceState(GameState state)
        {
            EnsureExecutionOwner();
            if (HasBackgroundExecutionOwner) EnsureSaveCaptureOutsideExecution();
            if (state == null)
            {
                throw new ArgumentNullException(nameof(state));
            }

            // 网络同步也必须经过状态所有权边界，不能把外部 DTO 的可写对象图
            // 直接挂到权威会话上。就地同步同时保留旧调用方持有的根/嵌套引用。
            if (state.RandomRuntime != null && !YC.Domain.Rules.GameplayRandomRuntime.TryValidate(
                state.RandomRuntime, state.GameId, state.EventDeckSeed, out var reason)) throw new InvalidOperationException(reason);
            if (RuleState.GameId == state.GameId && RuleState.RandomRuntime != null &&
                (state.RandomRuntime == null || RuleState.EventDeckSeed != state.EventDeckSeed))
                throw new InvalidOperationException("random_initialization_conflict");
            UseMutableBackgroundState();
            GameStateCloneService.CopyTo(State, state);
            View = null;
            pendingActionLog = null;
            ClearInvalidPendingChoice();
            InvalidateConfirmedRecovery();
        }

        public HostSessionArchiveDto CreateHostArchive(string contentHash = "")
        {
            EnsureSaveCaptureOutsideExecution();
            EnsureExecutionOwner();
            return HostRecoveryService.CreateArchive(RuleState, contentHash);
        }

        public HostRecoveryResult RecoverHost(
            HostSessionArchiveDto archive,
            YC.Domain.Effects.EffectRegistry registry = null)
        {
            EnsureExecutionOwner();
            if (HasBackgroundExecutionOwner) EnsureSaveCaptureOutsideExecution();
            HostRecoveryResult result = HostRecoveryService.Recover(archive, registry);
            if (result.Succeeded && result.State != null)
            {
                UseMutableBackgroundState();
                GameStateCloneService.CopyTo(State, result.State);
                View = null;
                pendingActionLog = null;
                ClearInvalidPendingChoice();
                InvalidateConfirmedRecovery();
            }
            return result;
        }

        private void ClearInvalidPendingChoice()
        {
            if (State.PendingChoice != null && !State.PendingChoice.IsValid())
            {
                State.PendingChoice = null;
            }

            if (State.PendingCardSession != null && !State.PendingCardSession.IsValid())
            {
                State.PendingCardSession = null;
            }
            // 尚未迁移的特殊行动仍有生产调用方；恢复时只清理无效兼容进度，
            // 正式 EffectRuntime 的故障/恢复由内核处理，不能在这里吞掉。
            if (State.PendingSpecialAction != null && !State.PendingSpecialAction.IsValid(State))
                State.PendingSpecialAction = null;
        }

        public CommandResult Submit(GameCommand command)
            => SubmitCore(command, null);

        internal CommandResult SubmitOrdered(OrderedOperationCommandDto ordered)
        {
            EnsureExecutionOwner();
            if (!HasBackgroundExecutionOwner || orderedRequestContractVersion != InteractionRequestValidity.ContractVersion)
                throw new InvalidOperationException("request_contract_requires_negotiated_execution_owner");
            var command = ordered.Command.ToCommand();
            if (!InteractionRequestValidity.TryReadMarker(command, out bool present, out string digest, out var validation) || !present)
                return CommandResult.Invalid(validation.IsValid ? ValidationResult.Failure(CommandErrorCode.InvalidTarget, "原有序命令缺少请求合同。") : validation);
            if (!InteractionRequestValidity.TryReadRequestAuthority(RuleState, command, out var authority, out validation))
                return CommandResult.Invalid(validation);
            if (authority.OperationWindowId != ordered.OperationWindowId || authority.WindowGeneration != ordered.WindowGeneration)
                return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.InvalidTarget, "原有序命令窗口与真实请求不一致。"));
            return SubmitCore(command, digest);
        }

        private CommandResult SubmitCore(GameCommand command, string verifiedOrderedRequestDigest)
        {
            EnsureExecutionOwner();
            if (HasBackgroundExecutionOwner && Volatile.Read(ref saveCriticalDepth) != 0)
                return CreateTransactionFailure("后台命令执行期间不能发起另一次会话提交。");
            using var saveCritical = new SaveCriticalScope(this);
            if (CommandsSuspended) return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.UnknownCommand, "正在保存对局，请稍候。"));
            using var submitSample = new ExecutionSample(ExecutionTimings, "submit.total");
            using var allocationSample = ExecutionTimings.MeasureSubmitAllocation(command?.CommandId);
            if (command == null)
            {
                throw new ArgumentNullException(nameof(command));
            }

            if (HasBlockingPendingChoice(command) &&
                !IsPendingChoiceResolutionCommand(command) &&
                !IsEntranceLocationAnswer(RuleState, command) &&
                !IsConfirmedSecondCharacterEffectCommand(RuleState, command) &&
                !IsCharacterModeStopCommand(RuleState, command) &&
                !IsLocalCharacterCoverCommand(RuleState, command) &&
                !IsLegalSettlementInvocation(RuleState, command) &&
                !commandHandlers.Exists(handler => handler.CanHandle(command) && handler is IPreparedActionConfirmationProvider provider &&
                    provider.IsPreparedActionConfirmation(PrepareQueryInput(RuleState), command)) &&
                command.Kind != GameCommandKind.PreparePaymentDraft &&
                !(command.Kind == GameCommandKind.EndAction && !string.IsNullOrEmpty(RuleState.EffectRuntime?.ActiveSettlementWindowId)))
            {
                return CommandResult.Invalid(ValidationResult.Failure(
                    Domain.Rules.CommandErrorCode.PendingChoiceRequired,
                    "请先处理待选择项，再提交其他行动。"));
            }

            CommandResult deferredPendingChoiceResult = null;
            for (var i = 0; i < commandHandlers.Count; i++)
            {
                var handler = commandHandlers[i];
                if (!handler.CanHandle(command))
                {
                    continue;
                }

                var beforeRevision = GetStateRevision(RuleState);
                GameState workState;
                try
                {
                    using (new ExecutionSample(ExecutionTimings, "submit.clone"))
                    {
                        if (useOwnedBackgroundCommits && recycledSubmitWorkState != null &&
                            !ExecutionWorkRetentionScope.RecyclingDisabled &&
                            !ReferenceEquals(recycledSubmitWorkState, RuleState) &&
                            !ReferenceEquals(recycledSubmitWorkState, Volatile.Read(ref backgroundReadState)))
                        {
                            workState = recycledSubmitWorkState;
                            recycledSubmitWorkState = null;
                            using (GameStateCloneService.BeginUniqueCopyTargetScope(workState))
                                GameStateCloneService.CopyTo(workState, RuleState);
                        }
                        else
                        {
                            workState = GameStateCloneService.DeepClone(RuleState);
                        }
                    }
                }
                catch (Exception ex)
                {
                    return CreateTransactionFailure("无法创建命令工作副本，事务已回滚：" + ex.Message);
                }

                // 只对使用完整命令事务的原生入口跟踪所有权。若外部规则查询或回调接触到这张图，
                // 恢复点仍单独复制。内层工作图由逐效果提交按原合同隔离。
                bool mayTransferWork = useOwnedBackgroundCommits && confirmedRecoveryCaptureEnabled &&
                    !ExecutionWorkRetentionScope.RecyclingDisabled &&
                    workState.EffectRuntime?.SchemaVersion == EffectRuntimeState.CurrentSchemaVersion &&
                    (handler is MoveCityCommandHandler move && move.UsesEffectBasedMove(command) ||
                     handler is BuildFacilityCommandHandler build && build.UsesEffectBasedBuild ||
                     handler is AnswerInteractionCommandHandler || handler is EndActionCommandHandler ||
                     handler is CoverCharacterCardCommandHandler || handler is InvokeSettlementOptionCommandHandler ||
                     handler is ExploreLocationCommandHandler || handler is DeployInfluenceCommandHandler ||
                     handler is DispatchInfluenceCommandHandler || handler is DeclareCityStyleCommandHandler);
                ExecutionWorkRetentionScope recoveryWork = null;
                var before = PublicActionStateSnapshot.Capture(workState);
                CommandResult result = null;
                OperationCommandContext resolvedCommandContext = null;
                bool usedCommandWork = false;
                bool wasAlreadyFaulted = RuleState.EffectRuntime?.Status == EffectRuntimeStatus.PausedFault;
                try
                {
                    if (workState.EffectRuntime != null && (workState.EffectRuntime.MainNodes.Count > 0 ||
                        workState.EffectRuntime.InteractionRequests.Exists(r => r.Status == "open")))
                    {
                        OperationWindowService.Synchronize(workState);
                        if (!OperationWindowService.TryResolveCommandContext(workState, command, out var operationContext, out var operationValidation))
                            return CommandResult.Invalid(operationValidation);
                        workState.EffectRuntime.CurrentOperationContext = operationContext;
                        resolvedCommandContext = operationContext;
                        var operationSource = workState.EffectRuntime.EffectNodes.Find(n => n.EffectId == operationContext.SourceEffectId);
                        if (operationSource != null) operationSource.ContinuationOperationContext = operationContext.Clone();
                    }
                    recoveryWork = mayTransferWork ? new ExecutionWorkRetentionScope(workState) : null;
                    using (new ExecutionSample(ExecutionTimings, "submit.handler"))
                    using (GameStateCloneService.BeginUniqueCopyTargetScope(workState))
                    using (ExecutionTimings.Enabled ? GameStateCloneService.BeginTimingScope(
                        handlerTimingRecorder ?? (handlerTimingRecorder = ExecutionTimings.AddSample)) : null)
                    {
                        if (useOwnedBackgroundCommits && handler is AnswerInteractionCommandHandler answerHandler)
                        { usedCommandWork = true; result = answerHandler.HandleInCommandWork(workState, command, verifiedOrderedRequestDigest); }
                        else if (useOwnedBackgroundCommits && handler is EndActionCommandHandler endActionHandler)
                        { usedCommandWork = true; result = endActionHandler.HandleInCommandWork(workState, command); }
                        else if (useOwnedBackgroundCommits && handler is MoveCityCommandHandler moveCityHandler)
                        { usedCommandWork = true; result = moveCityHandler.HandleInCommandWork(workState, command); }
                        else if (useOwnedBackgroundCommits && handler is BuildFacilityCommandHandler buildFacilityHandler)
                        { usedCommandWork = true; result = buildFacilityHandler.HandleInCommandWork(workState, command); }
                        else if (useOwnedBackgroundCommits && handler is CoverCharacterCardCommandHandler coverHandler)
                        { usedCommandWork = true; result = coverHandler.HandleInCommandWork(workState, command); }
                        else if (useOwnedBackgroundCommits && handler is InvokeSettlementOptionCommandHandler settlementHandler)
                        { usedCommandWork = true; result = settlementHandler.HandleInCommandWork(workState, command); }
                        else if (useOwnedBackgroundCommits && handler is ExploreLocationCommandHandler exploreHandler)
                        { usedCommandWork = true; result = exploreHandler.HandleInCommandWork(workState, command); }
                        else if (useOwnedBackgroundCommits && handler is DeployInfluenceCommandHandler deployHandler)
                        { usedCommandWork = true; result = deployHandler.HandleInCommandWork(workState, command); }
                        else if (useOwnedBackgroundCommits && handler is DispatchInfluenceCommandHandler dispatchHandler)
                        { usedCommandWork = true; result = dispatchHandler.HandleInCommandWork(workState, command); }
                        else if (useOwnedBackgroundCommits && handler is DeclareCityStyleCommandHandler styleHandler)
                        { usedCommandWork = true; result = styleHandler.HandleInCommandWork(workState, command); }
                        else
                            result = verifiedOrderedRequestDigest != null && handler is IOrderedInteractionCommandHandler orderedHandler
                                ? orderedHandler.HandleOrdered(workState, command, verifiedOrderedRequestDigest)
                                : handler.Handle(workState, command);
                    }
                }
                catch (Exception ex)
                {
                    if (!usedCommandWork)
                    {
                        recoveryWork?.Dispose();
                        return CreateTransactionFailure("命令处理失败，事务已回滚：" + ex.Message);
                    }
                    result = null;
                }

                // 若原地执行期间触发故障或未捕获异常，丢弃原地副本并按双缓冲回滚协议从原 RuleState 重放一次。
                if (usedCommandWork && (result == null || (!wasAlreadyFaulted && workState.EffectRuntime?.Status == EffectRuntimeStatus.PausedFault)))
                {
                    recoveryWork?.Dispose();
                    recoveryWork = null;
                    try
                    {
                        using (new ExecutionSample(ExecutionTimings, "submit.clone"))
                            workState = GameStateCloneService.DeepClone(RuleState);
                        if (workState.EffectRuntime != null && (workState.EffectRuntime.MainNodes.Count > 0 ||
                            workState.EffectRuntime.InteractionRequests.Exists(r => r.Status == "open")))
                        {
                            OperationWindowService.Synchronize(workState);
                            if (!OperationWindowService.TryResolveCommandContext(workState, command, out var operationContext, out var operationValidation))
                                return CommandResult.Invalid(operationValidation);
                            workState.EffectRuntime.CurrentOperationContext = operationContext;
                            resolvedCommandContext = operationContext;
                            var operationSource = workState.EffectRuntime.EffectNodes.Find(n => n.EffectId == operationContext.SourceEffectId);
                            if (operationSource != null) operationSource.ContinuationOperationContext = operationContext.Clone();
                        }
                        recoveryWork = mayTransferWork ? new ExecutionWorkRetentionScope(workState) : null;
                        using (new ExecutionSample(ExecutionTimings, "submit.handler"))
                        using (GameStateCloneService.BeginUniqueCopyTargetScope(workState))
                        using (ExecutionTimings.Enabled ? GameStateCloneService.BeginTimingScope(
                            handlerTimingRecorder ?? (handlerTimingRecorder = ExecutionTimings.AddSample)) : null)
                        {
                            result = verifiedOrderedRequestDigest != null && handler is IOrderedInteractionCommandHandler orderedHandler
                                ? orderedHandler.HandleOrdered(workState, command, verifiedOrderedRequestDigest)
                                : handler.Handle(workState, command);
                        }
                    }
                    catch (Exception replayEx)
                    {
                        recoveryWork?.Dispose();
                        return CreateTransactionFailure("命令处理失败，事务已回滚：" + replayEx.Message);
                    }
                }

                using var activeRecoveryWork = recoveryWork;

                if (result == null)
                {
                    return CreateTransactionFailure("命令处理器返回了空结果，事务已回滚。");
                }

                if (command.Kind == Domain.Rules.GameCommandKind.ResolvePendingChoice &&
                    !result.Succeeded &&
                    result.Validation != null &&
                    result.Validation.ErrorCode == Domain.Rules.CommandErrorCode.PendingChoiceRequired)
                {
                    if (deferredPendingChoiceResult == null)
                    {
                        deferredPendingChoiceResult = result;
                    }

                    continue;
                }

                if (!result.Succeeded)
                {
                    return result;
                }

                PendingActionLog nextPendingActionLog;
                List<RuleEvent> recordedEvents;
                List<RuleJournalEntry> eventEntries;
                RecoveryCapture pendingRecoveryCapture = null;
                bool adoptCapture = false;
                try
                {
                    eventEntries = RecordLegacyEvents(workState, command, result, out recordedEvents);
                    if (workState.EffectRuntime != null)
                    {
                        workState.EffectRuntime.CurrentOperationContext = null;
                        OperationWindowService.Synchronize(workState);
                    }
                    nextPendingActionLog = AppendLog(
                        workState,
                        command,
                        result,
                        before,
                        pendingActionLog,
                        resolvedCommandContext);
                    using (new ExecutionSample(ExecutionTimings, "submit.publish"))
                    {
                        var currentState = RuleState;
                        FinalizeWorkState(currentState, workState, command, beforeRevision, eventEntries, recordedEvents);
                        if (confirmedRecoveryCaptureEnabled)
                        {
                            bool canTakeOwnedWork = useOwnedBackgroundCommits && recoveryWork != null &&
                                (recoveryWork.CanTrustIndependentWrites ||
                                 (recoveryWork.CanRecycle && GameStateCloneService.HasUniqueMutableReferences(workState)));
                            pendingRecoveryCapture = PrepareRecoveryCapture(workState, nextPendingActionLog,
                                command.CommandId, canTakeOwnedWork);
                        }
                        adoptCapture = useOwnedBackgroundCommits && pendingRecoveryCapture != null;
                        if (!adoptCapture)
                        {
                            using var diagnostic = GameStateCloneService.MeasureDiagnostic("session.final_publication");
                            GameStateCloneService.PublishPreparedState(currentState, workState);
                        }
                    }
                }
                catch (Exception ex)
                {
                    return CreateTransactionFailure("命令提交失败，事务已回滚：" + ex.Message);
                }

                pendingActionLog = nextPendingActionLog;
                mutationGeneration++;
                if (pendingRecoveryCapture != null)
                {
                    RetainRecoveryCapture(pendingRecoveryCapture);
                    // 恢复图和续接记录均已成功建立。可被处理器留存的工作图已单独复制。
                    if (adoptCapture) activeState = pendingRecoveryCapture.State;
                }
                if (Volatile.Read(ref backgroundBound) != 0)
                    Interlocked.Increment(ref backgroundCommitVersion);
                else
                {
                    int committedRound = activeState?.Round ?? 0;
                    int committedRevision = GetStateRevision(activeState);
                    foreach (Action<GameCommand, int, int> cmdListener in CommandCommitted?.GetInvocationList() ?? Array.Empty<Delegate>())
                        try { cmdListener(command, committedRound, committedRevision); } catch (Exception) { /* 命令录像观察者不得撤销已发布的规则提交。 */ }
                    foreach (Action listener in StateCommitted?.GetInvocationList() ?? Array.Empty<Delegate>())
                        try { listener(); } catch (Exception) { /* 存档观察者不得撤销已发布的规则提交。 */ }
                }
                return result;
            }

            var invalid = ValidationResult.Failure(Domain.Rules.CommandErrorCode.UnknownCommand, "没有为该命令注册处理器。");
            if (deferredPendingChoiceResult != null)
            {
                return deferredPendingChoiceResult;
            }

            return CommandResult.Invalid(invalid);
        }

        private bool IsLegalSettlementInvocation(GameState state, GameCommand command)
        {
            if (command.Kind != GameCommandKind.InvokeSettlementOption || !CommandPhasePolicy.IsCommandAllowed(state.Phase, command.Kind)) return false;
            if (YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "intent") == YC.Application.Interactions.CleanupSourceCommand.Intent)
            {
                if (!YC.Application.Interactions.CleanupSourceCommand.TryRead(command, out var request, out _)) return false;
                var owner = state.EffectRuntime.EffectNodes.Find(n => n.EffectId == request.OwnerEffectId);
                var entry = owner?.SettlementWindow?.Entries.Find(e => e.OptionId == request.OptionId && e.CleanupSource != null);
                if (entry == null || owner.SettlementWindow.Context.PlayerId != command.PlayerId || owner.SettlementWindow.Context.Id != request.WindowId) return false;
                bool Same(YC.Domain.Effects.CleanupSourceRequestRef r) => r != null && r.WindowId == request.WindowId && r.OwnerEffectId == request.OwnerEffectId &&
                    r.OptionId == request.OptionId && r.InteractionId == request.InteractionId && r.FactsDigest == request.FactsDigest &&
                    r.RequestGeneration == request.RequestGeneration && r.CandidateSetVersion == request.CandidateSetVersion && r.AnsweringPlayerId == command.PlayerId;
                if (entry.CleanupSource.Invocations.Exists(i => i.CommandId == command.CommandId && Same(i.RequestRef))) return true;
                var options = settlementProjectionProvider?.GetSettlementOptions(PrepareQueryInput(state), GameStateViewer.Player(command.PlayerId));
                return options != null && System.Linq.Enumerable.Any(options, o => o.IsEnabled && Same(o.CleanupRequest) && o.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture) == command.Parameters["expectedRevision"]);
            }
            if (YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "intent") == YC.Application.Interactions.SpecialActionChoiceCommand.Intent)
            {
                string P(string key) => YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, key);
                if (command.Parameters.Keys.Any(k => !new[] { "intent", "expectedRevision", "contentHash" }.Contains(k)) ||
                    !int.TryParse(P("expectedRevision"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int expected) || expected < 0 ||
                    P("contentHash") != state.ContentPackHash) return false;
                var old = state.EffectRuntime.EffectNodes.SingleOrDefault(n => n.EffectTypeId == YC.Domain.Effects.OrdinarySpecialActionChoice.TypeId &&
                    YC.Domain.Effects.ItemTransferEffectExecutor.Text(n.NormalizedArguments, "commandId") == command.CommandId);
                if (old != null) return old.PlayerId == command.PlayerId && YC.Domain.Effects.ItemTransferEffectExecutor.Number(old.NormalizedArguments, "expectedRevision", -1) == expected &&
                    YC.Domain.Effects.ItemTransferEffectExecutor.Text(old.NormalizedArguments, "contentHash") == P("contentHash");
                var choices = settlementProjectionProvider?.GetAbilityActions(PrepareQueryInput(state), GameStateViewer.Player(command.PlayerId));
                return expected == state.EffectRuntime.StateRevision && choices != null && choices.Any(o => o.EntryKind == "special" && o.Enabled);
            }
            if (YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "intent") == YC.Application.Interactions.AbilityActionCommand.Intent)
            {
                if (state.EffectRuntime.AbilityActionInvocations.Exists(i => i.CommandId == command.CommandId && i.SourceRef.AuthorizedPlayerId == command.PlayerId)) return true;
                var actions = settlementProjectionProvider?.GetAbilityActions(PrepareQueryInput(state), GameStateViewer.Player(command.PlayerId));
                return actions != null && System.Linq.Enumerable.Any(actions, a => a.Enabled && a.OptionId == YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "optionId") &&
                    a.RequestRef.InteractionId == YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "requestId") && a.RequestRef.FactsDigest == YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "factsDigest"));
            }
            string useId = YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "useId");
            string optionId = YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "optionId");
            if (!int.TryParse(YC.Application.Interactions.InvokeSettlementOptionCommandHandler.Parameter(command, "expectedRevision"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int revision)) return false;
            foreach (var owner in state.EffectRuntime.EffectNodes)
            {
                var window = owner.SettlementWindow; var entry = window?.Entries?.Find(e => e.OptionId == optionId);
                if (entry == null) continue;
                return window.Context.PlayerId == command.PlayerId && window.Context.Id == state.EffectRuntime.ActiveSettlementWindowId &&
                    (useId ?? string.Empty) == window.Context.TargetUseId && (entry.AcceptedUseCount > 0 || !window.IsClosed && revision == state.EffectRuntime.StateRevision);
            }
            foreach (var option in CharacterSettlementOptionQuery.GetOptions(state, command.PlayerId, useId))
                if (option.OptionId == optionId && option.VisibleToViewer &&
                    (option.IsEnabled && option.StateRevision == revision || CharacterSettlementOptionQuery.IsInvoked(state.EffectRuntime.EffectNodes.Find(node => node.EffectId == option.OwnerEffectId), optionId))) return true;
            return false;
        }

        private bool HasBlockingPendingChoice(GameCommand command)
        {
            var state = RuleState;
            if (!state.HasPendingChoice()) return false;
            if (!OperationWindowService.TryResolveCommandContext(state, command, out var context, out _)) return true;
            return state.HasPendingChoiceForCommand(context);
        }

        private static CommandResult CreateTransactionFailure(string reason)
        {
            return CommandResult.Invalid(ValidationResult.Failure(
                Domain.Rules.CommandErrorCode.UnknownCommand,
                reason));
        }

        private static int GetStateRevision(GameState state)
        {
            return state == null || state.EffectRuntime == null
                ? 0
                : state.EffectRuntime.StateRevision;
        }

        private static void FinalizeWorkState(
            GameState currentState,
            GameState workState,
            GameCommand command,
            int beforeRevision,
            IList<RuleJournalEntry> eventEntries,
            IList<RuleEvent> recordedEvents)
        {
            bool revisionAdvanced = GetStateRevision(workState) > beforeRevision;
            bool legacyLogAdded = GetLogCount(workState) > GetLogCount(currentState);

            // revision 或日志条数变化本身就能证明持久化状态不同。
            if ((!revisionAdvanced || legacyLogAdded || eventEntries.Count > 0) &&
                (revisionAdvanced || legacyLogAdded || !GameStateCloneService.AreEquivalent(currentState, workState)))
            {
                if (workState.EffectRuntime == null)
                {
                    workState.EffectRuntime = new EffectRuntimeState();
                }

                var commitEntries = new List<RuleJournalEntry>();
                if (!revisionAdvanced || legacyLogAdded)
                {
                    commitEntries.Add(new RuleJournalEntry
                    {
                        Kind = RuleJournalEntryKind.Command,
                        EntityId = command.CommandId ?? string.Empty,
                        Detail = "external_command"
                    });
                }

                if (eventEntries != null)
                {
                    for (var i = 0; i < eventEntries.Count; i++)
                    {
                        commitEntries.Add(eventEntries[i]);
                    }
                }

                if (commitEntries.Count > 0)
                {
                    var commit = YC.Application.Interactions.AbilityActionCommand.IsNativeFault(workState)
                        ? RuleCommit.ApplyFault(workState, command.CommandId, commitEntries.ToArray())
                        : RuleCommit.Apply(workState, command.CommandId, commitEntries.ToArray());
                    RebaseOpenInteractionRevisions(workState, commit.StateRevision);
                    for (var i = 0; i < recordedEvents.Count; i++)
                    {
                        for (var j = 0; j < commit.Entries.Count; j++)
                        {
                            if (commit.Entries[j].EntityId != recordedEvents[i].EventId)
                            {
                                continue;
                            }

                            recordedEvents[i].StateRevision = commit.StateRevision;
                            recordedEvents[i].CommitSequence = commit.Entries[j].CommitSequence;
                            break;
                        }
                    }
                }
            }

            else if (revisionAdvanced)
            {
                // 命令执行期间创建或重新绑定的请求直到此处才首次对玩家可见。
                // 后续子效果可能继续提交，应将本次新请求绑定到最终公布的版本。
                RebaseOpenInteractionRevisions(workState, GetStateRevision(workState), beforeRevision);
            }

            // 仅在成功命令的最终 journal 已提交后刷新实际并发任务的请求绑定；
            // 候选、scope、费用事实和预算由对应业务继续持有。
            RoundExecutionService.RefreshConcurrentInteractionRevisions(workState);

            string validationReason;
            if (workState.EffectRuntime != null &&
                !workState.EffectRuntime.TryValidate(out validationReason))
            {
                throw new InvalidOperationException("运行状态校验失败：" + validationReason);
            }
        }

        private static void RebaseOpenInteractionRevisions(GameState state, int revision, int previousRevision = -1)
        {
            if (state == null || state.EffectRuntime == null ||
                state.EffectRuntime.InteractionRequests == null)
            {
                return;
            }

            for (var i = 0; i < state.EffectRuntime.InteractionRequests.Count; i++)
            {
                var request = state.EffectRuntime.InteractionRequests[i];
                if (request != null && request.Status == "open" && request.StateRevision > previousRevision)
                {
                    request.StateRevision = revision;
                }
            }
        }

        private static int GetLogCount(GameState state)
        {
            return state == null || state.Logs == null ? 0 : state.Logs.Count;
        }

        private static List<RuleJournalEntry> RecordLegacyEvents(
            GameState state,
            GameCommand command,
            CommandResult result,
            out List<RuleEvent> recordedEvents)
        {
            recordedEvents = new List<RuleEvent>();
            var entries = new List<RuleJournalEntry>();
            if (result.Events == null || result.Events.Count == 0)
            {
                return entries;
            }

            if (state.EffectRuntime == null)
            {
                state.EffectRuntime = new EffectRuntimeState();
            }

            for (var i = 0; i < result.Events.Count; i++)
            {
                var legacyEvent = result.Events[i];
                if (legacyEvent == null)
                {
                    throw new InvalidOperationException("命令事件列表包含空事件。");
                }

                var payloadEntries = new List<NormalizedValueEntry>();
                if (legacyEvent.Data != null)
                {
                    foreach (var pair in legacyEvent.Data)
                    {
                        payloadEntries.Add(new NormalizedValueEntry
                        {
                            Name = pair.Key,
                            Value = NormalizedValue.CreateString(pair.Value ?? string.Empty)
                        });
                    }
                }

                var ruleEvent = new RuleEvent
                {
                    OperationContext = state.EffectRuntime.CurrentOperationContext?.Clone(),
                    EventId = StableIdFactory.Create(
                        "event",
                        state.GameId ?? string.Empty,
                        command.CommandId ?? string.Empty,
                        i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        legacyEvent.Kind.ToString(),
                        legacyEvent.SubjectId ?? string.Empty,
                        legacyEvent.PlayerId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    EventType = legacyEvent.Kind.ToString(),
                    TargetEntityId = legacyEvent.SubjectId ?? string.Empty,
                    PlayerId = legacyEvent.PlayerId,
                    Payload = NormalizedValue.CreateObject(payloadEntries),
                    ResponseKind = RuleEventResponseKind.None,
                    Visibility = "public"
                };
                // 命令结果与已记录规则事件共用同一身份，不能把临时GUID发布给模拟副本。
                legacyEvent.EventId = ruleEvent.EventId;
                state.EffectRuntime.RuleEvents.Add(ruleEvent);
                recordedEvents.Add(ruleEvent);
                entries.Add(new RuleJournalEntry
                {
                    Kind = RuleJournalEntryKind.RuleEvent,
                    EntityId = ruleEvent.EventId,
                    Detail = legacyEvent.Message ?? string.Empty,
                    Payload = ruleEvent.Payload
                });
            }

            return entries;
        }

        private static bool IsEntranceLocationAnswer(GameState state, GameCommand command)
        {
            return command.Kind == GameCommandKind.ChooseInitialLocation && state.Phase == GamePhase.Entrance &&
                state.EffectRuntime.InteractionRequests.Exists(request => request.Status == "open" &&
                    request.InteractionTypeId == PlayerEntranceEffectExecutor.InteractionTypeId &&
                    request.AnsweringPlayerId == command.PlayerId);
        }

        private static bool IsPendingChoiceResolutionCommand(GameCommand command)
        {
            return command != null &&
                   (command.Kind == Domain.Rules.GameCommandKind.ResolvePendingChoice ||
                    command.Kind == Domain.Rules.GameCommandKind.ResolveEntranceEvent ||
                     command.Kind == Domain.Rules.GameCommandKind.AnswerInteraction);
        }

        private static bool IsLocalCharacterCoverCommand(GameState state, GameCommand command)
        {
            if (state == null || command == null ||
                command.Kind != Domain.Rules.GameCommandKind.CoverCharacterCard ||
                state.EffectRuntime == null || state.EffectRuntime.InteractionRequests == null)
            {
                return false;
            }

            return state.EffectRuntime.InteractionRequests.Exists(request =>
                request != null &&
                request.Status == "open" &&
                request.InteractionTypeId == CharacterCoverEffectExecutor.InteractionTypeId &&
                request.AnsweringPlayerId == command.PlayerId);
        }

        private static bool IsCharacterModeStopCommand(GameState state, GameCommand command)
        {
            return command?.Kind == GameCommandKind.UseCharacterCard && command.Parameters != null &&
                command.Parameters.TryGetValue("intent", out string intent) && intent == UseCharacterCardCommandHandler.StopRemainingModeIntent &&
                command.Parameters.TryGetValue("useId", out string useId) && command.Parameters.TryGetValue("interactionId", out string interactionId) &&
                command.Parameters.TryGetValue("expectedRevision", out string revisionText) && int.TryParse(revisionText, out int revision) &&
                CharacterLifecycleService.TryGetModeStopScope(state, command.PlayerId, useId, interactionId, revision, out _, out _);
        }

        private static bool IsConfirmedSecondCharacterEffectCommand(GameState state, GameCommand command)
        {
            if (state == null || command == null ||
                command.Kind != Domain.Rules.GameCommandKind.UseCharacterCard ||
                (state.PendingChoice != null && state.PendingChoice.IsValid()) ||
                (state.PendingCardSession != null && state.PendingCardSession.IsValid()))
            {
                return false;
            }

            var pending = state.PendingCharacterEffect;
            if (pending == null || !pending.IsValid() ||
                pending.ChoiceType != CharacterPendingChoiceTypes.SecondEffectExecution ||
                pending.PlayerId != command.PlayerId)
            {
                return false;
            }

            string cardId;
            if (command.Parameters == null || !command.Parameters.TryGetValue("cardId", out cardId) ||
                string.IsNullOrEmpty(cardId))
            {
                cardId = command.TargetId;
            }

            string effectMode;
            if (command.Parameters == null || !command.Parameters.TryGetValue("effectMode", out effectMode))
            {
                effectMode = string.Empty;
            }

            return cardId == pending.CardId && effectMode == pending.RemainingEffectMode;
        }

        private PendingActionLog AppendLog(
            GameState targetState,
            GameCommand command,
            CommandResult result,
            PublicActionStateSnapshot before,
            PendingActionLog currentPendingActionLog,
            OperationCommandContext commandContext)
        {
            if (!result.Succeeded)
            {
                return currentPendingActionLog;
            }

            if (currentPendingActionLog != null && currentPendingActionLog.PlayerId == command.PlayerId)
            {
                var updatedPendingActionLog = ClonePendingActionLog(currentPendingActionLog);
                updatedPendingActionLog.Commands.Add(command);
                updatedPendingActionLog.SettlementResult = result;
                if (targetState.HasPendingChoiceForCommand(commandContext))
                {
                    return updatedPendingActionLog;
                }

                string settledMessage;
                if (updatedPendingActionLog.Kind == GameCommandKind.UseSpecialAction)
                {
                    settledMessage = PublicActionLogFormatter.CombineSpecialActionSettlement(
                        updatedPendingActionLog.Message,
                        result.LogMessage);
                }
                else if (!PublicActionLogFormatter.TryFormat(
                             updatedPendingActionLog.Command,
                             updatedPendingActionLog.InitialResult,
                             updatedPendingActionLog.Before,
                             targetState,
                             updatedPendingActionLog.SettlementResult,
                             updatedPendingActionLog.Commands,
                             out settledMessage))
                {
                    settledMessage = updatedPendingActionLog.Message;
                }

                AppendLogEntry(
                    targetState,
                    updatedPendingActionLog.Kind == GameCommandKind.UseCharacterCard
                        ? updatedPendingActionLog.Command.CommandId
                        : command.CommandId,
                    updatedPendingActionLog.PlayerId,
                    settledMessage,
                    ToLogKind(updatedPendingActionLog.Kind));
                return null;
            }

            string message;
            var commands = new List<GameCommand> { command };
            var handledAsPublicAction = PublicActionLogFormatter.TryFormat(
                command,
                result,
                before,
                targetState,
                result,
                commands,
                out message);
            if (!handledAsPublicAction)
            {
                message = result.LogMessage;
            }

            if (string.IsNullOrWhiteSpace(message))
            {
                return currentPendingActionLog;
            }

            if (handledAsPublicAction &&
                PublicActionLogFormatter.ShouldWaitForSettlement(command.Kind) &&
                targetState.HasPendingChoiceForCommand(commandContext))
            {
                return new PendingActionLog
                {
                    PlayerId = command.PlayerId,
                    Kind = command.Kind,
                    Message = message,
                    Command = command,
                    InitialResult = result,
                    SettlementResult = result,
                    Before = before,
                    Commands = commands
                };
            }

            AppendLogEntry(targetState, command.CommandId, command.PlayerId, message, ToLogKind(command.Kind));
            return currentPendingActionLog;
        }

        private static string ToLogKind(GameCommandKind commandKind)
        {
            switch (commandKind)
            {
                case GameCommandKind.UseCharacterCard: return GameLogKinds.CharacterSettlement;
                case GameCommandKind.CoverCharacterCard: return GameLogKinds.CharacterCover;
                case GameCommandKind.BuildFacility: return GameLogKinds.BuildFacility;
                case GameCommandKind.DeployInfluence: return GameLogKinds.DeployInfluence;
                case GameCommandKind.DispatchInfluence: return GameLogKinds.DispatchInfluence;
                case GameCommandKind.ExploreLocation: return GameLogKinds.Explore;
                case GameCommandKind.MoveCity: return GameLogKinds.MoveCity;
                case GameCommandKind.CollectResource: return GameLogKinds.CollectResource;
                case GameCommandKind.DeclareCityStyle: return GameLogKinds.DeclareCityStyle;
                case GameCommandKind.UseSpecialAction: return GameLogKinds.UseSpecialAction;
                case GameCommandKind.EndAction: return GameLogKinds.EndAction;
                default: return string.Empty;
            }
        }

        private static void AppendLogEntry(
            GameState targetState,
            string commandId,
            int playerId,
            string message,
            string kind = "")
        {
            if (targetState.Logs == null)
            {
                targetState.Logs = new List<GameLogEntry>();
            }

            targetState.Logs.Add(new GameLogEntry
            {
                Sequence = targetState.Logs.Count + 1,
                CommandId = commandId,
                PlayerId = playerId,
                Kind = kind ?? string.Empty,
                Message = message
            });
        }

        private static PendingActionLog ClonePendingActionLog(PendingActionLog source)
        {
            return new PendingActionLog
            {
                PlayerId = source.PlayerId,
                Kind = source.Kind,
                Message = source.Message,
                Command = source.Command,
                InitialResult = source.InitialResult,
                SettlementResult = source.SettlementResult,
                Before = source.Before,
                Commands = new List<GameCommand>(source.Commands)
            };
        }

        private sealed class PendingActionLog
        {
            public int PlayerId;
            public GameCommandKind Kind;
            public string Message = string.Empty;
            public GameCommand Command;
            public CommandResult InitialResult;
            public CommandResult SettlementResult;
            public PublicActionStateSnapshot Before;
            public List<GameCommand> Commands = new List<GameCommand>();
        }
    }

    public interface IGameCommandHandler
    {
        bool CanHandle(GameCommand command);
        CommandResult Handle(GameState state, GameCommand command);
    }

    // 仅Application内已验证的ordered调用能选择该入口，客户端参数不能让普通Submit忽略revision。
    internal interface IOrderedInteractionCommandHandler
    {
        CommandResult HandleOrdered(GameState state, GameCommand command, string expectedRequestContractDigest);
    }

    public static class PublicActionLogFormatter
    {
        public static bool ShouldWaitForSettlement(GameCommandKind kind)
        {
            return kind == GameCommandKind.BuildFacility ||
                   kind == GameCommandKind.ExploreLocation ||
                   kind == GameCommandKind.MoveCity ||
                   kind == GameCommandKind.UseCharacterCard ||
                   kind == GameCommandKind.UseSpecialAction;
        }

        public static bool TryFormat(GameCommand command, CommandResult result, out string message)
        {
            return TryFormat(
                command,
                result,
                PublicActionStateSnapshot.Capture(null),
                null,
                result,
                new List<GameCommand> { command },
                out message);
        }

        internal static bool TryFormat(
            GameCommand command,
            CommandResult result,
            PublicActionStateSnapshot before,
            GameState settledState,
            CommandResult settlementResult,
            IReadOnlyList<GameCommand> settlementCommands,
            out string message)
        {
            message = string.Empty;
            if (command == null || result == null || !result.Succeeded)
            {
                return false;
            }

            switch (command.Kind)
            {
                case GameCommandKind.ChooseStartPlayer:
                    message = "\u88ab\u9009\u4e3a\u8d77\u59cb\u73a9\u5bb6\uff0c\u5165\u573a\u9636\u6bb5\u5f00\u59cb\u3002";
                    return true;

                case GameCommandKind.ChooseInitialLocation:
                    message = "\u5c06\u521d\u59cb\u57ce\u5e02\u653e\u7f6e\u5728\u5730\u70b9 " + ValueOrFallback(command.TargetId, "?") + "\u3002";
                    return true;

                case GameCommandKind.ResolveEntranceEvent:
                    message = FormatResolvedEvent(
                        settlementResult ?? result,
                        "\u5165\u573a\u4e8b\u4ef6",
                        before,
                        PublicActionStateSnapshot.Capture(settledState),
                        command.PlayerId);
                    return true;

                case GameCommandKind.CoverCharacterCard:
                    return true;

                case GameCommandKind.DeployInfluence:
                    message = "\u5728" + DescribeInfluenceSlot(command.TargetId) + "\u90e8\u7f72\u4e86 1 \u4e2a\u5f71\u54cd\u529b\u3002";
                    return true;

                case GameCommandKind.DispatchInfluence:
                    // 入口接受仅表示调度已启动，完成描述由实际执行结果提供。
                    message = result.LogMessage;
                    return true;

                case GameCommandKind.ExploreLocation:
                    message = FormatExplore(
                        command,
                        result,
                        settlementResult,
                        before,
                        PublicActionStateSnapshot.Capture(settledState));
                    return true;

                case GameCommandKind.MoveCity:
                    message = FormatMoveCity(command, result);
                    return true;

                case GameCommandKind.BuildFacility:
                    message = FormatBuild(command, result, settledState);
                    return true;

                case GameCommandKind.UseCharacterCard:
                    message = FormatCharacterCard(
                        command,
                        result,
                        before,
                        PublicActionStateSnapshot.Capture(settledState),
                        settlementCommands);
                    return true;

                case GameCommandKind.DeclareCityStyle:
                    message = FormatCityStyle(command, result, settledState);
                    return true;

                case GameCommandKind.UseSpecialAction:
                    message = FormatSpecialAction(command, result, settledState);
                    return true;

                case GameCommandKind.CollectResource:
                    message = FormatCollectedResources(result);
                    return true;

                case GameCommandKind.ResolvePendingChoice:
                    return TryFormatResolvedChoice(
                        settlementResult ?? result,
                        before,
                        PublicActionStateSnapshot.Capture(settledState),
                        command.PlayerId,
                        out message);

                case GameCommandKind.EndAction:
                    if (FindEvent(result, GameEventKind.PlayerAdvanced) != null)
                    {
                        return true;
                    }

                    return false;

                default:
                    return false;
            }
        }

        private static string FormatBuild(GameCommand command, CommandResult result, GameState contentState)
        {
            var buildEvent = FindEvent(result, GameEventKind.FacilityBuilt);
            var facilityName = GetData(buildEvent, "facilityName");
            if (string.IsNullOrEmpty(facilityName))
            {
                var facilityId = GetParameter(command, "facilityId");
                if (string.IsNullOrEmpty(facilityId))
                {
                    facilityId = command.TargetId;
                }

                var definition = FacilityCardDatabase.Get(contentState, facilityId);
                facilityName = definition == null ? facilityId : definition.Name;
            }

            var slotText = string.Empty;
            int slotIndex;
            if (int.TryParse(GetData(buildEvent, "cityBoardSlotIndex"), out slotIndex))
            {
                slotText = "\uff08\u57ce\u5e02\u9762\u677f\u7b2c " + (slotIndex + 1) + " \u683c\uff09";
            }

            return "建设了设施卡“" + ValueOrFallback(facilityName, "未知设施卡") + "”" + slotText + "。";
        }

        private static string FormatCharacterCard(
            GameCommand command,
            CommandResult result,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            IReadOnlyList<GameCommand> settlementCommands)
        {
            var cardId = GetParameter(command, "cardId");
            if (string.IsNullOrEmpty(cardId))
            {
                cardId = command.TargetId;
            }

            if (string.IsNullOrEmpty(cardId))
            {
                var cardEvent = FindEvent(result, GameEventKind.CardMoved);
                cardId = cardEvent == null ? string.Empty : cardEvent.SubjectId;
            }

            var definition = CharacterCardDatabase.Get(after?.ContentState, cardId);
            var cardName = definition == null ? cardId : definition.Name;
            var modes = CollectCharacterEffectModes(command, settlementCommands);
            if (definition != null && definition.TemplateId == CharacterCardDatabase.Liskarm)
            {
                return FormatLiskarmEffects(
                    cardName,
                    command.PlayerId,
                    modes,
                    before,
                    after);
            }

            var changes = DescribePublicChanges(
                before,
                after,
                command.PlayerId,
                cardId,
                true);
            var detail = changes.Count == 0
                ? "\u5df2\u5b8c\u6210\u7ed3\u7b97"
                : string.Join("\uff1b", changes.ToArray());
            return "\u53d1\u52a8\u4e86\u89d2\u8272\u724c\u201c" +
                   ValueOrFallback(cardName, "\u672a\u77e5\u89d2\u8272\u724c") +
                   "\u201d\u7684" + FormatCharacterModeLabel(modes) + "\uff1a" + detail + "\u3002";
        }

        private static string FormatCityStyle(GameCommand command, CommandResult result, GameState contentState)
        {
            var scoreEvent = FindEvent(result, GameEventKind.ScoreChanged);
            var styleName = GetData(scoreEvent, "cityStyleName");
            if (string.IsNullOrEmpty(styleName))
            {
                var styleId = GetParameter(command, "cityStyleId");
                if (string.IsNullOrEmpty(styleId))
                {
                    styleId = command.TargetId;
                }

                var definition = CityStyleDatabase.Get(contentState, styleId);
                styleName = definition == null ? styleId : definition.Name;
            }

            var score = GetData(scoreEvent, "score");
            var scoreText = string.IsNullOrEmpty(score) ? string.Empty : "\uff0c\u83b7\u5f97 " + score + " \u5206";
            return "\u5ba3\u544a\u4e86\u201c" + ValueOrFallback(styleName, "\u672a\u77e5\u57ce\u5efa") + "\u201d" + scoreText + "\u3002";
        }

        private static string FormatSpecialAction(GameCommand command, CommandResult result, GameState contentState)
        {
            var specialActionId = GetParameter(command, "specialActionId");
            if (string.IsNullOrEmpty(specialActionId))
            {
                specialActionId = command.TargetId;
            }

            var definition = SpecialActionDatabase.Get(contentState, specialActionId);
            var actionName = definition == null ? specialActionId : definition.Name;
            var baseMessage = "发动了特殊行动“" + ValueOrFallback(actionName, "未知特殊行动") + "”";
            return FindEvent(result, GameEventKind.ChoiceOpened) != null
                ? baseMessage + "。"
                : CombineSpecialActionSettlement(baseMessage, result.LogMessage);
        }

        internal static string CombineSpecialActionSettlement(string baseMessage, string settlementSummary)
        {
            var prefix = string.IsNullOrWhiteSpace(baseMessage)
                ? "完成了特殊行动"
                : baseMessage.Trim().TrimEnd('。', '.', '；', ';');
            if (string.IsNullOrWhiteSpace(settlementSummary))
            {
                return prefix + "，已完成全部结算。";
            }

            var summary = settlementSummary.Trim().TrimEnd('。', '.');
            return prefix + "；" + summary + "。";
        }

        private static string FormatExplore(
            GameCommand command,
            CommandResult result,
            CommandResult settlementResult,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after)
        {
            var cardEvent = FindEventWithData(result, "targetLocationId");
            if (cardEvent == null)
            {
                cardEvent = FindEventWithData(settlementResult, "targetLocationId");
            }

            var targetId = GetData(cardEvent, "targetLocationId");
            if (string.IsNullOrEmpty(targetId))
            {
                targetId = command.TargetId;
            }

            var cardName = GetData(cardEvent, "cardName");
            if (string.IsNullOrEmpty(cardName))
            {
                cardName = GetData(FindEventWithData(settlementResult, "cardName"), "cardName");
            }

            var eventText = string.IsNullOrEmpty(cardName)
                ? string.Empty
                : "\uff0c\u5e76\u7ed3\u7b97\u4e86\u4e8b\u4ef6\u201c" + cardName + "\u201d";
            var details = new List<string>();
            AddRewardDetail(details, settlementResult ?? result);
            AddScoreChangeDetail(details, before, after, command.PlayerId);
            AddInfluenceChangeDetails(details, before, after, command.PlayerId);
            var detailText = details.Count == 0
                ? string.Empty
                : "\uff1a" + string.Join("\uff1b", details.ToArray());
            return "\u63a2\u7d22\u4e86\u5730\u70b9 " + ValueOrFallback(targetId, "?") +
                   eventText + detailText + "\u3002";
        }

        private static string FormatMoveCity(GameCommand command, CommandResult result)
        {
            var cardEvent = FindEventWithData(result, "targetLocationId");
            var targetId = GetData(cardEvent, "targetLocationId");
            if (string.IsNullOrEmpty(targetId))
            {
                targetId = command.TargetId;
            }

            var cardName = GetData(cardEvent, "cardName");
            var eventText = string.IsNullOrEmpty(cardName)
                ? string.Empty
                : "\uff0c\u5e76\u7ed3\u7b97\u4e86\u4e8b\u4ef6\u201c" + cardName + "\u201d";
            return "\u5c06\u57ce\u5e02\u79fb\u52a8\u81f3\u5730\u70b9 " + ValueOrFallback(targetId, "?") + eventText + "\u3002";
        }

        private static string FormatCollectedResources(CommandResult result)
        {
            var resourceEvent = FindEvent(result, GameEventKind.ResourceChanged);
            var resources = new List<string>();
            AddResource(resources, GetData(resourceEvent, "rewardOriginium"), "\u6e90\u77f3");
            AddResource(resources, GetData(resourceEvent, "rewardOriginiumShard"), "源石");
            AddResource(resources, GetData(resourceEvent, "rewardIron"), "\u94c1");
            AddResource(resources, GetData(resourceEvent, "rewardPureOriginium"), "\u81f3\u7eaf\u6e90\u77f3");
            AddResource(resources, GetData(resourceEvent, "rewardGoldVoucher"), "\u91d1\u5238");
            return resources.Count == 0
                ? "\u5b8c\u6210\u4e86\u8d44\u6e90\u6536\u96c6\u3002"
                : "\u6536\u96c6\u4e86" + string.Join("\u3001", resources.ToArray()) + "\u3002";
        }

        private static bool TryFormatResolvedChoice(
            CommandResult result,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId,
            out string message)
        {
            message = string.Empty;
            var cardEvent = FindEvent(result, GameEventKind.CardMoved);
            if (cardEvent != null)
            {
                var character = CharacterCardDatabase.Get(after?.ContentState, cardEvent.SubjectId);
                if (character != null)
                {
                    var changes = DescribePublicChanges(
                        before,
                        after,
                        playerId,
                        cardEvent.SubjectId,
                        true);
                    message = "\u7ed3\u7b97\u4e86\u89d2\u8272\u724c\u201c" + character.Name +
                              "\u201d\u7684\u6548\u679c\uff1a" +
                              (changes.Count == 0
                                  ? "\u5df2\u5b8c\u6210\u7ed3\u7b97"
                                  : string.Join("\uff1b", changes.ToArray())) +
                              "\u3002";
                    return true;
                }
            }

            var choiceEvent = FindEvent(result, GameEventKind.ChoiceResolved);
            if (choiceEvent != null)
            {
                var facility = FacilityCardDatabase.Get(after?.ContentState, choiceEvent.SubjectId);
                if (facility != null)
                {
                    message = "\u7ed3\u7b97\u4e86\u5efa\u7b51\u201c" + facility.Name + "\u201d\u7684\u6548\u679c\u3002";
                    return true;
                }

                var cardName = GetData(choiceEvent, "cardName");
                if (!string.IsNullOrEmpty(cardName))
                {
                    message = "\u7ed3\u7b97\u4e86\u4e8b\u4ef6\u201c" + cardName + "\u201d\u3002";
                    return true;
                }
            }

            if (ContainsChinese(result.LogMessage))
            {
                message = result.LogMessage;
                return true;
            }

            return false;
        }

        private static string FormatResolvedEvent(
            CommandResult result,
            string eventKind,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId)
        {
            var choiceEvent = FindEvent(result, GameEventKind.ChoiceResolved);
            var cardName = GetData(choiceEvent, "cardName");
            var details = new List<string>();
            AddRewardDetail(details, result);
            AddScoreChangeDetail(details, before, after, playerId);
            AddInfluenceChangeDetails(details, before, after, playerId);
            var detailText = details.Count == 0
                ? "\u5df2\u5b8c\u6210\u7ed3\u7b97"
                : string.Join("\uff1b", details.ToArray());
            return "\u7ed3\u7b97\u4e86" + eventKind + "\u201c" +
                   ValueOrFallback(cardName, "\u672a\u77e5\u4e8b\u4ef6") +
                   "\u201d\uff1a" + detailText + "\u3002";
        }

        private static List<string> CollectCharacterEffectModes(
            GameCommand originalCommand,
            IReadOnlyList<GameCommand> settlementCommands)
        {
            var modes = new List<string>();
            if (settlementCommands != null)
            {
                for (var i = 0; i < settlementCommands.Count; i++)
                {
                    var command = settlementCommands[i];
                    if (command == null || command.Kind != GameCommandKind.UseCharacterCard)
                    {
                        continue;
                    }

                    AddCharacterEffectMode(modes, GetParameter(command, "effectMode"));
                }
            }

            if (modes.Count == 0)
            {
                AddCharacterEffectMode(modes, GetParameter(originalCommand, "effectMode"));
            }

            return modes;
        }

        private static void AddCharacterEffectMode(List<string> modes, string mode)
        {
            if (mode == CharacterEffectModes.Both)
            {
                AddUnique(modes, CharacterEffectModes.Strategy);
                AddUnique(modes, CharacterEffectModes.Tactic);
                return;
            }

            if (mode == CharacterEffectModes.Strategy || mode == CharacterEffectModes.Tactic)
            {
                AddUnique(modes, mode);
            }
        }

        private static void AddUnique(List<string> values, string value)
        {
            if (!values.Contains(value))
            {
                values.Add(value);
            }
        }

        private static string FormatCharacterModeLabel(List<string> modes)
        {
            var hasStrategy = modes.Contains(CharacterEffectModes.Strategy);
            var hasTactic = modes.Contains(CharacterEffectModes.Tactic);
            if (hasStrategy && hasTactic)
            {
                return "\u7b56\u7565\u4e0e\u8ba1\u8c0b\u6548\u679c";
            }

            if (hasStrategy)
            {
                return "\u7b56\u7565\u6548\u679c";
            }

            if (hasTactic)
            {
                return "\u8ba1\u8c0b\u6548\u679c";
            }

            return "\u6548\u679c";
        }

        private static string FormatLiskarmEffects(
            string cardName,
            int playerId,
            List<string> modes,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after)
        {
            var activations = new List<string>();
            if (modes.Contains(CharacterEffectModes.Strategy))
            {
                var placements = CollectNewInfluenceSlots(before, after, playerId);
                var detail = placements.Count == 0
                    ? "\u5df2\u5b8c\u6210\u7ed3\u7b97"
                    : "\u5728" + JoinTargets(placements) + "\u653e\u7f6e\u4e86\u5f71\u54cd\u529b";
                activations.Add(BuildCharacterEffectActivation(cardName, "\u7b56\u7565", detail));
            }

            if (modes.Contains(CharacterEffectModes.Tactic))
            {
                var tacticDetails = new List<string>();
                AddOpponentInfluenceChangeDetails(tacticDetails, before, after, playerId);
                AddActorResourceLossDetail(tacticDetails, before, after, playerId);
                activations.Add(BuildCharacterEffectActivation(
                    cardName,
                    "\u8ba1\u8c0b",
                    tacticDetails.Count == 0
                        ? "\u5df2\u5b8c\u6210\u7ed3\u7b97"
                        : string.Join("\uff0c\u5e76", tacticDetails.ToArray())));
            }

            if (activations.Count == 0)
            {
                activations.Add(BuildCharacterEffectActivation(
                    cardName,
                    string.Empty,
                    "\u5df2\u5b8c\u6210\u7ed3\u7b97"));
            }

            return string.Join("\uff1b", activations.ToArray()) + "\u3002";
        }

        private static string BuildCharacterEffectActivation(
            string cardName,
            string modeName,
            string detail)
        {
            var modeText = string.IsNullOrEmpty(modeName) ? string.Empty : modeName;
            return "\u53d1\u52a8\u4e86\u89d2\u8272\u724c\u201c" +
                   ValueOrFallback(cardName, "\u672a\u77e5\u89d2\u8272\u724c") +
                   "\u201d\u7684" + modeText + "\u6548\u679c\uff1a" + detail;
        }

        private static List<string> DescribePublicChanges(
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId,
            string characterCardId,
            bool includeOtherPlayers)
        {
            var details = new List<string>();
            AddResourceChangeDetails(details, before, after, playerId, includeOtherPlayers);
            AddScoreChangeDetail(details, before, after, playerId);
            AddCityMoveDetail(details, before, after, playerId);
            AddInfluenceChangeDetails(details, before, after, playerId);
            AddRecalledCardDetail(details, before, after, playerId, characterCardId);
            AddFacilitySupplyChangeDetails(details, before, after);
            return details;
        }

        private static void AddRewardDetail(List<string> details, CommandResult result)
        {
            var rewardEvent = FindEventWithData(result, "rewardOriginium");
            if (rewardEvent == null)
            {
                rewardEvent = FindEventWithData(result, "rewardOriginiumShard");
            }

            if (rewardEvent == null)
            {
                rewardEvent = FindEventWithData(result, "rewardIron");
            }

            if (rewardEvent == null)
            {
                rewardEvent = FindEventWithData(result, "rewardPureOriginium");
            }

            if (rewardEvent == null)
            {
                rewardEvent = FindEventWithData(result, "rewardGoldVoucher");
            }

            var resources = BuildResourceList(
                GetData(rewardEvent, "rewardOriginium"),
                GetData(rewardEvent, "rewardOriginiumShard"),
                GetData(rewardEvent, "rewardIron"),
                GetData(rewardEvent, "rewardPureOriginium"),
                GetData(rewardEvent, "rewardGoldVoucher"));
            if (resources.Count > 0)
            {
                details.Add("\u83b7\u5f97\u4e86" + string.Join("\u3001", resources.ToArray()));
            }
        }

        private static List<string> BuildResourceList(
            string originium,
            string originiumShard,
            string iron,
            string pureOriginium,
            string goldVoucher)
        {
            var resources = new List<string>();
            AddResource(resources, originium, "\u6e90\u77f3");
            AddResource(resources, originiumShard, "源石");
            AddResource(resources, iron, "\u94c1");
            AddResource(resources, pureOriginium, "\u81f3\u7eaf\u6e90\u77f3");
            AddResource(resources, goldVoucher, "\u91d1\u5238");
            return resources;
        }

        private static void AddResourceChangeDetails(
            List<string> details,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId,
            bool includeOtherPlayers)
        {
            if (before == null || after == null)
            {
                return;
            }

            var playerIds = new List<int>(after.Players.Keys);
            playerIds.Sort();
            for (var i = 0; i < playerIds.Count; i++)
            {
                var changedPlayerId = playerIds[i];
                if (!includeOtherPlayers && changedPlayerId != playerId)
                {
                    continue;
                }

                var oldPlayer = before.FindPlayer(changedPlayerId);
                var newPlayer = after.FindPlayer(changedPlayerId);
                if (oldPlayer == null || newPlayer == null)
                {
                    continue;
                }

                var gains = BuildResourceDeltaList(oldPlayer.Resources, newPlayer.Resources, true);
                var losses = BuildResourceDeltaList(oldPlayer.Resources, newPlayer.Resources, false);
                var subject = changedPlayerId == playerId
                    ? string.Empty
                    : after.GetPlayerLabel(changedPlayerId);
                if (gains.Count > 0)
                {
                    details.Add(subject + "\u83b7\u5f97\u4e86" + string.Join("\u3001", gains.ToArray()));
                }

                if (losses.Count > 0)
                {
                    details.Add(subject + "\u6d88\u8017\u4e86" + string.Join("\u3001", losses.ToArray()));
                }
            }
        }

        private static void AddActorResourceLossDetail(
            List<string> details,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId)
        {
            var oldPlayer = before == null ? null : before.FindPlayer(playerId);
            var newPlayer = after == null ? null : after.FindPlayer(playerId);
            if (oldPlayer == null || newPlayer == null)
            {
                return;
            }

            var losses = BuildResourceDeltaList(oldPlayer.Resources, newPlayer.Resources, false);
            if (losses.Count > 0)
            {
                details.Add("\u652f\u4ed8\u4e86" + string.Join("\u3001", losses.ToArray()));
            }
        }

        private static List<string> BuildResourceDeltaList(
            ResourceSet before,
            ResourceSet after,
            bool positive)
        {
            var resources = new List<string>();
            AddResourceDelta(resources, after.Originium - before.Originium, positive, "\u6e90\u77f3");
            AddResourceDelta(resources, after.OriginiumShard - before.OriginiumShard, positive, "源石");
            AddResourceDelta(resources, after.Iron - before.Iron, positive, "\u94c1");
            AddResourceDelta(resources, after.PureOriginium - before.PureOriginium, positive, "\u81f3\u7eaf\u6e90\u77f3");
            AddResourceDelta(resources, after.GoldVoucher - before.GoldVoucher, positive, "\u91d1\u5238");
            return resources;
        }

        private static void AddResourceDelta(
            List<string> resources,
            int delta,
            bool positive,
            string resourceName)
        {
            if ((positive && delta > 0) || (!positive && delta < 0))
            {
                resources.Add(resourceName + "\u00d7" + Math.Abs(delta));
            }
        }

        private static void AddScoreChangeDetail(
            List<string> details,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId)
        {
            var oldPlayer = before == null ? null : before.FindPlayer(playerId);
            var newPlayer = after == null ? null : after.FindPlayer(playerId);
            if (oldPlayer == null || newPlayer == null)
            {
                return;
            }

            var delta = newPlayer.Score - oldPlayer.Score;
            if (delta > 0)
            {
                details.Add("\u83b7\u5f97\u4e86 " + delta + " \u5206");
            }
            else if (delta < 0)
            {
                details.Add("\u5931\u53bb\u4e86 " + Math.Abs(delta) + " \u5206");
            }
        }

        private static void AddCityMoveDetail(
            List<string> details,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId)
        {
            var oldPlayer = before == null ? null : before.FindPlayer(playerId);
            var newPlayer = after == null ? null : after.FindPlayer(playerId);
            if (oldPlayer == null || newPlayer == null ||
                oldPlayer.CityLocationId == newPlayer.CityLocationId)
            {
                return;
            }

            details.Add("\u5c06\u57ce\u5e02\u4ece\u5730\u70b9 " +
                        ValueOrFallback(oldPlayer.CityLocationId, "?") +
                        " \u79fb\u52a8\u81f3\u5730\u70b9 " +
                        ValueOrFallback(newPlayer.CityLocationId, "?"));
        }

        private static void AddInfluenceChangeDetails(
            List<string> details,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId)
        {
            if (before == null || after == null)
            {
                return;
            }

            var added = CollectNewInfluenceSlots(before, after, playerId);
            var removedOwn = new List<string>();
            var removedOpponentDetails = new List<string>();
            var replacementDetails = new List<string>();
            var beforeSlots = new List<string>(before.Influences.Keys);
            beforeSlots.Sort(StringComparer.Ordinal);
            for (var i = 0; i < beforeSlots.Count; i++)
            {
                var slotId = beforeSlots[i];
                var oldInfluence = before.Influences[slotId];
                PublicInfluenceActionSnapshot newInfluence;
                if (after.Influences.TryGetValue(slotId, out newInfluence))
                {
                    if (oldInfluence.PlayerId != newInfluence.PlayerId &&
                        newInfluence.PlayerId == playerId)
                    {
                        replacementDetails.Add(
                            "\u66ff\u6362\u4e86" + DescribeInfluenceSlot(slotId) +
                            "\u7684 " + before.GetPlayerLabel(oldInfluence.PlayerId) +
                            " \u5f71\u54cd\u529b");
                    }

                    continue;
                }

                if (oldInfluence.PlayerId == playerId)
                {
                    removedOwn.Add(slotId);
                }
                else
                {
                    removedOpponentDetails.Add(
                        "\u79fb\u9664\u4e86" + DescribeInfluenceSlot(slotId) +
                        "\u7684 " + before.GetPlayerLabel(oldInfluence.PlayerId) +
                        " \u5f71\u54cd\u529b");
                }
            }

            var moveCount = Math.Min(removedOwn.Count, added.Count);
            for (var i = 0; i < moveCount; i++)
            {
                details.Add("\u5c06\u5f71\u54cd\u529b\u4ece" +
                            DescribeInfluenceSlot(removedOwn[i]) +
                            "\u79fb\u52a8\u81f3" +
                            DescribeInfluenceSlot(added[i]));
            }

            if (moveCount > 0)
            {
                removedOwn.RemoveRange(0, moveCount);
                added.RemoveRange(0, moveCount);
            }

            if (added.Count > 0)
            {
                details.Add("\u5728" + JoinTargets(added) + "\u653e\u7f6e\u4e86\u5f71\u54cd\u529b");
            }

            details.AddRange(replacementDetails);
            details.AddRange(removedOpponentDetails);
            for (var i = 0; i < removedOwn.Count; i++)
            {
                details.Add("\u79fb\u9664\u4e86" + DescribeInfluenceSlot(removedOwn[i]) +
                            "\u7684\u5df1\u65b9\u5f71\u54cd\u529b");
            }
        }

        private static List<string> CollectNewInfluenceSlots(
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId)
        {
            var slots = new List<string>();
            if (before == null || after == null)
            {
                return slots;
            }

            var afterSlots = new List<string>(after.Influences.Keys);
            afterSlots.Sort(StringComparer.Ordinal);
            for (var i = 0; i < afterSlots.Count; i++)
            {
                var slotId = afterSlots[i];
                var influence = after.Influences[slotId];
                if (influence.PlayerId == playerId && !before.Influences.ContainsKey(slotId))
                {
                    slots.Add(slotId);
                }
            }

            return slots;
        }

        private static void AddOpponentInfluenceChangeDetails(
            List<string> details,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId)
        {
            if (before == null || after == null)
            {
                return;
            }

            var slots = new List<string>(before.Influences.Keys);
            slots.Sort(StringComparer.Ordinal);
            for (var i = 0; i < slots.Count; i++)
            {
                var slotId = slots[i];
                var oldInfluence = before.Influences[slotId];
                if (oldInfluence.PlayerId == playerId)
                {
                    continue;
                }

                PublicInfluenceActionSnapshot newInfluence;
                if (after.Influences.TryGetValue(slotId, out newInfluence) &&
                    newInfluence.PlayerId == playerId)
                {
                    details.Add("\u66ff\u6362\u4e86" + DescribeInfluenceSlot(slotId) +
                                "\u7684 " + before.GetPlayerLabel(oldInfluence.PlayerId) +
                                " \u5f71\u54cd\u529b");
                }
                else if (!after.Influences.ContainsKey(slotId))
                {
                    details.Add("\u79fb\u9664\u4e86" + DescribeInfluenceSlot(slotId) +
                                "\u7684 " + before.GetPlayerLabel(oldInfluence.PlayerId) +
                                " \u5f71\u54cd\u529b");
                }
            }
        }

        private static string JoinTargets(List<string> slotIds)
        {
            var targets = new List<string>();
            for (var i = 0; i < slotIds.Count; i++)
            {
                targets.Add(DescribeInfluenceSlot(slotIds[i]));
            }

            if (targets.Count <= 1)
            {
                return targets.Count == 0 ? string.Empty : targets[0];
            }

            return string.Join("\u3001", targets.GetRange(0, targets.Count - 1).ToArray()) +
                   " \u548c" + targets[targets.Count - 1];
        }

        private static void AddRecalledCardDetail(
            List<string> details,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after,
            int playerId,
            string activatedCardId)
        {
            var oldPlayer = before == null ? null : before.FindPlayer(playerId);
            var newPlayer = after == null ? null : after.FindPlayer(playerId);
            if (oldPlayer == null || newPlayer == null)
            {
                return;
            }

            var recalledNames = new List<string>();
            foreach (var cardId in oldPlayer.DiscardCardIds)
            {
                if (cardId == activatedCardId || newPlayer.DiscardCardIds.Contains(cardId))
                {
                    continue;
                }

                var definition = CharacterCardDatabase.Get(after?.ContentState ?? before?.ContentState, cardId);
                recalledNames.Add("\u201c" + (definition == null ? cardId : definition.Name) + "\u201d");
            }

            recalledNames.Sort(StringComparer.Ordinal);
            if (recalledNames.Count > 0)
            {
                details.Add("\u4ece\u5f03\u724c\u5806\u6536\u56de\u4e86\u89d2\u8272\u724c" +
                            string.Join("\u3001", recalledNames.ToArray()));
            }
        }

        private static void AddFacilitySupplyChangeDetails(
            List<string> details,
            PublicActionStateSnapshot before,
            PublicActionStateSnapshot after)
        {
            if (before == null || after == null)
            {
                return;
            }

            var removed = new List<string>();
            foreach (var facilityId in before.FacilitySupply)
            {
                if (after.FacilitySupply.Contains(facilityId))
                {
                    continue;
                }

                var definition = FacilityCardDatabase.Get(after?.ContentState ?? before?.ContentState, facilityId);
                removed.Add("\u201c" + (definition == null ? facilityId : definition.Name) + "\u201d");
            }

            removed.Sort(StringComparer.Ordinal);
            if (removed.Count > 0)
            {
                details.Add("\u5c06\u4f9b\u5e94\u533a\u7684\u5efa\u7b51" +
                            string.Join("\u3001", removed.ToArray()) +
                            "\u9001\u56de\u724c\u5806");
            }
        }

        private static string DescribeInfluenceSlot(string slotId)
        {
            if (string.IsNullOrEmpty(slotId))
            {
                return "\u76ee\u6807\u4f4d\u7f6e";
            }

            const string locationPrefix = "location:";
            const string routePrefix = "route:";
            if (slotId.StartsWith(locationPrefix, StringComparison.Ordinal))
            {
                return "\u5730\u70b9 " + RemoveTrailingSlotIndex(slotId.Substring(locationPrefix.Length));
            }

            if (slotId.StartsWith(routePrefix, StringComparison.Ordinal))
            {
                return "\u8def\u7ebf " + RemoveTrailingSlotIndex(slotId.Substring(routePrefix.Length));
            }

            return "\u4f4d\u7f6e " + slotId;
        }

        private static string RemoveTrailingSlotIndex(string value)
        {
            var separatorIndex = value.LastIndexOf(':');
            return separatorIndex <= 0 ? value : value.Substring(0, separatorIndex);
        }

        private static void AddResource(List<string> resources, string encodedAmount, string resourceName)
        {
            int amount;
            if (int.TryParse(encodedAmount, out amount) && amount > 0)
            {
                resources.Add(resourceName + "\u00d7" + amount);
            }
        }

        private static GameEvent FindEvent(CommandResult result, GameEventKind kind)
        {
            if (result == null || result.Events == null)
            {
                return null;
            }

            for (var i = 0; i < result.Events.Count; i++)
            {
                var gameEvent = result.Events[i];
                if (gameEvent != null && gameEvent.Kind == kind)
                {
                    return gameEvent;
                }
            }

            return null;
        }

        private static GameEvent FindEventWithData(CommandResult result, string key)
        {
            if (result == null || result.Events == null)
            {
                return null;
            }

            for (var i = 0; i < result.Events.Count; i++)
            {
                var gameEvent = result.Events[i];
                if (gameEvent != null && gameEvent.Data != null && gameEvent.Data.ContainsKey(key))
                {
                    return gameEvent;
                }
            }

            return null;
        }

        private static string GetData(GameEvent gameEvent, string key)
        {
            if (gameEvent == null || gameEvent.Data == null)
            {
                return string.Empty;
            }

            string value;
            return gameEvent.Data.TryGetValue(key, out value) ? value ?? string.Empty : string.Empty;
        }

        private static string GetParameter(GameCommand command, string key)
        {
            if (command == null || command.Parameters == null)
            {
                return string.Empty;
            }

            string value;
            return command.Parameters.TryGetValue(key, out value) ? value ?? string.Empty : string.Empty;
        }

        private static string ValueOrFallback(string value, string fallback)
        {
            return string.IsNullOrEmpty(value) ? fallback : value;
        }

        private static bool ContainsChinese(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }

            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] >= '\u4e00' && value[i] <= '\u9fff')
                {
                    return true;
                }
            }

            return false;
        }
    }
}
