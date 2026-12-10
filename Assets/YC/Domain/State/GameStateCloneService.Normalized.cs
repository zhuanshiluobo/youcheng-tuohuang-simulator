using System;
using System.Collections.Generic;
using System.Reflection;

namespace YC.Domain.State
{
    public static partial class GameStateCloneService
    {
        // 两个封闭DTO占历史图的大多数节点。形状不符就回原元数据路径；不按Kind省略闲置字段。
        internal static readonly Lazy<bool> NormalizedShape = new Lazy<bool>(() =>
            HasShape(typeof(NormalizedValue), new Dictionary<string, Type> {
                {nameof(NormalizedValue.Kind),typeof(NormalizedValueKind)}, {nameof(NormalizedValue.BooleanValue),typeof(bool)},
                {nameof(NormalizedValue.IntegerValue),typeof(long)}, {nameof(NormalizedValue.StringValue),typeof(string)},
                {nameof(NormalizedValue.ReferenceType),typeof(string)}, {nameof(NormalizedValue.ReferenceId),typeof(string)},
                {nameof(NormalizedValue.Items),typeof(List<NormalizedValue>)}, {nameof(NormalizedValue.Properties),typeof(List<NormalizedValueEntry>)} }) &&
            HasShape(typeof(NormalizedValueEntry), new Dictionary<string, Type> {
                {nameof(NormalizedValueEntry.Name),typeof(string)}, {nameof(NormalizedValueEntry.Value),typeof(NormalizedValue)} }));

        private static readonly bool IsNormalizedShapeValid = NormalizedShape.Value;

        private static bool HasShape(Type type, Dictionary<string, Type> expected)
        {
            int count = 0;
            foreach(var field in type.GetFields(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance))
            {
                if (field.IsNotSerialized) continue;
                if (!expected.TryGetValue(field.Name,out var fieldType) || field.FieldType != fieldType || field.IsInitOnly) return false;
                count++;
            }
            return count == expected.Count;
        }

        private static readonly Func<NormalizedValue, NormalizedValue, bool, bool> ComparePayloadItem = IdenticalNormalizedValue;
        private static readonly Func<NormalizedValueEntry, NormalizedValueEntry, bool, bool> ComparePayloadProperty = IdenticalNormalizedEntry;

#if YC_CROSSPLAY_TABLET && YC_QA_GENERIC_PAYLOAD_COMPARISON
        private static bool UseTypedNormalizedComparison => false;
#else
        private static bool UseTypedNormalizedComparison => IsNormalizedShapeValid;
#endif

        private static bool IdenticalNormalizedField(NormalizedValue left, NormalizedValue right, bool readOnly)
        {
            if (UseTypedNormalizedComparison) return IdenticalNormalizedValue(left, right, readOnly);
            return readOnly ? HaveIdenticalReadOnlyFields(left, right) : HasIdenticalCopyValue(left, right, typeof(NormalizedValue));
        }

        // 两个 DTO 都是密封类。进入时已确认持久字段形状，递归时直接比较值、空项和属性顺序。
        private static bool IdenticalNormalizedValue(NormalizedValue left, NormalizedValue right, bool readOnly)
        {
            if (left == null || right == null) return ReferenceEquals(left, right);
            return left.Kind == right.Kind && left.BooleanValue == right.BooleanValue && left.IntegerValue == right.IntegerValue &&
                ReferenceEquals(left.StringValue, right.StringValue) && ReferenceEquals(left.ReferenceType, right.ReferenceType) &&
                ReferenceEquals(left.ReferenceId, right.ReferenceId) &&
                IdenticalNormalizedChildren(left.Items, right.Items, readOnly, ComparePayloadItem) &&
                IdenticalNormalizedChildren(left.Properties, right.Properties, readOnly, ComparePayloadProperty);
        }

        private static bool IdenticalNormalizedEntry(NormalizedValueEntry left, NormalizedValueEntry right, bool readOnly)
        {
            if (left == null || right == null) return ReferenceEquals(left, right);
            return ReferenceEquals(left.Name, right.Name) && IdenticalNormalizedValue(left.Value, right.Value, readOnly);
        }

        private static bool IdenticalNormalizedChildren<T>(List<T> left, List<T> right, bool readOnly, Func<T, T, bool, bool> compare)
        {
            if (left == null || right == null) return ReferenceEquals(left, right);
            if (left.GetType() != typeof(List<T>) || right.GetType() != typeof(List<T>))
                return readOnly && HaveIdenticalReadOnlyFields(left, right);
            if (left.Count != right.Count) return false;
            for (int i = 0; i < left.Count; i++)
                if (!compare(left[i], right[i], readOnly)) return false;
            return true;
        }

        internal static NormalizedValue CloneNormalizedField(NormalizedValue source, DiagnosticPath path, HashSet<object> active)
        {
            if (source == null) return null;
            return IsNormalizedShapeValid
                ? CloneNormalized(source, path, active)
                : (NormalizedValue)CloneValue(source, typeof(NormalizedValue), path, active);
        }

        internal static NormalizedValue CopyNormalizedField(NormalizedValue target, NormalizedValue source, DiagnosticPath path,
            HashSet<ReferencePair> visited, HashSet<object> active)
        {
            if (source == null) return null;
            return IsNormalizedShapeValid
                ? CopyNormalized(target, source, path, visited, active)
                : (NormalizedValue)CopyValueInto(target, source, typeof(NormalizedValue), path, visited, active);
        }

        internal static List<string> CloneStringList(List<string> source, DiagnosticPath path, HashSet<object> active)
        {
            if (source == null) return null;
            if (source.Count == 0 && IsCompactQueryBaseline(active)) return QueryBaselineEmptyList<string>.Value;
            return new List<string>(source);
        }

        internal static List<string> CopyStringList(List<string> target, List<string> source, DiagnosticPath path,
            HashSet<ReferencePair> visited, HashSet<object> active)
        {
            if (source == null) return null;
            if (target == null || target.GetType() != typeof(List<string>)) return CloneStringList(source, path, active);
            if (target.Count == 0 && source.Count == 0) return target;
            if (!copyingUniqueTarget && !visited.Add(new ReferencePair(target, source))) return target;
            if (!ReferenceEquals(target, source))
            {
                if (target.Count == source.Count)
                {
                    bool identical = true;
                    for (int i = 0; i < target.Count; i++)
                    {
                        if (!ReferenceEquals(target[i], source[i])) { identical = false; break; }
                    }
                    if (identical) return target;
                }
                target.Clear();
                target.AddRange(source);
            }
            return target;
        }

        internal static List<int> CloneIntList(List<int> source, DiagnosticPath path, HashSet<object> active)
        {
            if (source == null) return null;
            if (source.Count == 0 && IsCompactQueryBaseline(active)) return QueryBaselineEmptyList<int>.Value;
            return new List<int>(source);
        }

        internal static List<int> CopyIntList(List<int> target, List<int> source, DiagnosticPath path,
            HashSet<ReferencePair> visited, HashSet<object> active)
        {
            if (source == null) return null;
            if (target == null || target.GetType() != typeof(List<int>)) return CloneIntList(source, path, active);
            if (target.Count == 0 && source.Count == 0) return target;
            if (!copyingUniqueTarget && !visited.Add(new ReferencePair(target, source))) return target;
            if (!ReferenceEquals(target, source))
            {
                if (target.Count == source.Count)
                {
                    bool identical = true;
                    for (int i = 0; i < target.Count; i++)
                    {
                        if (target[i] != source[i]) { identical = false; break; }
                    }
                    if (identical) return target;
                }
                target.Clear();
                target.AddRange(source);
            }
            return target;
        }

        private static NormalizedValue CloneNormalized(NormalizedValue source, DiagnosticPath path, HashSet<object> active)
        {
            if (HasNoNormalizedChildren(source))
            {
                bool compact = IsCompactQueryBaseline(active);
                var items = source.Items == null ? null : compact ? QueryBaselineEmptyList<NormalizedValue>.Value : new List<NormalizedValue>();
                var properties = source.Properties == null ? null : compact ? QueryBaselineEmptyList<NormalizedValueEntry>.Value : new List<NormalizedValueEntry>();
                return new NormalizedValue(source, items, properties);
            }
            EnterReference(source,path,active);
            try
            {
                var items = source.Items == null ? null
                    : source.Items.GetType() == typeof(List<NormalizedValue>)
                        ? CloneDtoList(source.Items, path.AtField(nameof(source.Items)), active)
                        : (List<NormalizedValue>)CloneValue(source.Items, typeof(List<NormalizedValue>), path.AtField(nameof(source.Items)), active);
                var properties = source.Properties == null ? null
                    : source.Properties.GetType() == typeof(List<NormalizedValueEntry>)
                        ? CloneDtoList(source.Properties, path.AtField(nameof(source.Properties)), active)
                        : (List<NormalizedValueEntry>)CloneValue(source.Properties, typeof(List<NormalizedValueEntry>), path.AtField(nameof(source.Properties)), active);
                return new NormalizedValue(source, items, properties);
            }
            finally { active.Remove(source); }
        }
        private static NormalizedValueEntry CloneNormalizedEntry(NormalizedValueEntry source, DiagnosticPath path, HashSet<object> active)
        {
            if (source.Value == null)
                return new NormalizedValueEntry(source.Name, null);
            if (HasNoNormalizedChildren(source.Value))
                return new NormalizedValueEntry(source.Name, CloneNormalized(source.Value, path.AtField(nameof(source.Value)), active));
            EnterReference(source,path,active);
            try
            {
                var clonedValue = IsNormalizedShapeValid
                    ? CloneNormalized(source.Value, path.AtField(nameof(source.Value)), active)
                    : (NormalizedValue)CloneValue(source.Value, typeof(NormalizedValue), path.AtField(nameof(source.Value)), active);
                return new NormalizedValueEntry(source.Name, clonedValue);
            }
            finally { active.Remove(source); }
        }
        private static List<T> CloneDtoList<T>(List<T> source, DiagnosticPath path, HashSet<object> active)
        {
            if (source.Count == 0 && IsCompactQueryBaseline(active)) return QueryBaselineEmptyList<T>.Value;
            var clone = new List<T>(source.Count);
            if (source.Count == 0) return clone;
            EnterReference(source,path,active);
            try
            {
                // 两种元素都是密封类，列表内只需确认一次字段布局。每个子节点仍独立复制并沿用原环检查。
                if (IsNormalizedShapeValid && source is List<NormalizedValueEntry> properties)
                {
                    var target = (List<NormalizedValueEntry>)(object)clone;
                    for (int i = 0; i < properties.Count; i++)
                    {
                        var entry = properties[i];
                        target.Add(entry == null ? null : CloneNormalizedEntry(entry, path.AtIndex(i), active));
                    }
                }
                else if (IsNormalizedShapeValid && source is List<NormalizedValue> values)
                {
                    var target = (List<NormalizedValue>)(object)clone;
                    for (int i = 0; i < values.Count; i++)
                    {
                        var value = values[i];
                        target.Add(value == null ? null : CloneNormalized(value, path.AtIndex(i), active));
                    }
                }
                else
                {
                    for (int i = 0; i < source.Count; i++)
                        clone.Add((T)CloneValue(source[i], typeof(T), path.AtIndex(i), active));
                }
                return clone;
            }
            finally { active.Remove(source); }
        }
        private static NormalizedValue CopyNormalized(NormalizedValue target, NormalizedValue source, DiagnosticPath path,
            HashSet<ReferencePair> visited, HashSet<object> active)
        {
            if (source == null) return null;
            if (target == null) return CloneNormalized(source,path,active);
            if (!copyingUniqueTarget && !visited.Add(new ReferencePair(target,source))) return target;
            if (HasNoNormalizedChildren(source))
            {
                CopyNormalizedScalars(target, source);
                target.Items = CopyEmptyNormalizedList(target.Items, source.Items, visited);
                target.Properties = CopyEmptyNormalizedList(target.Properties, source.Properties, visited);
                return target;
            }
            target.BooleanValue=source.BooleanValue; target.IntegerValue=source.IntegerValue; target.Kind=source.Kind;
            target.ReferenceId=source.ReferenceId; target.ReferenceType=source.ReferenceType; target.StringValue=source.StringValue;
            if (IsNormalizedShapeValid)
            {
                target.Items = source.Items == null ? null
                    : source.Items.GetType() == typeof(List<NormalizedValue>)
                        ? CopyDtoList(target.Items, source.Items, path.AtField(nameof(source.Items)), visited, active)
                        : (List<NormalizedValue>)CopyValueInto(target.Items, source.Items, typeof(List<NormalizedValue>), path.AtField(nameof(source.Items)), visited, active);
                target.Properties = source.Properties == null ? null
                    : source.Properties.GetType() == typeof(List<NormalizedValueEntry>)
                        ? CopyDtoList(target.Properties, source.Properties, path.AtField(nameof(source.Properties)), visited, active)
                        : (List<NormalizedValueEntry>)CopyValueInto(target.Properties, source.Properties, typeof(List<NormalizedValueEntry>), path.AtField(nameof(source.Properties)), visited, active);
            }
            else
            {
                target.Items=(List<NormalizedValue>)CopyValueInto(target.Items,source.Items,typeof(List<NormalizedValue>),path.AtField(nameof(source.Items)),visited,active);
                target.Properties=(List<NormalizedValueEntry>)CopyValueInto(target.Properties,source.Properties,typeof(List<NormalizedValueEntry>),path.AtField(nameof(source.Properties)),visited,active);
            }
            return target;
        }
        // 只处理无子引用的精确List类型；派生列表仍走原完整复制以保存附加字段与环诊断。
        private static bool HasNoNormalizedChildren(NormalizedValue value) =>
            (value.Items == null || value.Items.GetType() == typeof(List<NormalizedValue>) && value.Items.Count == 0) &&
            (value.Properties == null || value.Properties.GetType() == typeof(List<NormalizedValueEntry>) && value.Properties.Count == 0);

        private static void CopyNormalizedScalars(NormalizedValue target, NormalizedValue source)
        {
            target.BooleanValue=source.BooleanValue; target.IntegerValue=source.IntegerValue; target.Kind=source.Kind;
            target.ReferenceId=source.ReferenceId; target.ReferenceType=source.ReferenceType; target.StringValue=source.StringValue;
        }

        private static List<T> CopyEmptyNormalizedList<T>(List<T> target, List<T> source, HashSet<ReferencePair> visited)
        {
            if (source == null) return null;
            if (target == null || target.GetType() != typeof(List<T>)) return new List<T>();
            if (target.Count > 0 && (copyingUniqueTarget || visited.Add(new ReferencePair(target,source)))) target.Clear();
            return target;
        }
        private static NormalizedValueEntry CopyNormalizedEntry(NormalizedValueEntry target, NormalizedValueEntry source, DiagnosticPath path,
            HashSet<ReferencePair> visited, HashSet<object> active)
        {
            if (target == null) return CloneNormalizedEntry(source,path,active);
            if (!copyingUniqueTarget && !visited.Add(new ReferencePair(target,source))) return target;
            target.Name=source.Name;
            target.Value = IsNormalizedShapeValid
                ? CopyNormalized(target.Value, source.Value, path.AtField(nameof(source.Value)), visited, active)
                : (NormalizedValue)CopyValueInto(target.Value,source.Value,typeof(NormalizedValue),path.AtField(nameof(source.Value)),visited,active);
            return target;
        }
        private static List<T> CopyDtoList<T>(List<T> target, List<T> source, DiagnosticPath path,
            HashSet<ReferencePair> visited, HashSet<object> active)
        {
            if (target == null || target.GetType()!=source.GetType()) return CloneDtoList(source,path,active);
            if (target.Count==0 && source.Count==0) return target;
            if (!copyingUniqueTarget && !visited.Add(new ReferencePair(target,source))) return target;
            if (source.Count>target.Capacity)target.Capacity=source.Count;
            int shared=Math.Min(target.Count,source.Count);
            if (IsNormalizedShapeValid && source is List<NormalizedValueEntry> srcProps && target is List<NormalizedValueEntry> dstProps)
            {
                for (int i = 0; i < shared; i++)
                    dstProps[i] = srcProps[i] == null ? null : CopyNormalizedEntry(dstProps[i], srcProps[i], path.AtIndex(i), visited, active);
                while (dstProps.Count > srcProps.Count) dstProps.RemoveAt(dstProps.Count - 1);
                for (int i = dstProps.Count; i < srcProps.Count; i++)
                    dstProps.Add(srcProps[i] == null ? null : CloneNormalizedEntry(srcProps[i], path.AtIndex(i), active));
                return target;
            }
            if (IsNormalizedShapeValid && source is List<NormalizedValue> srcVals && target is List<NormalizedValue> dstVals)
            {
                for (int i = 0; i < shared; i++)
                    dstVals[i] = srcVals[i] == null ? null : CopyNormalized(dstVals[i], srcVals[i], path.AtIndex(i), visited, active);
                while (dstVals.Count > srcVals.Count) dstVals.RemoveAt(dstVals.Count - 1);
                for (int i = dstVals.Count; i < srcVals.Count; i++)
                    dstVals.Add(srcVals[i] == null ? null : CloneNormalized(srcVals[i], path.AtIndex(i), active));
                return target;
            }
            for(int i=0;i<shared;i++) target[i]=(T)CopyValueInto(target[i],source[i],typeof(T),path.AtIndex(i),visited,active);
            while(target.Count>source.Count) target.RemoveAt(target.Count-1);
            for(int i=target.Count;i<source.Count;i++) target.Add((T)CopyValueInto(null,source[i],typeof(T),path.AtIndex(i),visited,active));
            return target;
        }
    }
}
