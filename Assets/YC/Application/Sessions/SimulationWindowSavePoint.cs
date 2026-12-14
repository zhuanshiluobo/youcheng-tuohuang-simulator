using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Application.Sessions
{
    // 本机固定保存句柄，不是网络/磁盘协议；不会引用后续活动状态。
    public sealed class SimulationWindowSavePoint
    {
        internal static bool IsFormalSaveWindow(OperationWindowState window)
            => DeterministicSimulationCoordinator.IsFormalSaveWindow(window);
        internal static bool IsSaveTerminal(GameState state)
            => DeterministicSimulationCoordinator.IsSaveTerminal(state);

        private readonly SimulationPublishedCheckpoint checkpoint;
        private readonly bool stable;
        private bool confirmed;
        public string Id { get; }
        public string GameId { get; }
        public string ContentHash { get; }
        public string MapId { get; }
        public int Round { get; }
        public int LocalPlayerId { get; }
        public long SimulationEpoch { get; }
        public long GlobalSequence { get; }
        public bool IsTerminal { get; }
        public IReadOnlyList<string> ClosedWindowIds { get; }
        internal SimulationWindowSavePoint(SimulationPublishedCheckpoint checkpoint,
            DeterministicSimulationSessionOptions options, IEnumerable<string> closed, bool terminal)
        {
            this.checkpoint = checkpoint;
            var point = checkpoint.Point;
            GameId = options.GameId; ContentHash = options.ContentPackHash; LocalPlayerId = options.LocalPlayerId;
            SimulationEpoch = options.SimulationEpoch; GlobalSequence = checkpoint.ConfirmedSequence;
            MapId = point.CapturedState.MapId; Round = point.CapturedState.Round; IsTerminal = terminal;
            ClosedWindowIds = closed.OrderBy(id => id, StringComparer.Ordinal).Distinct().ToList().AsReadOnly();
            Id = WindowExecutionCodec.Hash("yc.formal-window-save.v1", GameId, SimulationEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                GlobalSequence.ToString(System.Globalization.CultureInfo.InvariantCulture), checkpoint.PrefixDigest, terminal ? "terminal" : "window_end", WindowExecutionCodec.Hash(ClosedWindowIds.ToArray()));
            stable = EffectTreeExecutor.IsStableForSave(point.CapturedState);
        }
        internal void Confirm() { confirmed = true; }
        public Task<SimulationRecoveryCheckpointDto> CreateCheckpointAsync()
        {
            if (!confirmed || !stable) return Task.FromException<SimulationRecoveryCheckpointDto>(new InvalidOperationException("window_save_point_not_confirmed_or_stable"));
            return checkpoint.CreateAsync(SimulationEpoch + 1);
        }
    }

    // 出队仅发生在写盘成功之后；失败和重复通知都不丢失原固定点。
    public sealed class WindowAutoSaveQueue
    {
        private readonly Queue<SimulationWindowSavePoint> pending = new Queue<SimulationWindowSavePoint>();
        private readonly HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
        public int Count => pending.Count;
        public bool Enqueue(SimulationWindowSavePoint point)
        { if (point == null || !seen.Add(point.Id)) return false; pending.Enqueue(point); return true; }
        public bool TryPeek(out SimulationWindowSavePoint point) { point = pending.Count == 0 ? null : pending.Peek(); return point != null; }
        public void Complete(string id)
        { if (pending.Count == 0 || pending.Peek().Id != id) throw new InvalidOperationException("auto_save_completion_order_mismatch"); pending.Dequeue(); }
    }

    public sealed partial class DeterministicSimulationCoordinator
    {
        private readonly SortedDictionary<long, SimulationWindowSavePoint> pendingWindowSaves = new SortedDictionary<long, SimulationWindowSavePoint>();
        private readonly HashSet<long> publishedWindowSaves = new HashSet<long>();
        private readonly SortedDictionary<long, SimulationPublishedCheckpoint> pendingBoundaryCheckpoints = new SortedDictionary<long, SimulationPublishedCheckpoint>();
        private SimulationPublishedCheckpoint latestPermittedSaveCheckpoint;
        private long lastPublishedWindowSaveFence = -1;
        private int lastObservedSaveRound;
        private bool saveTerminalObserved;
        public event Action<SimulationWindowSavePoint> AutomaticSavePointConfirmed;

        internal static bool IsFormalSaveWindow(OperationWindowState window) => window != null && string.IsNullOrEmpty(window.ParentOperationWindowId) &&
            !string.IsNullOrEmpty(window.SourceEffectId) && (window.WindowKind == RoundMainlineNodeTypeIds.PlayerActionWindow ||
            window.WindowKind == RoundMainlineNodeTypeIds.PlayerCleanupWindow || window.WindowKind == RoundMainlineNodeTypeIds.CharacterCover ||
            window.WindowKind == RoundMainlineNodeTypeIds.Collection || window.WindowKind == "entrance_player" || window.WindowKind == "enterprise_selection");
        internal static bool IsSaveTerminal(GameState state) => state.FinalScoring?.IsResolved == true && (state.Phase == GamePhase.GameOver || state.Phase == GamePhase.FinalScoring);
        private static bool FormalSaveWindow(OperationWindowState window) => IsFormalSaveWindow(window);
        private static bool SaveTerminal(GameState state) => IsSaveTerminal(state);

        private SimulationPublishedCheckpoint BuildCheckpointAtCurrentApplied(long sequence)
        {
            var command = sequence > options.CheckpointGlobalSequence ? replica.GetAppliedCommand(sequence) : null;
            var frozen = session.ReadLatestBackgroundRecoveryPoint();
            if (command != null && frozen.CommandId != command.Command.CommandId)
                throw new InvalidOperationException("window_save_capture_missing");
            string prefixDigest;
            Func<List<SimulationConfirmedCommandReceiptDto>> exportReceipts;
            if (IsBackgroundExecutionEnabled)
            {
                var history = replica.CapturePublishedHistory(sequence, checkpointStateRevision);
                prefixDigest = history.PrefixDigest;
                exportReceipts = history.ExportConfirmedReceipts;
            }
            else
            {
                if (!replica.TryReadAppliedPrefix(sequence, out prefixDigest))
                    throw new InvalidOperationException("confirmed_prefix_missing");
                var receipts = replica.ReadConfirmedReceipts(sequence);
                exportReceipts = () => receipts.Select(OperationCommandCanonicalizer.SnapshotConfirmedReceipt).ToList();
            }
            var windowFacts = new List<SimulationWindowFactDto>(windows.Count);
            foreach (var w in windows.Values)
            {
                var progress = replica.ReadWindowProgress(w.Descriptor.OperationWindowId);
                windowFacts.Add(new SimulationWindowFactDto
                {
                    Window = w.Descriptor, AvailablePlayerIds = w.Available.ToList(), IsClosed = !w.Open,
                    FinalCommandSequence = progress.LastWindowCommandSequence, CommandCount = progress.CommandCount, WindowPrefixDigest = progress.PrefixDigest
                });
            }
            return new SimulationPublishedCheckpoint(frozen, options, sequence, prefixDigest, windowFacts, exportReceipts);
        }

        private void CaptureBoundarySaveCheckpoint(long fence)
        {
            if (fence != LastAppliedSequence || pendingBoundaryCheckpoints.ContainsKey(fence)) return;
            if (pendingBoundaryCheckpoints.Count >= options.MaximumBoundaryFacts)
                pendingBoundaryCheckpoints.Remove(pendingBoundaryCheckpoints.Keys.First());
            pendingBoundaryCheckpoints.Add(fence, BuildCheckpointAtCurrentApplied(fence));
        }

        private void AdvancePermittedSaveCheckpoint(long fence)
        {
            if (pendingBoundaryCheckpoints.TryGetValue(fence, out var checkpoint) &&
                (latestPermittedSaveCheckpoint == null || fence >= latestPermittedSaveCheckpoint.ConfirmedSequence))
                latestPermittedSaveCheckpoint = checkpoint;
            foreach (var key in pendingBoundaryCheckpoints.Keys.Where(k => k <= fence).ToList())
                pendingBoundaryCheckpoints.Remove(key);
        }

        private void CaptureWindowSaveCandidate(IReadOnlyList<string> closed, bool terminal, bool roundAdvanced = false)
        {
            if (LastAppliedSequence <= options.CheckpointGlobalSequence || closed.Count == 0 && !terminal && !roundAdvanced) return;
            long fence = LastAppliedSequence;
            if (fence <= lastPublishedWindowSaveFence || pendingWindowSaves.ContainsKey(fence) || publishedWindowSaves.Contains(fence)) return;
            if (!pendingBoundaryCheckpoints.TryGetValue(fence, out var checkpoint))
            {
                checkpoint = BuildCheckpointAtCurrentApplied(fence);
                if (pendingBoundaryCheckpoints.Count >= options.MaximumBoundaryFacts)
                    pendingBoundaryCheckpoints.Remove(pendingBoundaryCheckpoints.Keys.First());
                pendingBoundaryCheckpoints.Add(fence, checkpoint);
            }
            pendingWindowSaves.Add(fence, new SimulationWindowSavePoint(checkpoint, options, closed, terminal));
        }
        private void PublishWindowSavePoints()
        {
            if (pendingWindowSaves.Count == 0 || permits.Count == 0) return;
            long maxPermittedFence = permits.Keys.Max();
            List<string> supersededClosed = null;
            bool supersededTerminal = false;
            bool hadSuperseded = false;

            // 按围栏升序发布已全员确认的自动保存点：
            // 1. 绝不早于全员许可发布；
            // 2. 严格单调递增（lastPublishedWindowSaveFence），防止迟到的旧许可覆盖同局更新的自动档；
            // 3. 若旧候选点已被更大的全员确认围栏越过（跳号/并发推进），不再阻塞队头，而是合并提升至最新全员确认检查点发布。
            while (pendingWindowSaves.Count > 0)
            {
                var next = pendingWindowSaves.First();
                long fence = next.Key;
                if (fence > maxPermittedFence) break;
                pendingWindowSaves.Remove(fence);
                if (fence <= lastPublishedWindowSaveFence) continue;
                if (permits.ContainsKey(fence))
                {
                    if (!publishedWindowSaves.Add(fence)) continue;
                    var point = next.Value;
                    point.Confirm();
                    lastPublishedWindowSaveFence = fence;
                    Emit(() => Deliver(AutomaticSavePointConfirmed, point));
                    continue;
                }
                hadSuperseded = true;
                supersededTerminal |= next.Value.IsTerminal;
                if (next.Value.ClosedWindowIds != null && next.Value.ClosedWindowIds.Count > 0)
                {
                    supersededClosed ??= new List<string>();
                    supersededClosed.AddRange(next.Value.ClosedWindowIds);
                }
            }

            if (hadSuperseded && maxPermittedFence > lastPublishedWindowSaveFence &&
                latestPermittedSaveCheckpoint != null &&
                latestPermittedSaveCheckpoint.ConfirmedSequence == maxPermittedFence &&
                publishedWindowSaves.Add(maxPermittedFence))
            {
                var promoted = new SimulationWindowSavePoint(
                    latestPermittedSaveCheckpoint,
                    options,
                    (IEnumerable<string>)supersededClosed ?? Array.Empty<string>(),
                    supersededTerminal);
                promoted.Confirm();
                lastPublishedWindowSaveFence = maxPermittedFence;
                Emit(() => Deliver(AutomaticSavePointConfirmed, promoted));
            }
        }
    }
}
