using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Commands;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Application.Sessions
{
    public sealed class WindowExecutionFrame
    {
        public readonly string GrantId;
        public readonly int OwnerPlayerId;
        public readonly bool AwaitingGrant, BoundaryPending;
        internal WindowExecutionFrame(string id, int owner, bool awaiting, bool boundary)
        { GrantId = id; OwnerPlayerId = owner; AwaitingGrant = awaiting; BoundaryPending = boundary; }
        public bool IsActive => !string.IsNullOrEmpty(GrantId);
        public bool BlocksSubmission => AwaitingGrant || BoundaryPending;
    }
    [Serializable]
    public sealed class WindowExecutionReadyMessage
    {
        public int PlayerId;
        public WindowExecutionSeal Seal;
    }
    [Serializable]
    public sealed class WindowExecutionRangeMessage : SimulationIdentityDto
    {
        public string GrantId;
        public int TargetPlayerId;
        public long FromOperation;
        public int MaximumCount = 4;
        public List<WindowExecutionRecord> Records = new List<WindowExecutionRecord>();
    }

    [Serializable]
    public sealed class CoordinatedReconnectMessage : SimulationIdentityDto
    {
        public string RequestId = string.Empty;
        public string GrantId = string.Empty;
        public int RequestingPlayerId;
        public int WindowOwnerPlayerId;
    }

    public sealed partial class DeterministicSimulationCoordinator
    {
        private int windowExecutionVersion;
        private long lastWindowGrantSerial;
        private WindowLocalExecution windowExecution;
        private WindowExecutionGrant activeWindowGrant;
        private bool windowSealPublished, windowReadyPublished;
        private volatile bool coordinatedReconnectBarrier;
        private int coordinatedReconnectPlayer;
        private string coordinatedReconnectRequest = string.Empty;
        private bool coordinatedReconnectReady;
        private readonly Dictionary<string, WindowLocalExecution> windowExecutions = new Dictionary<string, WindowLocalExecution>(StringComparer.Ordinal);
        private readonly Dictionary<string, WindowExecutionGrant> windowExecutionGrants = new Dictionary<string, WindowExecutionGrant>(StringComparer.Ordinal);
        private readonly List<WindowExecutionRecord> beforeWindowGrant = new List<WindowExecutionRecord>();
        public event Action<WindowExecutionGrant> WindowExecutionGranted;
        public event Action<WindowExecutionRecord> WindowExecutionRecordProduced;
        public event Action<WindowExecutionSeal> WindowExecutionSealProduced;
        public event Action<WindowExecutionReadyMessage> WindowExecutionReadyProduced;
        public event Action<WindowExecutionConfirmation> WindowExecutionConfirmed;
        public event Action<WindowExecutionRangeMessage> WindowExecutionMissingRequested;
        public event Action<WindowExecutionRangeMessage> WindowExecutionRangeProduced;
        public event Action<CoordinatedReconnectMessage> CoordinatedReconnectYieldRequested;
        public event Action<CoordinatedReconnectMessage> CoordinatedReconnectReady;

        // Host 主线程先阻止新的全局提案，worker 再收齐当前窗口；未确认的操作不能丢弃。
        public bool RequestCoordinatedReconnect(int authenticatedPlayer, string requestId)
        {
            if (!options.IsHost || authenticatedPlayer == options.LocalPlayerId || !options.FrozenPlayerIds.Contains(authenticatedPlayer) ||
                !Guid.TryParseExact(requestId, "N", out _) || IsStopped || IsRecoveringConfirmedPrefix || coordinatedReconnectBarrier) return false;
            if (OnBackgroundMainThread)
            {
                coordinatedReconnectBarrier = true;
                RetirePendingAdmissions("正在等待安全边界，原待准入操作未执行。");
                PostBackground(() => BeginCoordinatedReconnect(authenticatedPlayer, requestId));
            }
            else { coordinatedReconnectBarrier = true; BeginCoordinatedReconnect(authenticatedPlayer, requestId); }
            return true;
        }

        private void BeginCoordinatedReconnect(int player, string requestId)
        {
            if (stopped || recoveryFrozen) return;
            coordinatedReconnectPlayer = player; coordinatedReconnectRequest = requestId;
            TryPrepareCoordinatedReconnect();
        }

        private CoordinatedReconnectMessage CoordinatedReconnectNotice(string grantId = "", int owner = 0) =>
            new CoordinatedReconnectMessage { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch,
                MembershipVersion = options.MembershipVersion, RequestId = coordinatedReconnectRequest,
                RequestingPlayerId = coordinatedReconnectPlayer, GrantId = grantId, WindowOwnerPlayerId = owner };

        private void TryPrepareCoordinatedReconnect()
        {
            if (!options.IsHost || coordinatedReconnectPlayer <= 0 || coordinatedReconnectReady || stopped || recoveryFrozen) return;
            if (windowExecution != null)
            {
                if (options.IsLocallyControlledPlayer(activeWindowGrant.OwnerPlayerId)) YieldWindowForReconnect(activeWindowGrant.GrantId);
                else
                {
                    var notice = CoordinatedReconnectNotice(activeWindowGrant.GrantId, activeWindowGrant.OwnerPlayerId);
                    Emit(() => Deliver(CoordinatedReconnectYieldRequested, notice));
                }
                return;
            }
            if (queue.Count != 0 || pendingLocal != null || sequencer == null ||
                LastAppliedSequence != validatedThrough || sequencer.LastSequencedSequence != validatedThrough) return;
            // 主线程提案门闩已关闭，现有窗口和已编序尾段均已确认。
            BeginConfirmedRecovery(); coordinatedReconnectReady = true;
            var readyNotice = CoordinatedReconnectNotice();
            Emit(() => Deliver(CoordinatedReconnectReady, readyNotice));
        }

        public void YieldWindowForReconnect(string grantId)
        {
            if (string.IsNullOrEmpty(grantId)) return;
            if (OnBackgroundMainThread) { PostBackground(() => YieldWindowForReconnect(grantId)); return; }
            if (stopped || recoveryFrozen || windowExecution == null || activeWindowGrant.GrantId != grantId ||
                !options.IsLocallyControlledPlayer(activeWindowGrant.OwnerPlayerId)) return;
            try { windowExecution.Seal(true); FinishWindowExecution(windowExecution); }
            catch (InvalidOperationException) { /* 尚有缺包或执行中，下次原许可重试。 */ }
        }

        public void CancelCoordinatedReconnect(int authenticatedPlayer, string requestId)
        {
            if (!options.IsHost || authenticatedPlayer <= 0 || string.IsNullOrEmpty(requestId)) return;
            if (OnBackgroundMainThread) { PostBackground(() => CancelCoordinatedReconnect(authenticatedPlayer, requestId)); return; }
            if (coordinatedReconnectPlayer != authenticatedPlayer || coordinatedReconnectRequest != requestId || stopped) return;
            bool frozen = coordinatedReconnectReady && recoveryFrozen;
            coordinatedReconnectPlayer = 0; coordinatedReconnectRequest = string.Empty; coordinatedReconnectReady = false;
            if (frozen) CompleteConfirmedRecovery(true);
            coordinatedReconnectBarrier = false;
            if (frozen)
            {
                foreach (var record in windows.Values.Where(record => record.Open)) PublishPermission(record);
                if (permits.TryGetValue(validatedThrough, out var permit)) TryGrantWindowExecution(permit);
                else TryPermit(validatedThrough);
            }
        }

        public void ConfigureWindowExecution(int version)
        {
            if (background != null || version != 0 && version != WindowExecutionGrant.Version) throw new ArgumentException("window_execution_configuration_invalid");
            windowExecutionVersion = version;
        }
        private WindowExecutionFrame ReadWindowExecutionFrame()
        {
            if (windowExecutionVersion == 0) return null;
            if (windowExecution != null) return new WindowExecutionFrame(activeWindowGrant.GrantId, activeWindowGrant.OwnerPlayerId, false, windowExecution.NeedsBoundary || windowExecution.IsStopped);
            var eligible = ExclusiveWindow();
            return eligible == null ? null : new WindowExecutionFrame(null, eligible.AuthorizedPlayerIds[0], true, false);
        }
        private OperationWindowState ExclusiveWindow()
        {
            if (windowExecutionVersion == 0 || stopped || recoveryFrozen) return null;
            var actual = OperationWindowService.ReadOpenWindows(session.RuleState);
            var writers = actual.SelectMany(w => w.AvailablePlayerIds).Distinct().ToArray();
            if (writers.Length != 1) return null;
            return actual.FirstOrDefault(w => w.AuthorizedPlayerIds.Count == 1 && w.AuthorizedPlayerIds[0] == writers[0] && w.AvailablePlayerIds.Contains(writers[0]) &&
                (w.WindowKind == RoundMainlineNodeTypeIds.PlayerActionWindow || w.WindowKind == RoundMainlineNodeTypeIds.PlayerCleanupWindow) &&
                windows.TryGetValue(w.OperationWindowId, out var record) && record.Permitted);
        }
        // 返回true表示本通道处理（包括合法拒绝/窗口待汇合），调用方不得再把同命令送旧Host提案。
        public bool TrySubmitWindowExecution(GameCommand command, out CommandResult result)
        {
            result = null;
            if (windowExecutionVersion == 0) return false;
            var frame = OnBackgroundMainThread ? visibleBackground?.WindowExecution : ReadWindowExecutionFrame();
            if (frame == null) return false; // 多writer原并发模式维持已有全局编序。
            if (frame.BlocksSubmission || !frame.IsActive || !options.IsLocallyControlledPlayer(frame.OwnerPlayerId) ||
                command == null || command.PlayerId != frame.OwnerPlayerId)
            { result = CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.WrongPhase, "当前窗口正在等待许可或边界汇合。")); return true; }
            bool isHostBot = options.IsHost && options.IsBotPlayer(command.PlayerId);
            var validation = ValidationResult.Success;
            OperationCommandProposalDto proposal = null;
            bool created = OnBackgroundMainThread
                ? TryCreateBackgroundProposalCore(command, isHostBot, out proposal, out validation)
                : TryCreateProposalCore(command, isHostBot, out proposal, out validation);
            if (!created) { result = CommandResult.Invalid(validation); return true; }
            var owned = OperationCommandCanonicalizer.SnapshotProposal(proposal); string grantId = frame.GrantId;
            if (OnBackgroundMainThread)
            {
                if (!background.TryEnqueue(() => ExecuteWindowProposal(grantId, owned)))
                {
                    if (isHostBot) ClearBotPending(command.PlayerId, owned.Command.CommandId);
                    BackgroundMainFault("window_execution_queue_capacity", "本地规则队列已满，原命令尚未执行。");
                    result = CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.WrongPhase, "本地规则队列已满。"));
                    return true;
                }
                result = CommandResult.SuccessResult(null, "命令已交本地规则执行。"); return true;
            }
            result = ExecuteWindowProposal(grantId, owned); return true;
        }
        private CommandResult ExecuteWindowProposal(string grantId, OperationCommandProposalDto proposal)
        {
            if (stopped || recoveryFrozen || windowExecution == null || activeWindowGrant.GrantId != grantId)
                return RejectWindowProposal(proposal, ValidationResult.Failure(CommandErrorCode.WrongPhase, "原窗口许可已停止，保留原提交。"));
            long before = windowExecution.Tail;
            var applied = windowExecution.ExecuteLocal(proposal.Command.ToCommand());
            if (windowExecution.IsStopped) { Fault("window_execution_local_fault", windowExecution.FirstFault, windowExecution.FailureCommand, applied.RuleResult); return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.UnknownCommand, windowExecution.FirstFault)); }
            if (applied.Status == "backpressure")
            {
                Fault("window_execution_log_capacity", "窗口日志容量已满，保留未确认原件并停止，等待明确恢复。");
                return CommandResult.Invalid(ValidationResult.Failure(CommandErrorCode.WrongPhase, "窗口日志容量已满，原操作已保留，需恢复确认前缀。"));
            }
            if (applied.Status != "applied_locally" && applied.Status != "duplicate")
                return RejectWindowProposal(proposal, applied.RuleResult?.Validation ?? ValidationResult.Failure(CommandErrorCode.InvalidTarget,
                    applied.Status == "backpressure" ? "窗口日志容量已满，原操作已保留，请在确认边界后恢复。" : "当前窗口不能继续该操作，请保留原选择并等待边界就绪。"));
            // 单批传输达到容量时主动汇合并换批，不能把批容量变成该行动的操作次数上限。
            if (windowExecution.IsCapacityReached && !windowExecution.NeedsBoundary) windowExecution.Seal(true);
            ProduceWindowRecords(windowExecution, before); FinishWindowExecution(windowExecution);
            return applied.RuleResult ?? CommandResult.SuccessResult(null, "原命令已经执行。");
        }
        private CommandResult RejectWindowProposal(OperationCommandProposalDto proposal, ValidationResult invalid)
        {
            if (proposal.Command.PlayerId == options.LocalPlayerId) pendingLocal = null;
            var notice = new SimulationProposalResultDto { GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion,
                Proposal = proposal, Status = OperationAdmissionStatus.Rejected, ErrorCode = invalid.ErrorCode, Reason = invalid.Reason,
                ExpectedClientSubmissionSequence = proposal.Command.PlayerId == options.LocalPlayerId ? nextLocalSubmission : (sequencer?.ReadNextSubmissionSequence(proposal.Command.PlayerId) ?? 1) };
            Emit(() =>
            {
                if (proposal.Command.PlayerId == options.LocalPlayerId && background != null && backgroundPendingLocal?.Command.CommandId == proposal.Command.CommandId)
                { backgroundPendingLocal = null; backgroundPendingValidationLocal = false; }
                if (options.IsHost && options.IsBotPlayer(proposal.Command.PlayerId))
                    ClearBotPending(proposal.Command.PlayerId, proposal.Command.CommandId);
                if (proposal.Command.PlayerId == options.LocalPlayerId)
                    Deliver(SimulationProposalRejected, notice);
            });
            return CommandResult.Invalid(invalid);
        }
        private WindowExecutionGrant TryGrantWindowExecution(SimulationWindowPermitDto permit, bool emitGrantEvent = true)
        {
            if (coordinatedReconnectBarrier) { TryPrepareCoordinatedReconnect(); return null; }
            if (windowExecutionVersion == 0 || !options.IsHost || windowExecution != null || queue.Count != 0 || sequencer.LastSequencedSequence != LastAppliedSequence) return null;
            var root = ExclusiveWindow(); if (root == null) return null;
            // 慢副本仍可确认历史。独占流需要所有副本实际核对当前状态，即使刚执行的命令沿用了原窗。
            if (permit.Boundary.GlobalFenceSequence < LastAppliedSequence && !permits.TryGetValue(LastAppliedSequence, out permit))
            {
                if (!boundaries.ContainsKey(LastAppliedSequence)) CaptureBoundary();
                return null;
            }
            var grant = WindowExecutionCodec.CreateGrant(session, options, permit, root.AuthorizedPlayerIds[0], root.OperationWindowId,
                checked(lastWindowGrantSerial + 1), sequencer.ReadNextSubmissionSequence(root.AuthorizedPlayerIds[0]));
            if (!sequencer.TryReserveWindowExecution(grant.GrantId, grant.BaseGlobalSequence, grant.BasePrefixDigest)) return null;
            try
            {
                InstallWindowExecution(grant);
                var owned = WindowExecutionCodec.Copy(grant);
                if (emitGrantEvent) Emit(() => Deliver(WindowExecutionGranted, owned));
                return owned;
            }
            catch { sequencer.ReleaseWindowExecution(grant.GrantId); throw; }
        }
        public void ReceiveWindowExecutionGrant(WindowExecutionGrant value)
        {
            if (value == null || options.IsHost || !Identity(value.GameId, value.SimulationEpoch, value.MembershipVersion)) return;
            var owned = WindowExecutionCodec.Copy(value);
            if (OnBackgroundMainThread) { PostBackground(() => ReceiveWindowExecutionGrant(owned)); return; }
            try
            {
                if (owned.GrantId != WindowExecutionCodec.GrantDigest(owned)) throw new ArgumentException("window_execution_grant_digest_conflict");
                if (windowExecutions.ContainsKey(owned.GrantId)) return;
                InstallWindowExecution(owned);
                foreach (var record in beforeWindowGrant.Where(r => r.GrantId == owned.GrantId).ToArray()) { beforeWindowGrant.Remove(record); ReceiveWindowExecutionRecord(0, true, record); }
            }
            catch (Exception ex) { Fault("window_execution_grant_invalid", ex.Message); }
        }
        private void InstallWindowExecution(WindowExecutionGrant grant)
        {
            if (stopped || recoveryFrozen || windowExecution != null || grant.GrantSerial <= lastWindowGrantSerial || grant.BaseGlobalSequence != LastAppliedSequence ||
                grant.ContentPackHash != options.ContentPackHash || !WindowExecutionCodec.Same(grant.RequiredReplicaIds, options.RequiredReplicaIds) ||
                windowExecutions.Count >= options.MaximumBoundaryFacts) throw new InvalidOperationException("window_execution_grant_order_or_identity");
            if (!replica.TryReadAppliedPrefix(LastAppliedSequence, out var prefix) || prefix != grant.BasePrefixDigest) throw new InvalidOperationException("window_execution_base_prefix_conflict");
            foreach (var fact in grant.BaseWindows)
            {
                var progress = replica.ReadWindowProgress(fact.Window.OperationWindowId);
                if (progress.LastWindowCommandSequence != fact.FinalCommandSequence || progress.PrefixDigest != fact.WindowPrefixDigest ||
                    !windows.TryGetValue(fact.Window.OperationWindowId, out var registered) || registered.Descriptor.WindowContractDigest != fact.Window.WindowContractDigest)
                    throw new InvalidOperationException("window_execution_base_window_conflict");
            }
            var confirmedIds = replica.ReadAppliedCommandIds();
            int remaining = options.MaximumLogCommands - confirmedIds.Length;
            var stream = new WindowLocalExecution(session, grant, options.LocalPlayerId, options.IsHost, sequencer,
                confirmedIds, Math.Min(options.MaximumWindowBatchCommands, remaining),
                options.IsHost ? (Func<string, int, OperationCommandProposalDto, OperationCommandAdmissionResult>)sequencer.AdmitWindowExecutionProposal : null, false,
                options.BotPlayerIds);
            stream.TimingOwner = this;
            activeWindowGrant = WindowExecutionCodec.Copy(grant); windowExecution = stream; lastWindowGrantSerial = grant.GrantSerial;
            windowSealPublished = windowReadyPublished = false; windowExecutions.Add(grant.GrantId, stream); windowExecutionGrants.Add(grant.GrantId, WindowExecutionCodec.Copy(grant));
            stream.CommandExecuted += (record, result) => RecordWindowExecution(stream, record, result);
            foreach (var record in windows.Values.Where(w => w.Open)) PublishPermission(record);
        }
        private void RecordWindowExecution(WindowLocalExecution stream, WindowExecutionRecord record, CommandResult result)
        {
            var receipt = replica.RecordWindowExecution(record.Ordered, result);
            if (receipt.Status != OperationReplicaStatus.Applied) throw new InvalidOperationException(receipt.ErrorCode + ":" + receipt.Reason);
            if (record.Ordered.Command.PlayerId == options.LocalPlayerId) { nextLocalSubmission = record.Ordered.ClientSubmissionSequence + 1; pendingLocal = null; }
            else if (options.IsHost && options.IsBotPlayer(record.Ordered.Command.PlayerId))
                ClearBotPending(record.Ordered.Command.PlayerId, record.Ordered.Command.CommandId);
            RefreshWindows(false);
            // 本人后继请求继承已确认根窗许可；原TryResolveCommandContext仍校验真实因果归属。
            var root = session.RuleState.EffectRuntime.OperationWindows.Find(w => w.OperationWindowId == activeWindowGrant.RootWindowId);
            if (record.BoundaryReason == "" && root != null)
                foreach (var w in OperationWindowService.ReadOpenWindows(session.RuleState).Where(w => w.SourceMainNodeId == root.SourceMainNodeId && w.AvailablePlayerIds.Count > 0 &&
                    w.AuthorizedPlayerIds.All(p => p == activeWindowGrant.OwnerPlayerId) && w.AvailablePlayerIds.All(p => p == activeWindowGrant.OwnerPlayerId)))
                    if (windows.TryGetValue(w.OperationWindowId, out var inherited)) inherited.Permitted = true;
            foreach (var w in windows.Values.Where(w => w.Open)) PublishPermission(w);
            PublishApplied(record.Ordered, result);
        }
        private void ProduceWindowRecords(WindowLocalExecution stream, long previousTail)
        {
            var grant = windowExecutionGrants.First(p => ReferenceEquals(windowExecutions[p.Key], stream)).Value;
            if (!options.IsHost && grant.OwnerPlayerId != options.LocalPlayerId) return;
            foreach (var record in stream.ReadRange(previousTail + 1, options.MaximumLogCommands)) { var owned = record; Emit(() => Deliver(WindowExecutionRecordProduced, owned)); }
        }
        public void ReceiveWindowExecutionRecord(int verifiedSourcePlayer, bool authenticatedHost, WindowExecutionRecord value)
        {
            if (value?.Ordered == null || !Identity(value.Ordered.GameId, value.Ordered.SimulationEpoch, value.Ordered.MembershipVersion)) return;
            var owned = WindowExecutionCodec.Copy(value);
            if (OnBackgroundMainThread) { PostBackground(() => ReceiveWindowExecutionRecord(verifiedSourcePlayer, authenticatedHost, owned)); return; }
            if (stopped || recoveryFrozen) return;
            if (!windowExecutions.TryGetValue(owned.GrantId, out var stream))
            {
                if (options.IsHost || !authenticatedHost) return;
                if (beforeWindowGrant.Count >= options.MaximumQueuedCommands) { Fault("window_execution_before_grant_capacity", "缺少窗口许可，保留已有原件。"); return; }
                beforeWindowGrant.Add(owned); var request = RangeIdentity(owned.GrantId, 0, 0); Emit(() => Deliver(WindowExecutionMissingRequested, request)); return;
            }
            long before = stream.Tail; var result = stream.Receive(verifiedSourcePlayer, authenticatedHost, owned);
            if (stream.IsStopped) { Fault("window_execution_replay_fault", stream.FirstFault, owned.Ordered); return; }
            if (result.Status == "rejected") return;
            ProduceWindowRecords(stream, before); FinishWindowExecution(stream);
        }
        private void FinishWindowExecution(WindowLocalExecution stream, WindowExecutionSeal checkedReady = null)
        {
            if (stream == null || !ReferenceEquals(stream, windowExecution) || stopped || recoveryFrozen) return;
            if (stream.MissingRange().HasValue) { RequestWindowGap(stream); return; }
            if (pendingReplicaSeals.TryGetValue(activeWindowGrant.GrantId, out var requested) && stream.Tail == requested.OperationCount)
            {
                checkedReady = stream.BuildReady(requested);
                if (checkedReady == null) { Fault("window_execution_seal_conflict", stream.FirstFault); return; }
                pendingReplicaSeals.Remove(activeWindowGrant.GrantId);
            }
            if (!stream.NeedsBoundary) return;
            var seal = stream.SealForLocalReady(out var freshLocalReady);
            if (!windowSealPublished && (options.IsHost || options.LocalPlayerId == activeWindowGrant.OwnerPlayerId))
            {
                windowSealPublished = true;
                var owned = WindowExecutionCodec.Copy(seal);
                bool sealCallbackMayRunNow = !deferNotifications && (background == null || !background.IsWorkerThread);
                Emit(() => Deliver(WindowExecutionSealProduced, owned));
                // 同步订阅可能进入规则层。回调返回后重新核对本端状态。
                checkedReady = null;
                if (sealCallbackMayRunNow) freshLocalReady = null;
            }
            if (!windowReadyPublished)
            {
                // 同一 owner 调用中刚验证过的封口可直接发送；下一次消息仍独立校验。
                var local = checkedReady ?? freshLocalReady ?? stream.BuildReady(seal);
                if (local == null) { Fault("window_execution_boundary_conflict", stream.FirstFault); return; }
                windowReadyPublished = true;
                if (options.IsHost) stream.ReceiveReady(options.LocalPlayerId, local);
                else { var readyMessage = new WindowExecutionReadyMessage { PlayerId = options.LocalPlayerId, Seal = local }; Emit(() => Deliver(WindowExecutionReadyProduced, readyMessage)); }
            }
            if (options.IsHost)
            {
                foreach (var item in pendingWindowReady.Where(item => item.Message.Seal.GrantId == activeWindowGrant.GrantId).ToArray())
                {
                    pendingWindowReady.Remove(item);
                    if (!stream.ReceiveReady(item.Player, item.Message.Seal)) { Fault("window_execution_ready_conflict", stream.FirstFault ?? "原边界Ready与完整尾巴不一致。"); return; }
                }
                var confirmation = stream.TryConfirm();
                if (confirmation != null)
                {
                    validatedThrough = LastAppliedSequence; CaptureConfirmedFacts(replica.GetAppliedCommand(validatedThrough)?.Command.CommandId);
                    stream.CompactAfterConfirmation();
                    sequencer.ReleaseWindowExecution(activeWindowGrant.GrantId); windowExecution = null; activeWindowGrant = null;
                    // 单屏障直通：全员已在同一 GlobalSequence 完成 RuleDigest/PrefixDigest 核验，直接合成边界许可并尝试捎带下一个独占窗口授权。
                    var confirmedPermit = TryCaptureConfirmedWindowPermit(confirmation.Seal, confirmation.ReadyReplicaIds);
                    if (confirmedPermit != null)
                    {
                        confirmation.ConfirmedPermit = ClonePermit(confirmedPermit);
                        if (!coordinatedReconnectBarrier)
                        {
                            var nextGrant = TryGrantWindowExecution(confirmedPermit, emitGrantEvent: false);
                            if (nextGrant != null) confirmation.NextGrant = nextGrant;
                        }
                    }
                    var notice = WindowExecutionCodec.Copy(confirmation); Emit(() => Deliver(WindowExecutionConfirmed, notice));
                    TryPrepareCoordinatedReconnect();
                    if (confirmedPermit == null) CaptureBoundary(confirmation.Seal);
                    PublishHostValidation();
                }
            }
        }

        private SimulationWindowPermitDto TryCaptureConfirmedWindowPermit(WindowExecutionSeal seal, IEnumerable<string> readyReplicas)
        {
            if (!options.IsHost || stopped || recoveryFrozen || seal == null) return null;
            long fence = LastAppliedSequence;
            if (seal.GlobalSequence != fence || validatedThrough < fence) return null;
            if (!replica.TryReadAppliedPrefix(fence, out var hostPrefix) || hostPrefix != seal.PrefixDigest) return null;
            if (!boundaries.TryGetValue(fence, out var boundary))
            {
                if (boundaries.Count >= options.MaximumBoundaryFacts) throw new InvalidOperationException("boundary_capacity");
                boundary = BuildLocalBoundary(fence, hostPrefix, seal.RuleDigest);
                boundaries.Add(fence, boundary);
                CaptureBoundarySaveCheckpoint(fence);
            }
            if (permits.TryGetValue(fence, out var existingPermit)) return existingPermit;
            foreach (var fact in boundary.Windows.Where(fact => fact.IsClosed))
            {
                var accepted = sequencer.ReadWindowProgress(fact.Window.OperationWindowId);
                if (accepted.LastWindowCommandSequence != fact.FinalCommandSequence || accepted.CommandCount != fact.CommandCount || accepted.PrefixDigest != fact.WindowPrefixDigest)
                { Fault("closed_window_tail_conflict", "窗口关闭前缀后仍存在已接受尾段，不能放行后继。"); return null; }
            }
            var permit = new SimulationWindowPermitDto
            {
                GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion,
                Boundary = OperationCommandCanonicalizer.SnapshotBoundary(boundary),
                HostValidatedThroughSequence = fence, HostValidationPrefixDigest = hostPrefix,
                ReadyReplicaIds = (readyReplicas ?? options.RequiredReplicaIds).OrderBy(id => id, StringComparer.Ordinal).ToList()
            };
            permits.Add(fence, permit); ready.Remove(fence);
            AdvancePermittedSaveCheckpoint(fence); PublishWindowSavePoints(); ApplyPermit(permit);
            return permit;
        }

        private void ApplyConfirmedWindowPermitOnClient(WindowExecutionSeal seal, SimulationWindowPermitDto permit, WindowExecutionGrant nextGrant)
        {
            if (options.IsHost || stopped || permit == null) return;
            try
            {
                var ownedPermit = ClonePermit(permit);
                if (ownedPermit.ProtocolVersion != OperationCommandProtocol.Version ||
                    !Identity(ownedPermit.GameId, ownedPermit.SimulationEpoch, ownedPermit.MembershipVersion) ||
                    ownedPermit.Boundary == null || !Identity(ownedPermit.Boundary.GameId, ownedPermit.Boundary.SimulationEpoch, ownedPermit.Boundary.MembershipVersion) ||
                    ownedPermit.HostValidatedThroughSequence != ownedPermit.Boundary.GlobalFenceSequence ||
                    ownedPermit.HostValidationPrefixDigest != ownedPermit.Boundary.CommandPrefixDigest ||
                    ownedPermit.ReadyReplicaIds == null || !WindowExecutionCodec.Same(ownedPermit.ReadyReplicaIds, options.RequiredReplicaIds))
                    throw new ArgumentException("confirmed_permit_invalid");
                long fence = ownedPermit.Boundary.GlobalFenceSequence;
                if (fence != LastAppliedSequence || fence != seal.GlobalSequence)
                    throw new ArgumentException("confirmed_permit_fence_mismatch");
                if (!replica.TryReadAppliedPrefix(fence, out var localPrefix) || localPrefix != ownedPermit.HostValidationPrefixDigest)
                    throw new ArgumentException("confirmed_permit_prefix_mismatch");
                if (!boundaries.TryGetValue(fence, out var localBoundary))
                {
                    if (boundaries.Count >= options.MaximumBoundaryFacts) throw new InvalidOperationException("boundary_capacity");
                    string ruleDigest = !GameStateCloneService.HasTimingObserver ? seal.RuleDigest : ComputeBoundaryRuleDigest(null);
                    localBoundary = BuildLocalBoundary(fence, localPrefix, ruleDigest);
                    boundaries.Add(fence, localBoundary);
                    CaptureBoundarySaveCheckpoint(fence);
                }
                if (localBoundary.FactDigest != ownedPermit.Boundary.FactDigest)
                { Fault("boundary_mismatch", "同前缀窗口或规则摘要不一致。"); return; }
                if (!permits.ContainsKey(fence))
                {
                    if (permits.Count >= options.MaximumBoundaryFacts) throw new InvalidOperationException("permit_capacity");
                    permits.Add(fence, ownedPermit);
                }
                if (!ApplyPermit(ownedPermit)) return;
                if (nextGrant != null)
                {
                    var ownedGrant = WindowExecutionCodec.Copy(nextGrant);
                    if (ownedGrant.GrantId != WindowExecutionCodec.GrantDigest(ownedGrant))
                        throw new ArgumentException("window_execution_grant_digest_conflict");
                    if (!windowExecutions.ContainsKey(ownedGrant.GrantId))
                    {
                        InstallWindowExecution(ownedGrant);
                        foreach (var record in beforeWindowGrant.Where(r => r.GrantId == ownedGrant.GrantId).ToArray())
                        { beforeWindowGrant.Remove(record); ReceiveWindowExecutionRecord(0, true, record); }
                    }
                }
            }
            catch (Exception exception) { Fault("window_execution_confirmation_permit_invalid", exception.Message); }
        }
        public void ReceiveWindowExecutionSeal(int verifiedOwner, bool authenticatedHost, WindowExecutionSeal value)
        {
            if (value == null) return; var owned = WindowExecutionCodec.Copy(value);
            if (OnBackgroundMainThread) { PostBackground(() => ReceiveWindowExecutionSeal(verifiedOwner, authenticatedHost, owned)); return; }
            if (stopped || recoveryFrozen || !windowExecutions.TryGetValue(owned.GrantId, out var stream)) return;
            if (!ReferenceEquals(stream, windowExecution) && stream.HasConfirmedSeal)
            {
                if (options.IsHost ? verifiedOwner != windowExecutionGrants[owned.GrantId].OwnerPlayerId : !authenticatedHost) return;
                stream.ReceiveConfirmedSeal(owned);
                if (stream.IsStopped) Fault("window_execution_seal_conflict", stream.FirstFault);
                return;
            }
            WindowExecutionSeal checkedReady = null;
            if (options.IsHost) stream.ReceiveSeal(verifiedOwner, owned);
            else if (!authenticatedHost) return;
            else if (stream.Tail == owned.OperationCount)
            {
                checkedReady = stream.BuildReady(owned);
                if (checkedReady == null) { Fault("window_execution_seal_conflict", stream.FirstFault); return; }
            }
            // 缺包副本从已认证Host接收尾号，借ReceiveSeal的同一有界校验登记待补尾巴。
            if (!options.IsHost && stream.Tail < owned.OperationCount) { pendingReplicaSeals[owned.GrantId] = owned; RequestWindowGap(stream, owned.OperationCount); return; }
            if (stream.IsStopped) { Fault("window_execution_seal_conflict", stream.FirstFault); return; }
            FinishWindowExecution(stream, checkedReady);
        }
        private readonly Dictionary<string, WindowExecutionSeal> pendingReplicaSeals = new Dictionary<string, WindowExecutionSeal>(StringComparer.Ordinal);
        public void ReceiveWindowExecutionReady(int verifiedSource, WindowExecutionReadyMessage value)
        {
            if (value?.Seal == null || !options.IsHost || value.PlayerId != verifiedSource) return; var owned = WindowExecutionCodec.Copy(value);
            if (OnBackgroundMainThread) { PostBackground(() => ReceiveWindowExecutionReady(verifiedSource, owned)); return; }
            if (stopped || !windowExecutions.TryGetValue(owned.Seal.GrantId, out var stream)) return;
            if (!stream.ReceiveReady(verifiedSource, owned.Seal))
            {
                if (stream.IsStopped) Fault("window_execution_ready_conflict", stream.FirstFault);
                else if (!pendingWindowReady.Any(r => r.Player == verifiedSource && r.Message.Seal.SealDigest == owned.Seal.SealDigest))
                {
                    if (pendingWindowReady.Count >= options.MaximumQueuedCommands) { Fault("window_execution_ready_capacity", "待核对边界收据已满，保留原件。"); return; }
                    pendingWindowReady.Add((verifiedSource, owned));
                }
                return;
            }
            FinishWindowExecution(stream);
        }
        private readonly List<(int Player, WindowExecutionReadyMessage Message)> pendingWindowReady = new List<(int, WindowExecutionReadyMessage)>();
        public void ReceiveWindowExecutionConfirmation(WindowExecutionConfirmation value)
        {
            if (value?.Seal == null || options.IsHost) return; var owned = WindowExecutionCodec.Copy(value);
            if (OnBackgroundMainThread) { PostBackground(() => ReceiveWindowExecutionConfirmation(owned)); return; }
            if (stopped || !windowExecutions.TryGetValue(owned.Seal.GrantId, out var stream) || !ReferenceEquals(stream, windowExecution)) return;
            bool mayReuseDigest = !GameStateCloneService.HasTimingObserver;
            if (!stream.ReceiveConfirmation(true, owned)) { Fault("window_execution_confirmation_conflict", stream.FirstFault ?? "确认边界不匹配本机实际尾巴。"); return; }
            stream.CompactAfterConfirmation();
            windowExecution = null; activeWindowGrant = null;
            if (owned.ConfirmedPermit != null) ApplyConfirmedWindowPermitOnClient(owned.Seal, owned.ConfirmedPermit, owned.NextGrant);
            else CaptureBoundary(mayReuseDigest ? owned.Seal : null);
        }

        internal bool ComputeNeedsWindowReplicationRetry()
        {
            if (windowExecutionVersion == 0 || stopped) return false;
            if (coordinatedReconnectPlayer > 0 && !coordinatedReconnectReady) return true;
            if (windowExecution == null) return false;
            if (options.IsHost && windowExecution.Tail == 0) return true;
            if (pendingReplicaSeals.Count > 0 || pendingWindowReady.Count > 0) return true;
            if (windowExecution.MissingRange().HasValue) return true;
            if (windowExecution.NeedsBoundary && (!windowSealPublished || !windowReadyPublished)) return true;
            return false;
        }

        public bool HasPendingWindowExecutionRetry => OnBackgroundMainThread
            ? visibleBackground?.NeedsWindowReplicationRetry == true || coordinatedReconnectBarrier
            : ComputeNeedsWindowReplicationRetry();
        private WindowExecutionRangeMessage RangeIdentity(string grantId, long from, int target) => new WindowExecutionRangeMessage {
            GameId = options.GameId, SimulationEpoch = options.SimulationEpoch, MembershipVersion = options.MembershipVersion, GrantId = grantId, TargetPlayerId = target, FromOperation = from };
        private void RequestWindowGap(WindowLocalExecution stream, long requiredTail = 0)
        {
            var gap = stream.MissingRange(); long from = gap?.From ?? (requiredTail > stream.Tail ? stream.Tail + 1 : 0); if (from == 0) return;
            var request = RangeIdentity(activeWindowGrant.GrantId, from, options.IsHost ? activeWindowGrant.OwnerPlayerId : 0); Emit(() => Deliver(WindowExecutionMissingRequested, request));
        }
        public void RetryWindowExecutionReplication()
        {
            if (windowExecutionVersion == 0) return;
            if (OnBackgroundMainThread) { PostBackground(RetryWindowExecutionReplication); return; }
            TryPrepareCoordinatedReconnect();
            if (stopped || windowExecution == null) return;
            if (options.IsHost && windowExecution.Tail == 0) { var grant = WindowExecutionCodec.Copy(activeWindowGrant); Emit(() => Deliver(WindowExecutionGranted, grant)); }
            if (pendingReplicaSeals.TryGetValue(activeWindowGrant.GrantId, out var seal))
            { if (windowExecution.Tail < seal.OperationCount) RequestWindowGap(windowExecution, seal.OperationCount); else { pendingReplicaSeals.Remove(activeWindowGrant.GrantId); ReceiveWindowExecutionSeal(0, true, seal); } }
            RequestWindowGap(windowExecution);
            foreach (var item in pendingWindowReady.ToArray()) { pendingWindowReady.Remove(item); ReceiveWindowExecutionReady(item.Player, item.Message); }
            FinishWindowExecution(windowExecution);
        }
        public void ReceiveWindowExecutionMissing(int verifiedSource, bool authenticatedHost, WindowExecutionRangeMessage request)
        {
            if (request == null || !Identity(request.GameId, request.SimulationEpoch, request.MembershipVersion) || request.MaximumCount < 1 || request.MaximumCount > 4 ||
                (options.IsHost ? !options.FrozenPlayerIds.Contains(verifiedSource) : !authenticatedHost)) return;
            var owned = WindowExecutionCodec.Copy(request); if (OnBackgroundMainThread) { PostBackground(() => ReceiveWindowExecutionMissing(verifiedSource, authenticatedHost, owned)); return; }
            if (!windowExecutions.TryGetValue(owned.GrantId, out var stream)) return;
            if (owned.FromOperation == 0) { if (options.IsHost) { var grant = WindowExecutionCodec.Copy(windowExecutionGrants[owned.GrantId]); Emit(() => Deliver(WindowExecutionGranted, grant)); } return; }
            var response = RangeIdentity(owned.GrantId, owned.FromOperation, options.IsHost ? verifiedSource : 0);
            response.Records = stream.ReadRange(owned.FromOperation, owned.MaximumCount).ToList(); Emit(() => Deliver(WindowExecutionRangeProduced, response));
        }
        public void ReceiveWindowExecutionRange(int verifiedSource, bool authenticatedHost, WindowExecutionRangeMessage value)
        {
            if (value?.Records == null || value.Records.Count > 4 || !Identity(value.GameId, value.SimulationEpoch, value.MembershipVersion)) return;
            foreach (var record in value.Records) if (record != null && record.GrantId == value.GrantId) ReceiveWindowExecutionRecord(verifiedSource, authenticatedHost, record);
        }
        private IEnumerable<OrderedOperationCommandDto> ReadUnconfirmedWindowTail() => windowExecutions.Values.Where(s => s.GlobalSequence > validatedThrough).SelectMany(s => s.ReadRange(1, options.MaximumLogCommands))
            .Where(r => r.Ordered.GlobalCommandSequence > validatedThrough).Select(r => OperationCommandCanonicalizer.SnapshotOrdered(r.Ordered));
    }
}
