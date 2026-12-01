using System;
using System.Collections.Generic;

namespace YC.Domain.State
{
    public static partial class GameStateCloneService
    {
        internal sealed class NativeStatePlan
        {
            internal Action<object, object, DiagnosticPath, HashSet<object>> Clone;
            internal Action<object, object, DiagnosticPath, HashSet<ReferencePair>, HashSet<object>> Copy;
            internal Func<object, object, bool> Identical;
            internal Func<object, object, bool> ReadOnlyIdentical;
            internal Func<object, HashSet<object>, bool> Visit;
            internal Func<object> Create;
            internal Func<object, object, HashSet<ReferencePair>, bool, bool, bool> Equivalent;
        }

        internal sealed class NativeListPlan
        {
            internal Func<int, object> Create;
            internal Action<object, int> Reserve;
            internal Func<object, object> CloneScalars;
            internal Action<object, object> CopyScalars;
            internal Func<object, HashSet<object>, bool> Visit;
        }

        private static NativeListPlan MakeNativeListPlan<T>(bool scalar, Func<object, HashSet<object>, bool> visit)
        {
            var plan = new NativeListPlan
            {
                Create = capacity => new List<T>(capacity),
                Reserve = (value, capacity) =>
                {
                    var list = (List<T>)value;
                    if (list.Capacity < capacity) list.Capacity = capacity;
                },
                Visit = visit
            };
            if (scalar)
            {
                plan.CloneScalars = value => new List<T>((List<T>)value);
                plan.CopyScalars = (target, source) =>
                {
                    var list = (List<T>)target;
                    list.Clear();
                    list.AddRange((List<T>)source);
                };
            }
            return plan;
        }

        internal static NativeListPlan GetNativeListPlan(Type type)
        {
            NativeListPlan plan = null;
#if ENABLE_IL2CPP || UNITY_EDITOR
            FindNativeListPlan(type, ref plan);
#endif
            return plan;
        }

        internal static NativeStatePlan GetNativeStatePlan(Type type)
        {
            NativeStatePlan plan = null;
#if ENABLE_IL2CPP || UNITY_EDITOR
            FindNativeStatePlan(type, ref plan);
#endif
            return plan;
        }

        // 编译时按持久字段生成。未运行生成器的工具宿主和不支持的类型使用原字段计划。
        static partial void FindNativeStatePlan(Type type, ref NativeStatePlan plan);
        static partial void FindNativeListPlan(Type type, ref NativeListPlan plan);
    }
}
