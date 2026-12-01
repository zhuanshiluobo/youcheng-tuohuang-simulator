using System;
using System.Collections;
using System.Collections.Generic;

namespace YC.Domain.State
{
    public static partial class GameStateCloneService
    {
        // 专用集合仅随这一次私有递归传递。构造器或诊断回调嵌套调用公开DeepClone时，
        // 新调用持有自己的集合，不会得到紧凑基线的隐藏容器。
        private sealed class QueryBaselineReferences : HashSet<object>
        { internal QueryBaselineReferences() : base(ReferenceEqualityComparer.Instance) { } }
        private static bool IsCompactQueryBaseline(HashSet<object> active) => active is QueryBaselineReferences;
        private static class QueryBaselineEmptyList<T> { internal static readonly List<T> Value = new List<T>(); }
        [ThreadStatic] private static bool fullReadOnlyQueryBaselines;
        public static IDisposable UseFullReadOnlyQueryBaselinesForDiagnostics() => new FullQueryBaselineScope();
        private sealed class FullQueryBaselineScope : IDisposable
        {
            private readonly bool previous = fullReadOnlyQueryBaselines;
            private bool closed;
            internal FullQueryBaselineScope() { fullReadOnlyQueryBaselines = true; }
            public void Dispose() { if (closed) return; closed = true; fullReadOnlyQueryBaselines = previous; }
        }
        internal static ReadOnlyQueryBaseline CaptureReadOnlyQueryBaseline(GameState source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (fullReadOnlyQueryBaselines) return new ReadOnlyQueryBaseline(DeepClone(source));
            using var timing = new CloneTimingOperation("handler.readonly_baseline", true);
            var active = new QueryBaselineReferences();
            // 与原DeepClone相同地规范化兼容字段；Bind默认不清空或写入任何List，
            // 只绑定本私有副本的投影并重置兼容标量。基线绝不发布或交给处理器。
            var copy = (GameState)CloneValue(source, typeof(GameState), new DiagnosticPath(nameof(GameState)), active);
            YC.Domain.Items.ItemZoneLegacyProjection.Bind(copy);
            return new ReadOnlyQueryBaseline(copy);
        }
        // 只检查已审计 DTO 及精确集合的运行时类型，不调用扩展代码。
        // 普通 DeepClone 本来就逐分支复制兄弟别名；基线和回调工作图仍沿同一路径，
        // 无需再对整个来源做一遍可变引用去重。深度/工作量超限时回退原逐次路径。
        [ThreadStatic] private static int lastReadOnlyQueryShapeVisits;
        public static int LastReadOnlyQueryShapeVisits => lastReadOnlyQueryShapeVisits;
        internal static bool CanKeepPrivateReadOnlyQueryBaseline(GameState state)
        {
            using var timing = MeasureDiagnostic("scoring.query.baseline_shape");
            int visits = 0;
            bool Visit(object value, int depth)
            {
                if (value == null) return true;
                if (depth > 128 || ++visits > 2000000) return false;
                Type type = value.GetType();
                if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) ||
                    type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid)) return true;
                if (value is NormalizedValue normalized && NormalizedShape.Value && HasNoNormalizedChildren(normalized) &&
                    (normalized.Items == null || normalized.Items.GetType() == typeof(List<NormalizedValue>)) &&
                    (normalized.Properties == null || normalized.Properties.GetType() == typeof(List<NormalizedValueEntry>)))
                    return true;
                if (type.IsArray)
                {
                    var array = (Array)value;
                    if (array.Rank != 1) return false;
                    if (array.Length == 0) return true;
                    if (StateCopyMetadata.For(type.GetElementType()).IsScalar) return true;
                    foreach (var item in array) if (!Visit(item, depth + 1)) return false;
                    return true;
                }
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                {
                    if (StateCopyMetadata.For(type.GetGenericArguments()[0]).IsScalar) return true;
                    foreach (var item in (IList)value) if (!Visit(item, depth + 1)) return false;
                    return true;
                }
                if (typeof(IList).IsAssignableFrom(type) || typeof(IDictionary).IsAssignableFrom(type) ||
                    type.Assembly != typeof(GameState).Assembly || !type.IsSerializable) return false;
                foreach (var field in StateCopyMetadata.For(type).ReferenceFields)
                    if (!Visit(field.GetValue(value), depth + 1)) return false;
                return true;
            }
            try
            {
                return Visit(state, 0);
            }
            finally
            {
                lastReadOnlyQueryShapeVisits = visits;
            }
        }
        // 基线永不交给处理器、发布器或调用者读取；精确空List可共用隐藏容器，
        // 原图和工作图的每个可变容器仍保持独立。非空、null、派生列表等语义全部保留。
        internal sealed class ReadOnlyQueryBaseline : IDisposable
        {
            private GameState snapshot;
            internal ReadOnlyQueryBaseline(GameState state) { snapshot = state; }
            internal bool HasIdenticalFieldsTo(GameState current) => HaveIdenticalReadOnlyFields(RequireSnapshot(), current);
            internal bool HasEquivalentFieldsTo(GameState current) => AreEquivalent(RequireSnapshot(), current);
            // 每个回调取得普通完整深副本；私有基线及其隐藏空容器绝不交给回调。
            internal GameState CreateWorkingCopy() => DeepClone(RequireSnapshot());
            internal string ComputeRuleDigest() => RuleStateDigestService.Compute(RequireSnapshot());
            private GameState RequireSnapshot() => snapshot ?? throw new ObjectDisposedException(nameof(ReadOnlyQueryBaseline));
            public void Dispose() { snapshot = null; }
        }
    }
}
