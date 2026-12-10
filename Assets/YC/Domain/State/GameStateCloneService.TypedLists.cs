using System;
using System.Collections.Generic;

namespace YC.Domain.State
{
    public static partial class GameStateCloneService
    {
        // 封闭可序列化DTO跳过重复类型分类/元数据字典查找。
        // 仍走同一字段计划、循环诊断和引用对集合；静态字段只保存类型计划。
        private static class KnownDto<T> where T : class
        {
            internal static readonly StateCopyMetadata Plan = StateCopyMetadata.For(typeof(T));
#if DEVELOPMENT_BUILD || UNITY_EDITOR || YC_CROSSPLAY_TABLET
            internal static readonly string CopyListPhase =
                typeof(T) == typeof(EffectNodeRuntimeState) ? "handler.copy.unique.effect_nodes" :
                typeof(T) == typeof(MainlineNodeRuntimeState) ? "handler.copy.unique.main_nodes" :
                typeof(T) == typeof(InteractionRequest) ? "handler.copy.unique.requests" :
                typeof(T) == typeof(RuleEvent) ? "handler.copy.unique.rule_events" :
                typeof(T) == typeof(DispatchReceipt) ? "handler.copy.unique.dispatch_receipts" :
                typeof(T) == typeof(RuleJournalEntry) ? "handler.copy.unique.journal" : null;
#endif
        }

#if ENABLE_IL2CPP || UNITY_EDITOR
        // 生成器只为密封 DTO 调用此入口。空项与派生列表仍按各自的原比较规则处理。
        private static bool IdenticalKnownDto<T>(T left, T right, bool readOnly) where T : class
        {
#if YC_QA_PREVIOUS_FIELD_COMPARISON && YC_CROSSPLAY_TABLET
            return readOnly ? HaveIdenticalReadOnlyFields(left, right) : HasIdenticalCopyValue(left, right, typeof(T));
#else
            if (left == null || right == null) return ReferenceEquals(left, right);
            var plan = KnownDto<T>.Plan;
            if (!readOnly) return plan.HasIdenticalCopyFields(left, right);
            var compare = plan.ReadOnlyEquivalentFields;
            return compare != null ? compare(left, right) : HaveIdenticalReadOnlyFields(left, right);
#endif
        }

        private static bool IdenticalNativeList<T>(List<T> left, List<T> right, bool readOnly) where T : class
        {
#if YC_QA_PREVIOUS_FIELD_COMPARISON && YC_CROSSPLAY_TABLET
            return readOnly ? HaveIdenticalReadOnlyFields(left, right) : HasIdenticalCopyValue(left, right, typeof(List<T>));
#else
            if (left == null || right == null) return ReferenceEquals(left, right);
            if (left.GetType() != typeof(List<T>) || right.GetType() != typeof(List<T>))
                return readOnly && HaveIdenticalReadOnlyFields(left, right);
            if (left.Count != right.Count) return false;
            if (typeof(T) == typeof(string))
            {
                for (int i = 0; i < left.Count; i++)
                    if (!ReferenceEquals(left[i], right[i])) return false;
                return true;
            }
            for (int i = 0; i < left.Count; i++)
                if (!IdenticalKnownDto(left[i], right[i], readOnly)) return false;
            return true;
#endif
        }

        private static bool IdenticalIntList(List<int> left, List<int> right, bool readOnly)
        {
#if YC_QA_PREVIOUS_FIELD_COMPARISON && YC_CROSSPLAY_TABLET
            return readOnly ? HaveIdenticalReadOnlyFields(left, right) : HasIdenticalCopyValue(left, right, typeof(List<int>));
#else
            if (left == null || right == null) return ReferenceEquals(left, right);
            if (left.GetType() != typeof(List<int>) || right.GetType() != typeof(List<int>))
                return readOnly && HaveIdenticalReadOnlyFields(left, right);
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
                if (left[i] != right[i]) return false;
            return true;
#endif
        }

        private static bool IdenticalNormalizedList(List<NormalizedValue> left, List<NormalizedValue> right, bool readOnly)
        {
#if YC_QA_PREVIOUS_FIELD_COMPARISON && YC_CROSSPLAY_TABLET
            return readOnly ? HaveIdenticalReadOnlyFields(left, right) : HasIdenticalCopyValue(left, right, typeof(List<NormalizedValue>));
#else
            if (!UseTypedNormalizedComparison)
                return readOnly ? HaveIdenticalReadOnlyFields(left, right) : HasIdenticalCopyValue(left, right, typeof(List<NormalizedValue>));
            return IdenticalNormalizedChildren(left, right, readOnly, ComparePayloadItem);
#endif
        }

        private static bool IdenticalNormalizedEntryList(List<NormalizedValueEntry> left, List<NormalizedValueEntry> right, bool readOnly)
        {
#if YC_QA_PREVIOUS_FIELD_COMPARISON && YC_CROSSPLAY_TABLET
            return readOnly ? HaveIdenticalReadOnlyFields(left, right) : HasIdenticalCopyValue(left, right, typeof(List<NormalizedValueEntry>));
#else
            if (!UseTypedNormalizedComparison)
                return readOnly ? HaveIdenticalReadOnlyFields(left, right) : HasIdenticalCopyValue(left, right, typeof(List<NormalizedValueEntry>));
            return IdenticalNormalizedChildren(left, right, readOnly, ComparePayloadProperty);
#endif
        }
#endif

        private static T CloneKnownDto<T>(T source, DiagnosticPath path, HashSet<object> active) where T : class
        {
            if (source == null) return null;
            var plan=KnownDto<T>.Plan;
            if (!plan.IsSerializable) return (T)CloneValue(source,typeof(T),path,active);
            return (T)CloneObjectFields(source,plan,path,active,true);
        }

        private static T CopyKnownDto<T>(T target, T source, DiagnosticPath path,
            HashSet<ReferencePair> visited, HashSet<object> active) where T : class
        {
            if (source == null) return null;
            if (target == null) return CloneKnownDto(source,path,active);
            CopyObjectFieldsInto(target,source,path,visited,active,KnownDto<T>.Plan);
            return target;
        }

        internal static List<T> CloneKnownList<T>(List<T> source, DiagnosticPath path, HashSet<object> active) where T : class
        {
            if (source.Count == 0 && IsCompactQueryBaseline(active)) return QueryBaselineEmptyList<T>.Value;
            var result=new List<T>(source.Count);
            if (source.Count == 0) return result;
            EnterReference(source,path,active);
            try
            {
                for(int i=0;i<source.Count;i++)result.Add(CloneKnownDto(source[i],path.AtIndex(i),active));
                return result;
            }
            finally {active.Remove(source);}
        }

        internal static List<T> CopyKnownList<T>(List<T> target, List<T> source, DiagnosticPath path,
            HashSet<ReferencePair> visited, HashSet<object> active) where T : class
        {
#if DEVELOPMENT_BUILD || UNITY_EDITOR || YC_CROSSPLAY_TABLET
            using var listTiming = copyingUniqueTarget && currentTimingScope != null && KnownDto<T>.CopyListPhase != null
                ? MeasureDiagnostic(KnownDto<T>.CopyListPhase) : default;
#endif
            if (TryCopyHistoryPrefix(target, source, path, active)) return target;
            if (target == null || target.GetType()!=source.GetType())return CloneKnownList(source,path,active);
            if (target.Count==0 && source.Count==0)return target;
            if (!copyingUniqueTarget && !visited.Add(new ReferencePair(target,source)))return target;
            if (source.Count>target.Capacity)target.Capacity=source.Count;
            int shared=Math.Min(target.Count,source.Count);
#if ENABLE_IL2CPP || UNITY_EDITOR
            // 此入口只接收原生列表与密封 DTO。每个列表取一次同一份字段计划，旧日志仍用专门的字段合同。
            Func<object, object, bool> compare = null;
            if (shared > 0 && copyingUniqueTarget && !disableUnchangedCopy)
                compare = typeof(T) == typeof(RuleJournalEntry) && JournalEntryShape.Value
                    ? CompareJournalListEntries : KnownDto<T>.Plan.IdenticalCopyFields;
#endif
            for (int i = 0; i < shared; i++)
            {
                var left = target[i];
                var right = source[i];
#if ENABLE_IL2CPP || UNITY_EDITOR
                if (compare != null && left != null && right != null && compare(left, right)) continue;
#else
                if (copyingUniqueTarget && !disableUnchangedCopy && HasIdenticalCopyValue(left, right, typeof(T))) continue;
#endif
                target[i] = CopyKnownDto(left, right, path.AtIndex(i), visited, active);
            }
            while(target.Count>source.Count)target.RemoveAt(target.Count-1);
            for(int i=target.Count;i<source.Count;i++)target.Add(CloneKnownDto(source[i],path.AtIndex(i),active));
            return target;
        }
#if ENABLE_IL2CPP || UNITY_EDITOR
        private static bool CompareJournalListEntries(object left, object right) =>
            HasIdenticalJournalEntry((RuleJournalEntry)left, (RuleJournalEntry)right);
#endif
    }
}
