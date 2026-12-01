using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace YC.Domain.State
{
    public sealed partial class EffectRuntimeState
    {
        internal IReadOnlyList<RuleJournalEntry> JournalStorage = new List<RuleJournalEntry>();

        // 兼容可写 DTO 和外部持有的 List。第一次取得可写日志时，先分离整份副本。
        public List<RuleJournalEntry> Journal
        {
            get
            {
                var current = Volatile.Read(ref JournalStorage);
                while (current is CommittedRuleJournal committed)
                {
                    var detached = committed.Detach();
                    current = Interlocked.CompareExchange(ref JournalStorage, detached, committed);
                    if (ReferenceEquals(current, committed)) return detached;
                }
                return (List<RuleJournalEntry>)current;
            }
            set => Volatile.Write(ref JournalStorage, value);
        }

        // 只有领域提交、校验和恢复读者使用此入口。条目与载荷不向可写调用方返回。
        internal IReadOnlyList<RuleJournalEntry> RuleJournalEntries => Volatile.Read(ref JournalStorage);

        internal static bool IsRuleJournalStorage(FieldInfo field) =>
            field.DeclaringType == typeof(EffectRuntimeState) && field.Name == nameof(JournalStorage);

        // 来自已完成 DeepClone 的独占副本。旧存档和派生列表保留其读取与派生语义。
        internal void SealDetachedRuleJournal()
        {
            if (GameStateCloneService.IsFullHistoricalCopyRequested) return;
            var journal = RuleJournalEntries;
            if (journal?.GetType() == typeof(List<RuleJournalEntry>) &&
                CommittedRuleJournal.CreateEmpty(RuleJournalTail.FromWatermark(Compaction)).TryAppendOwned(journal, out var committed))
                Interlocked.CompareExchange(ref JournalStorage, committed, journal);
        }

        internal void ResetCompactedJournal(RuntimeCompactionWatermark watermark)
        {
            if (GameStateCloneService.IsFullHistoricalCopyRequested)
                Volatile.Write(ref JournalStorage, new List<RuleJournalEntry>());
            else
                Volatile.Write(ref JournalStorage, CommittedRuleJournal.CreateEmpty(RuleJournalTail.FromWatermark(watermark)));
        }

        internal void AppendOwnedRuleJournal(IReadOnlyList<RuleJournalEntry> entries)
        {
            var journal = RuleJournalEntries;
            if (!GameStateCloneService.IsFullHistoricalCopyRequested && journal is CommittedRuleJournal committed &&
                committed.TryAppendOwned(entries, out var next) &&
                ReferenceEquals(Interlocked.CompareExchange(ref JournalStorage, next, committed), committed)) return;
            Journal.AddRange(entries);
        }

        internal CommittedRuleJournal FindSharedSchedulingAppend(EffectRuntimeState source, out CommittedRuleJournal prior)
        {
            prior = RuleJournalEntries as CommittedRuleJournal;
            if (!GameStateCloneService.IsFullHistoricalCopyRequested && prior != null &&
                source.RuleJournalEntries is CommittedRuleJournal published &&
                published.Count == (long)prior.Count + 1 && published.HasPrefix(prior)) return published;
            return null;
        }

        internal void PublishSchedulingAppend(CommittedRuleJournal prior, CommittedRuleJournal published, RuleJournalEntry detachedTail)
        {
            if (published != null)
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref JournalStorage, published, prior), prior)) return;
                // 若发布期间取得了可写列表，原列表仍随就地发布更新。
                detachedTail = published[published.Count - 1].Clone();
            }
            AppendOwnedRuleJournal(new[] { detachedTail });
        }

        private bool TryValidateRuleJournal(out string reason)
        {
            if (!IsValidWatermark(Compaction, out reason)) return false;
            var journal = RuleJournalEntries;
            var tail = RuleJournalTail.FromWatermark(Compaction);
            if (!GameStateCloneService.IsFullHistoricalCopyRequested && journal is CommittedRuleJournal committed &&
                committed.MatchesWatermark(Compaction))
                tail = committed.Tail;
            else
                for (int i = 0; i < journal.Count; i++)
                    if (!tail.TryAdvance(journal[i], out reason)) return false;

            if (NextCommitSequence != tail.Sequence + 1 || StateRevision != tail.Revision)
            {
                reason = "nextCommitSequence 或空日志与 stateRevision 不一致。";
                return false;
            }
            reason = string.Empty;
            return true;
        }

        internal static bool IsValidWatermark(RuntimeCompactionWatermark watermark, out string reason)
        {
            reason = string.Empty;
            if (watermark == null) return true;
            if (watermark.ProtocolVersion != 1 || watermark.CompactedThroughRound < 0 ||
                watermark.CompactedJournalSequence < 0 || watermark.CompactedJournalRevision < 0 ||
                watermark.CompactedJournalCommitId == null ||
                (watermark.CompactedJournalSequence == 0
                    ? watermark.CompactedJournalRevision != 0 || watermark.CompactedJournalCommitId.Length != 0
                    : watermark.CompactedJournalRevision <= 0 || watermark.CompactedJournalCommitId.Length == 0))
            {
                reason = "历史裁剪水位无效。";
                return false;
            }
            return true;
        }
    }

    internal struct RuleJournalTail
    {
        internal int Count;
        internal int Sequence;
        internal int Revision;
        internal int InitialSequence;
        internal int InitialRevision;
        private string commitId;

        internal static RuleJournalTail FromWatermark(RuntimeCompactionWatermark watermark)
        {
            if (watermark == null) return default;
            return new RuleJournalTail
            {
                Count = 0,
                Sequence = watermark.CompactedJournalSequence,
                Revision = watermark.CompactedJournalRevision,
                InitialSequence = watermark.CompactedJournalSequence,
                InitialRevision = watermark.CompactedJournalRevision,
                commitId = watermark.CompactedJournalCommitId ?? string.Empty
            };
        }

        internal bool TryAdvance(RuleJournalEntry entry, out string reason)
        {
            if (entry == null || entry.CommitSequence != Sequence + 1 || entry.StateRevision <= 0 ||
                entry.StateRevision < Revision || entry.StateRevision > Revision + 1 || string.IsNullOrEmpty(entry.CommitId))
            {
                reason = "运行日志序号或 revision 不连续。";
                return false;
            }
            if (entry.StateRevision == Revision && !string.Equals(entry.CommitId, commitId, StringComparison.Ordinal))
            {
                reason = "同一 revision 的运行日志必须属于同一 commit。";
                return false;
            }
            if (entry.Payload != null && !entry.Payload.IsValid())
            {
                reason = "运行日志包含非法归一化 payload。";
                return false;
            }

            Count++;
            Sequence++;
            Revision = entry.StateRevision;
            commitId = entry.CommitId;
            reason = string.Empty;
            return true;
        }
    }

    // 旧版本与新版本只共享由提交者转交的私有条目；追加仅分离块索引和未满的末块。
    internal sealed class CommittedRuleJournal : IReadOnlyList<RuleJournalEntry>
    {
        private const int BlockSize = 128;
        internal static readonly CommittedRuleJournal Empty = new CommittedRuleJournal(Array.Empty<RuleJournalEntry[]>(), default);
        private readonly RuleJournalEntry[][] blocks;
        internal readonly RuleJournalTail Tail;

        private CommittedRuleJournal(RuleJournalEntry[][] blocks, RuleJournalTail tail)
        {
            this.blocks = blocks;
            Tail = tail;
        }

        internal static CommittedRuleJournal CreateEmpty(RuleJournalTail tail)
            => tail.InitialSequence == 0 && tail.InitialRevision == 0 ? Empty : new CommittedRuleJournal(Array.Empty<RuleJournalEntry[]>(), tail);

        internal bool MatchesWatermark(RuntimeCompactionWatermark watermark)
        {
            int seq = watermark?.CompactedJournalSequence ?? 0;
            int rev = watermark?.CompactedJournalRevision ?? 0;
            return Tail.InitialSequence == seq && Tail.InitialRevision == rev;
        }

        public int Count => Tail.Count;
        public RuleJournalEntry this[int index] => blocks[index / BlockSize][index % BlockSize];

        internal bool HasPrefix(CommittedRuleJournal prefix)
        {
            if (prefix.Count > Count || prefix.Tail.InitialSequence != Tail.InitialSequence ||
                prefix.Tail.InitialRevision != Tail.InitialRevision) return false;
            int completeBlocks = prefix.Count / BlockSize;
            for (int i = 0; i < completeBlocks; i++)
                if (!ReferenceEquals(blocks[i], prefix.blocks[i])) return false;
            for (int i = completeBlocks * BlockSize; i < prefix.Count; i++)
                if (!ReferenceEquals(this[i], prefix[i])) return false;
            return true;
        }

        internal bool TryAppendOwned(IReadOnlyList<RuleJournalEntry> entries, out CommittedRuleJournal result)
        {
            result = this;
            if (entries.Count == 0) return true;
            var tail = Tail;
            for (int i = 0; i < entries.Count; i++)
                if (!tail.TryAdvance(entries[i], out _)) return false;

            var next = new RuleJournalEntry[(tail.Count - 1) / BlockSize + 1][];
            Array.Copy(blocks, next, blocks.Length);
            int position = Count;
            int input = 0;
            while (input < entries.Count)
            {
                int blockIndex = position / BlockSize;
                int prefix = position % BlockSize;
                int length = Math.Min(BlockSize - prefix, entries.Count - input);
                var block = new RuleJournalEntry[prefix + length];
                if (prefix != 0) Array.Copy(next[blockIndex], block, prefix);
                for (int i = 0; i < length; i++) block[prefix + i] = entries[input + i];
                next[blockIndex] = block;
                position += length;
                input += length;
            }
            result = new CommittedRuleJournal(next, tail);
            return true;
        }

        internal List<RuleJournalEntry> Detach()
            => GameStateCloneService.DeepClone(new List<RuleJournalEntry>(this));

        public IEnumerator<RuleJournalEntry> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
