using System;
using System.Collections.Generic;

namespace YC.Domain.State
{
    public static partial class GameStateCloneService
    {
        private static readonly Lazy<bool> JournalEntryShape = new Lazy<bool>(() =>
            HasShape(typeof(RuleJournalEntry), new Dictionary<string, Type> {
                { nameof(RuleJournalEntry.CommitSequence), typeof(int) }, { nameof(RuleJournalEntry.StateRevision), typeof(int) },
                { nameof(RuleJournalEntry.Kind), typeof(RuleJournalEntryKind) }, { nameof(RuleJournalEntry.CommandId), typeof(string) },
                { nameof(RuleJournalEntry.CommitId), typeof(string) }, { nameof(RuleJournalEntry.EntityId), typeof(string) },
                { nameof(RuleJournalEntry.Detail), typeof(string) }, { nameof(RuleJournalEntry.ContentId), typeof(string) },
                { nameof(RuleJournalEntry.ContentVersion), typeof(string) }, { nameof(RuleJournalEntry.ContentHash), typeof(string) },
                { nameof(RuleJournalEntry.Payload), typeof(NormalizedValue) } }));

        // 仍逐字段检查旧收据；闭合字段集可直接由 IL2CPP 编译，包含未启用的载荷字段。
        private static bool HasIdenticalJournalEntry(RuleJournalEntry a, RuleJournalEntry b)
        {
            return a.CommitSequence == b.CommitSequence && a.StateRevision == b.StateRevision && a.Kind == b.Kind &&
                ReferenceEquals(a.CommandId, b.CommandId) && ReferenceEquals(a.CommitId, b.CommitId) &&
                ReferenceEquals(a.EntityId, b.EntityId) && ReferenceEquals(a.Detail, b.Detail) &&
                ReferenceEquals(a.ContentId, b.ContentId) && ReferenceEquals(a.ContentVersion, b.ContentVersion) &&
                ReferenceEquals(a.ContentHash, b.ContentHash) && IdenticalNormalizedField(a.Payload, b.Payload, false);
        }

        [ThreadStatic] private static bool fullJournalPublication;
        [ThreadStatic] private static JournalPrefixCopyScope journalPrefixCopy;
        public static IDisposable UseFullJournalPublicationForDiagnostics() => new FullJournalScope();
        private sealed class FullJournalScope : IDisposable
        {
            private readonly bool previous=fullJournalPublication;private bool closed;
            internal FullJournalScope(){fullJournalPublication=true;}
            public void Dispose(){if(closed)return;closed=true;fullJournalPublication=previous;}
        }
        // 调用方只在刚完整复制或取得等价的私有复用图之后获取凭据。
        // 独立的写入合同限定一次执行，回调和未审计的后续步骤撤销相关凭据。
        internal readonly struct JournalPublicationProof
        {
            private readonly GameState sourceRoot,targetRoot;
            private readonly EffectRuntimeState sourceRuntime,targetRuntime;
            internal readonly IReadOnlyList<RuleJournalEntry> SourceJournal,TargetJournal;
            internal readonly int PrefixCount;
            private readonly List<RuleEvent> sourceEvents, targetEvents;
            internal readonly int EventPrefixCount;
            private readonly int revision;
            internal JournalPublicationProof(GameState source,GameState target, bool preservesEvents)
            {
                sourceRoot=source;targetRoot=target;sourceRuntime=source.EffectRuntime;targetRuntime=target.EffectRuntime;
                SourceJournal=sourceRuntime.RuleJournalEntries;TargetJournal=targetRuntime.RuleJournalEntries;PrefixCount=SourceJournal.Count;revision=sourceRuntime.StateRevision;
                sourceEvents = sourceRuntime.RuleEvents; targetEvents = targetRuntime.RuleEvents;
                // 旧事件仍可能处在未盖章状态。提交会写入这些事件，因而整段回退到正常复制。
                EventPrefixCount = preservesEvents && sourceEvents?.GetType() == typeof(List<RuleEvent>) &&
                    targetEvents?.GetType() == typeof(List<RuleEvent>) && !ReferenceEquals(sourceEvents, targetEvents) &&
                    sourceEvents.Count == targetEvents.Count && sourceEvents.TrueForAll(e => e != null && e.StateRevision > 0 && e.CommitSequence > 0)
                    ? sourceEvents.Count : 0;
            }
            internal bool MatchesBeforeCopy(GameState source,GameState target) => !fullJournalPublication && sourceRoot!=null &&
                ReferenceEquals(sourceRoot,source) && ReferenceEquals(targetRoot,target) &&
                ReferenceEquals(sourceRuntime,source.EffectRuntime) && ReferenceEquals(targetRuntime,target.EffectRuntime) &&
                sourceRuntime.SchemaVersion==EffectRuntimeState.CurrentSchemaVersion && targetRuntime.SchemaVersion==sourceRuntime.SchemaVersion &&
                sourceRuntime.Status==EffectRuntimeStatus.Active && targetRuntime.Status==EffectRuntimeStatus.Active &&
                sourceRuntime.StateRevision>revision && targetRuntime.StateRevision==revision &&
                HasSourcePrefix() && ReferenceEquals(TargetJournal,targetRuntime.RuleJournalEntries) && TargetJournal.Count==PrefixCount;
            private bool HasSourcePrefix()
            {
                var current = sourceRuntime.RuleJournalEntries;
                if (current == null || current.Count <= PrefixCount) return false;
                if (SourceJournal is CommittedRuleJournal prefix && current is CommittedRuleJournal committed)
                    return committed.HasPrefix(prefix);
                return ReferenceEquals(SourceJournal, current);
            }
            internal bool MatchesLists<T>(List<T> target,List<T> source) => !fullJournalPublication &&
                sourceRoot!=null && ReferenceEquals(TargetJournal,target) && ReferenceEquals(SourceJournal,source) &&
                ReferenceEquals(sourceRuntime,sourceRoot.EffectRuntime) && ReferenceEquals(targetRuntime,targetRoot.EffectRuntime) &&
                ReferenceEquals(SourceJournal,sourceRuntime.RuleJournalEntries) && ReferenceEquals(TargetJournal,targetRuntime.RuleJournalEntries) &&
                TargetJournal.Count==PrefixCount && SourceJournal.Count>PrefixCount;
            internal bool MatchesEventLists<T>(List<T> target, List<T> source) => !fullJournalPublication && EventPrefixCount > 0 &&
                ReferenceEquals(targetEvents, target) && ReferenceEquals(sourceEvents, source) &&
                ReferenceEquals(sourceRuntime, sourceRoot.EffectRuntime) && ReferenceEquals(targetRuntime, targetRoot.EffectRuntime) &&
                ReferenceEquals(sourceEvents, sourceRuntime.RuleEvents) && ReferenceEquals(targetEvents, targetRuntime.RuleEvents) &&
                targetEvents.Count == EventPrefixCount && sourceEvents.Count >= EventPrefixCount;
        }
        internal static JournalPublicationProof CaptureJournalPublicationProof(GameState source, GameState target, bool preservesEvents)
        {
            var sourceJournal = source?.EffectRuntime?.RuleJournalEntries;
            var targetJournal = target?.EffectRuntime?.RuleJournalEntries;
            if(fullJournalPublication || source==null || target==null || ReferenceEquals(source,target) ||
                sourceJournal==null || targetJournal==null ||
                source.EffectRuntime.SchemaVersion!=EffectRuntimeState.CurrentSchemaVersion || target.EffectRuntime.SchemaVersion!=source.EffectRuntime.SchemaVersion ||
                source.EffectRuntime.Status!=EffectRuntimeStatus.Active || target.EffectRuntime.Status!=EffectRuntimeStatus.Active ||
                source.EffectRuntime.StateRevision!=target.EffectRuntime.StateRevision || sourceJournal.Count!=targetJournal.Count)return default;
            bool sharedCommitted = sourceJournal is CommittedRuleJournal && ReferenceEquals(sourceJournal, targetJournal);
            if (!sharedCommitted && (ReferenceEquals(sourceJournal, targetJournal) || sourceJournal.GetType() != typeof(List<RuleJournalEntry>) ||
                targetJournal.GetType() != typeof(List<RuleJournalEntry>))) return default;
            return new JournalPublicationProof(source,target,preservesEvents);
        }
        internal static IDisposable BeginJournalPrefixCopy(JournalPublicationProof proof, bool includeEvents)
            => new JournalPrefixCopyScope(proof, includeEvents);
        private sealed class JournalPrefixCopyScope : IDisposable
        {
            private readonly JournalPrefixCopyScope previous;
            internal JournalPublicationProof Proof;
            internal readonly bool IncludeEvents;
            private bool closed;
            internal JournalPrefixCopyScope(JournalPublicationProof proof, bool includeEvents)
            { Proof = proof; IncludeEvents = includeEvents; previous = journalPrefixCopy; journalPrefixCopy = this; }
            public void Dispose()
            {
                if(closed)return;closed=true;Proof=default;
                if(!ReferenceEquals(journalPrefixCopy,this))return;
                var restored=previous;while(restored!=null && restored.closed)restored=restored.previous;journalPrefixCopy=restored;
            }
        }
        private static bool TryCopyHistoryPrefix<T>(List<T> target, List<T> source, DiagnosticPath path, HashSet<object> active) where T:class
        {
            var scope=journalPrefixCopy;
            if (scope == null) return false;
            int prefix;
            string phase;
            if (scope.Proof.MatchesLists(target,source))
            { prefix = scope.Proof.PrefixCount; phase = "handler.copy.journal_prefix"; }
            else if (scope.IncludeEvents && scope.Proof.MatchesEventLists(target, source))
            { prefix = scope.Proof.EventPrefixCount; phase = "handler.copy.rule_event_prefix"; }
            else return false;
            // 目标和源的精确列表对只在最终CopyTo期间获准；嵌套复制另一根仍走原路径。
            // 新尾部每项完整深复制，目标前缀和外部可能持有的既有对象保持原样。
            using var sample = MeasureDiagnostic(phase);
            if(source.Count>target.Capacity)target.Capacity=source.Count;
            for(int i=prefix;i<source.Count;i++)target.Add(CloneKnownDto(source[i],path.AtIndex(i),active));
            return true;
        }
    }
}
