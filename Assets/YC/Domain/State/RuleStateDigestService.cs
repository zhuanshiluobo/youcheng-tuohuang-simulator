using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using YC.Domain.Items;

namespace YC.Domain.State
{
    /// <summary>完整持久化字段图的只读规范摘要；不是 archive 字节摘要或玩家视图摘要。</summary>
    public static partial class RuleStateDigestService
    {
        public const string DigestVersion = "yc.rule-state.sha256.v3";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly ConcurrentDictionary<Type, TypePlan> Plans = new ConcurrentDictionary<Type, TypePlan>();
        // 仅缓存类型描述字节；绝不缓存可变字段值、摘要或对局对象。
        private static readonly ConcurrentDictionary<Type, byte[]> TypeRecords = new ConcurrentDictionary<Type, byte[]>();
        private static readonly ConcurrentDictionary<Type, byte[]> ElementRecords = new ConcurrentDictionary<Type, byte[]>();
        private static byte[] TypeRecord(Type type) => TypeRecords.GetOrAdd(type, t => Record(TypeName(t)));
        private static byte[] ElementRecord(Type type) => ElementRecords.GetOrAdd(type,
            t => TypeRecord(t.IsArray ? t.GetElementType() : t.GetGenericArguments()[0]));

        public static string Compute(GameState state) => ComputeCore(state, true);

        private static string ComputeCore(GameState state, bool reuseLeafRecords)
            => ComputeDigest(state, reuseLeafRecords, false, out _, out _);

        internal static string ComputeWithHashTiming(GameState state, out long hashTicks, out long canonicalBytes)
            => ComputeDigest(state, true, true, out hashTicks, out canonicalBytes);

        internal static string ComputeWithBufferedStreamForDiagnostics(GameState state)
            => ComputeDigest(state, true, false, out _, out _, useBufferedStream: true);

        // 仅供本次同步摘要的诊断读取；不保留状态或跨摘要复用编码。
        [ThreadStatic] internal static long LastFlatValueHits, LastFlatValueBytes;
        [ThreadStatic] private static bool disableNativeDigestWriters;
        internal static IDisposable UseLegacyDigestPathsForDiagnostics() => new LegacyDigestPathScope();
        private sealed class LegacyDigestPathScope : IDisposable
        {
            private readonly bool previous = disableNativeDigestWriters;
            private bool closed;
            internal LegacyDigestPathScope() { disableNativeDigestWriters = true; }
            public void Dispose() { if (closed) return; closed = true; disableNativeDigestWriters = previous; }
        }

        // 有界观测只在缓冲区写入原有 SHA 流时读钟。全程仍向同一个后端送入相同规范字节。
        private sealed class TimedHashStream : CryptoStream
        {
            internal long ElapsedTicks, Bytes;
            internal TimedHashStream(HashAlgorithm hash) : base(Stream.Null, hash, CryptoStreamMode.Write) { }
            public override void Write(byte[] buffer, int offset, int count)
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                base.Write(buffer, offset, count);
                ElapsedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
                Bytes += count;
            }
        }

#if UNITY_ANDROID && ENABLE_IL2CPP && !UNITY_EDITOR
        [ThreadStatic] internal static bool LastTimedHashUsedAndroid;
#endif

        private static string ComputeDigest(GameState state, bool reuseLeafRecords, bool timeHash,
            out long hashTicks, out long canonicalBytes, bool useBufferedStream = false)
        {
#if UNITY_ANDROID && ENABLE_IL2CPP && !UNITY_EDITOR
            try
            {
                using var digestThread = RuleStateAndroidSha256.AttachForDigest();
                return ComputeDigestOnce(state, reuseLeafRecords, timeHash, out hashTicks, out canonicalBytes, useBufferedStream);
            }
            catch (RuleStateAndroidSha256.ProviderFailure) { RuleStateAndroidSha256.Disable(); }
#endif
            return ComputeDigestOnce(state, reuseLeafRecords, timeHash, out hashTicks, out canonicalBytes, useBufferedStream);
        }

        private static string ComputeDigestOnce(GameState state, bool reuseLeafRecords, bool timeHash,
            out long hashTicks, out long canonicalBytes, bool useBufferedStream)
        {
            hashTicks = canonicalBytes = 0;
            LastFlatValueHits = LastFlatValueBytes = 0;
            using var diagnostic = GameStateCloneService.MeasureDiagnostic("rule.digest");
            if (state == null) throw new ArgumentNullException(nameof(state));
            using (var hash = RuleStateSha256.Create())
            {
                byte[] hashBytes;
                var timed = timeHash ? new TimedHashStream(hash) : null;
                using (var stream = (CryptoStream)timed ?? new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
                {
                    using var buffer = useBufferedStream ? new BufferedStream(stream, BufferedDigestWriter.BufferSize) : null;
                    using (var writer = buffer != null ? new DigestWriter(buffer, reuseLeafRecords) :
                        new BufferedDigestWriter(stream, reuseLeafRecords))
                    {
                        WriteText(writer, "YC.RULE.STATE");
                        WriteText(writer, DigestVersion);
                        WriteValue(writer, state, new HashSet<object>(ReferenceComparer.Instance), true, false);
                        writer.Flush();
#if ENABLE_IL2CPP || UNITY_EDITOR
                        LastFlatValueHits = writer.FlatValueHits;
                        LastFlatValueBytes = writer.FlatValueBytes;
#endif
                    }
                    long beforeFinal = timed == null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
                    stream.FlushFinalBlock();
                    if (timed != null)
                    {
                        hashTicks = timed.ElapsedTicks + (System.Diagnostics.Stopwatch.GetTimestamp() - beforeFinal);
                        canonicalBytes = timed.Bytes;
                    }
                    hashBytes = hash.Hash;
#if UNITY_ANDROID && ENABLE_IL2CPP && !UNITY_EDITOR
                    if (timeHash) LastTimedHashUsedAndroid = hash is RuleStateAndroidSha256;
#endif
                }
                const string digits = "0123456789abcdef";
                var result = new char[hashBytes.Length * 2];
                for (int i = 0; i < hashBytes.Length; i++)
                {
                    result[i * 2] = digits[hashBytes[i] >> 4];
                    result[i * 2 + 1] = digits[hashBytes[i] & 15];
                }
                return new string(result);
            }
        }

        private static void WriteValue(BinaryWriter writer, object value, HashSet<object> active, bool root, bool gameLogs)
        {
            if (value == null) { writer.Write((byte)0); return; }
            Type type = value.GetType();
            if (value is CommittedRuleJournal journal)
            {
                // 日志的持久化契约仍是 List<RuleJournalEntry>。直接写同一数组头和相同的条目字段。
                writer.Write((byte)31);
                writer.Write(ElementRecord(typeof(List<RuleJournalEntry>)));
                writer.Write(journal.Count);
                for (int i = 0; i < journal.Count; i++) WriteKnownDto(writer, journal[i], active, gameLogs);
                return;
            }
            if (type == typeof(List<RuleJournalEntry>))
            {
                WriteKnownList(writer, (List<RuleJournalEntry>)value, active, gameLogs);
                return;
            }
            if (!disableNativeDigestWriters && type == typeof(List<string>))
            {
                WriteStringList(writer, (List<string>)value, active);
                return;
            }
            if (!disableNativeDigestWriters && type == typeof(List<int>))
            {
                WriteIntList(writer, (List<int>)value, active);
                return;
            }
            if (type.IsEnum)
            {
                writer.Write((byte)20);
                writer.Write(TypeRecord(type));
                WriteValue(writer, Convert.ChangeType(value, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture), active, false, false);
                return;
            }
            if (WriteScalar(writer, value, type)) return;
            // 精确空List没有子引用或回边；仍写入完全相同的容器头和元素类型。
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) && ((IList)value).Count == 0)
            {
                writer.Write((byte)31); writer.Write(ElementRecord(type)); writer.Write(0);
                return;
            }
            if (!active.Add(value)) throw new InvalidOperationException("规则摘要不支持循环持久化引用：" + TypeName(type));
            try
            {
                if (type.IsArray)
                {
                    var array = (Array)value;
                    writer.Write((byte)30);
                    writer.Write(ElementRecord(type));
                    writer.Write(array.Rank);
                    for (int dimension = 0; dimension < array.Rank; dimension++)
                    {
                        writer.Write(array.GetLowerBound(dimension));
                        writer.Write(array.GetLength(dimension));
                    }
                    foreach (object item in array) WriteValue(writer, item, active, false, gameLogs);
                    return;
                }
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                {
                    var list = (IList)value;
                    writer.Write((byte)31);
                    writer.Write(ElementRecord(type));
                    writer.Write(list.Count);
                    for (int i = 0; i < list.Count; i++) WriteValue(writer, list[i], active, false, gameLogs);
                    return;
                }
                bool legacyValues = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(LegacyPositionList<>);
                if (typeof(IEnumerable).IsAssignableFrom(type) && !legacyValues)
                    throw new InvalidOperationException("规则摘要不支持持久化集合：" + TypeName(type));
                TypePlan plan = Plans.GetOrAdd(type, valueType => new TypePlan(valueType));
                WriteObjectFields(writer,value,plan,active,root,gameLogs);
            }
            finally { active.Remove(value); }
        }

        private static void WriteObjectFields(BinaryWriter writer,object value,TypePlan plan,HashSet<object> active,bool root,bool gameLogs)
        {
#if ENABLE_IL2CPP || UNITY_EDITOR
            if (writer is DigestWriter digest && !root && !gameLogs)
            {
                if (value is NormalizedValue leaf && digest.TryWriteLeaf(leaf, plan, active)) return;
                if (value is OperationWindowState window && digest.TryWriteWindow(window, plan, active)) return;
                if (value is OperationCommandContext context && digest.TryWriteCommandContext(context, plan, active)) return;
                if (value is NormalizedValueEntry entry && digest.TryWriteProperty(entry, plan, active)) return;
            }
#endif
            // R956 及更早的配方没有准备合同。该字段为空时必须保留旧摘要的字段数量和字节；
            // 非空合同照常纳入摘要，不能为了兼容旧档而丢掉新规则身份。
            bool omitEmptyPreparation = value is YC.Domain.Rules.GameSetupRecipe recipe && recipe.Preparation == null;
            bool omitEmptyPreparationRuntime = value is GameState state && state.PreparationRuntime == null;
            bool omitEmptyOfficialPreparation = value is YC.Domain.Rules.GameRuleConfiguration configuration && configuration.OfficialPreparationContract == null;
            bool omitEmptyCompaction = value is EffectRuntimeState runtime && runtime.Compaction == null;
            writer.Write((byte)32);writer.Write(plan.TypeRecord);
            writer.Write(plan.Fields.Length - (gameLogs ? plan.LogMessageCount : 0) -
                (omitEmptyPreparation ? 1 : 0) - (omitEmptyPreparationRuntime ? 1 : 0) - (omitEmptyOfficialPreparation ? 1 : 0) -
                (omitEmptyCompaction ? 1 : 0));
            if (!disableNativeDigestWriters &&
                (plan.HandlesOmittedOptionalFields || (!omitEmptyPreparation && !omitEmptyPreparationRuntime && !omitEmptyOfficialPreparation && !omitEmptyCompaction)) &&
                plan.WriteFields != null)
            {
                plan.WriteFields(writer, value, active, root, gameLogs);
                return;
            }
            foreach(var field in plan.Fields)
            {
                if(gameLogs && field.LogMessage)continue;
                if(omitEmptyPreparation && field.Field.DeclaringType == typeof(YC.Domain.Rules.GameSetupRecipe) &&
                    field.Field.Name == nameof(YC.Domain.Rules.GameSetupRecipe.Preparation))continue;
                if(omitEmptyPreparationRuntime && field.Field.DeclaringType == typeof(GameState) &&
                    field.Field.Name == nameof(GameState.PreparationRuntime))continue;
                if(omitEmptyOfficialPreparation && field.Field.DeclaringType == typeof(YC.Domain.Rules.GameRuleConfiguration) &&
                    field.Field.Name == nameof(YC.Domain.Rules.GameRuleConfiguration.OfficialPreparationContract))continue;
                if(omitEmptyCompaction && field.Field.DeclaringType == typeof(EffectRuntimeState) &&
                    field.Field.Name == nameof(EffectRuntimeState.Compaction))continue;
                writer.Write(field.Record);
                if(field.WriteScalar!=null)field.WriteScalar(writer,value);
                else WriteValue(writer,field.Get(value),active,false,root && field.RootLogs);
            }
        }

        private static class KnownDto<T> where T:class
        { internal static readonly TypePlan Plan=Plans.GetOrAdd(typeof(T),type=>new TypePlan(type)); }

        // 封闭DTO由字段计划直接分派，仍逐字段写入、检测环和重复分支；不缓存字段值。
        private static void WriteKnownDto<T>(BinaryWriter writer,T value,HashSet<object> active,bool gameLogs) where T:class
        {
            if(value==null){writer.Write((byte)0);return;}
            if(!active.Add(value))throw new InvalidOperationException("规则摘要不支持循环持久化引用："+TypeName(typeof(T)));
            try{WriteObjectFields(writer,value,KnownDto<T>.Plan,active,false,gameLogs);}
            finally{active.Remove(value);}
        }

        private static void WriteKnownList<T>(BinaryWriter writer,List<T> value,HashSet<object> active,bool gameLogs) where T:class
        {
            if(value==null){writer.Write((byte)0);return;}
            if(value.GetType()!=typeof(List<T>)){WriteValue(writer,value,active,false,gameLogs);return;}
            if(value.Count==0){writer.Write((byte)31);writer.Write(ElementRecord(typeof(List<T>)));writer.Write(0);return;}
            if(!active.Add(value))throw new InvalidOperationException("规则摘要不支持循环持久化引用："+TypeName(value.GetType()));
            try
            {
                writer.Write((byte)31);writer.Write(ElementRecord(typeof(List<T>)));writer.Write(value.Count);
                for(int i=0;i<value.Count;i++)WriteKnownDto(writer,value[i],active,gameLogs);
            }
            finally{active.Remove(value);}
        }

        private static bool IsKnownDto(Type type) => type.IsSealed && !type.IsValueType &&
            Attribute.IsDefined(type,typeof(SerializableAttribute),true) && !typeof(IEnumerable).IsAssignableFrom(type);

        private static void WriteStringList(BinaryWriter writer, List<string> value, HashSet<object> active)
        {
            if (value.Count == 0) { writer.Write((byte)31); writer.Write(ElementRecord(typeof(List<string>))); writer.Write(0); return; }
            if (!active.Add(value)) throw new InvalidOperationException("规则摘要不支持循环持久化引用：" + TypeName(typeof(List<string>)));
            try
            {
                writer.Write((byte)31); writer.Write(ElementRecord(typeof(List<string>))); writer.Write(value.Count);
                for (int i = 0; i < value.Count; i++) WriteHistoryScalar(writer, value[i]);
            }
            finally { active.Remove(value); }
        }

        private static void WriteIntList(BinaryWriter writer, List<int> value, HashSet<object> active)
        {
            if (value.Count == 0) { writer.Write((byte)31); writer.Write(ElementRecord(typeof(List<int>))); writer.Write(0); return; }
            if (!active.Add(value)) throw new InvalidOperationException("规则摘要不支持循环持久化引用：" + TypeName(typeof(List<int>)));
            try
            {
                writer.Write((byte)31); writer.Write(ElementRecord(typeof(List<int>))); writer.Write(value.Count);
                for (int i = 0; i < value.Count; i++) WriteHistoryScalar(writer, value[i]);
            }
            finally { active.Remove(value); }
        }

        private static void WriteHistoryScalar(BinaryWriter writer, string value)
        {
            if (value == null) { writer.Write((byte)0); return; }
            writer.Write((byte)1);
            WriteText(writer, value);
        }

        private static void WriteHistoryScalar(BinaryWriter writer, bool value) { writer.Write((byte)2); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, byte value) { writer.Write((byte)3); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, sbyte value) { writer.Write((byte)4); writer.Write(unchecked((byte)value)); }
        private static void WriteHistoryScalar(BinaryWriter writer, short value) { writer.Write((byte)5); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, ushort value) { writer.Write((byte)6); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, int value) { writer.Write((byte)7); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, uint value) { writer.Write((byte)8); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, long value) { writer.Write((byte)9); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, ulong value) { writer.Write((byte)10); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, char value) { writer.Write((byte)11); writer.Write((ushort)value); }
        private static void WriteHistoryScalar(BinaryWriter writer, float value) { writer.Write((byte)12); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, double value) { writer.Write((byte)13); writer.Write(value); }
        private static void WriteHistoryScalar(BinaryWriter writer, decimal value)
        {
            writer.Write((byte)14);
            foreach (int word in decimal.GetBits(value)) writer.Write(word);
        }
        private static void WriteHistoryEnumHeader(BinaryWriter writer, Type enumType)
        {
            writer.Write((byte)20);
            writer.Write(TypeRecord(enumType));
        }

        private static bool WriteScalar(BinaryWriter writer, object value, Type type)
        {
            if (type == typeof(string)) WriteHistoryScalar(writer, (string)value);
            else if (type == typeof(bool)) WriteHistoryScalar(writer, (bool)value);
            else if (type == typeof(byte)) { writer.Write((byte)3); writer.Write((byte)value); }
            else if (type == typeof(sbyte)) { writer.Write((byte)4); writer.Write(unchecked((byte)(sbyte)value)); }
            else if (type == typeof(short)) { writer.Write((byte)5); writer.Write((short)value); }
            else if (type == typeof(ushort)) { writer.Write((byte)6); writer.Write((ushort)value); }
            else if (type == typeof(int)) WriteHistoryScalar(writer, (int)value);
            else if (type == typeof(uint)) { writer.Write((byte)8); writer.Write((uint)value); }
            else if (type == typeof(long)) WriteHistoryScalar(writer, (long)value);
            else if (type == typeof(ulong)) { writer.Write((byte)10); writer.Write((ulong)value); }
            else if (type == typeof(char)) { writer.Write((byte)11); writer.Write((ushort)(char)value); }
            else if (type == typeof(float)) { writer.Write((byte)12); writer.Write((float)value); }
            else if (type == typeof(double)) { writer.Write((byte)13); writer.Write((double)value); }
            else if (type == typeof(decimal))
            {
                writer.Write((byte)14);
                foreach (int word in decimal.GetBits((decimal)value)) writer.Write(word);
            }
            else if (type == typeof(Guid)) { writer.Write((byte)15); writer.Write(((Guid)value).ToByteArray()); }
            else if (type == typeof(DateTime)) { writer.Write((byte)16); writer.Write(((DateTime)value).Ticks); writer.Write((byte)((DateTime)value).Kind); }
            else if (type == typeof(TimeSpan)) { writer.Write((byte)17); writer.Write(((TimeSpan)value).Ticks); }
            else if (type == typeof(DateTimeOffset)) { writer.Write((byte)18); writer.Write(((DateTimeOffset)value).Ticks); writer.Write(((DateTimeOffset)value).Offset.Ticks); }
            else return false;
            return true;
        }

        private static void WriteText(BinaryWriter writer, string value)
        {
            if (writer is DigestWriter digest) { digest.WriteText(value); return; }
            byte[] bytes = Utf8.GetBytes(value);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private class DigestWriter : BinaryWriter
        {
            private readonly byte[] textBuffer = new byte[4096];
            // 同一次摘要中的重复短字符串只编码一次；字典随writer释放，不缓存对局。
            private readonly Dictionary<string,byte[]> shortTexts=new Dictionary<string,byte[]>(StringComparer.Ordinal);
            internal DigestWriter(Stream stream, bool reuseLeafRecords) : base(stream, Utf8, true)
            {
#if ENABLE_IL2CPP || UNITY_EDITOR
                if (reuseLeafRecords && GameStateCloneService.NormalizedShape.Value)
                {
                    leafRecords = new Dictionary<(NormalizedValueKind, bool, long, string, string, string), byte[]>();
                    allowFlatValues = true;
                }
#endif
            }

#if ENABLE_IL2CPP || UNITY_EDITOR
            private readonly Dictionary<(NormalizedValueKind, bool, long, string, string, string), byte[]> leafRecords;
            private readonly bool allowFlatValues;
            private Dictionary<NormalizedValue, byte[]> flatValues;
            private int flatValueStorageBytes;
            internal long FlatValueHits, FlatValueBytes;
            private MemoryStream flatValueBuffer;
            private DigestWriter flatValueWriter;

            private DigestWriter(Stream stream, DigestWriter parent) : base(stream, Utf8, true)
            {
                shortTexts = parent.shortTexts;
                leafRecords = parent.leafRecords;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) { flatValueWriter?.Dispose(); flatValueBuffer?.Dispose(); }
                base.Dispose(disposing);
            }

            private static bool SameValueFields(NormalizedValue a, NormalizedValue b) =>
                a.Kind == b.Kind && a.BooleanValue == b.BooleanValue && a.IntegerValue == b.IntegerValue &&
                a.StringValue == b.StringValue && a.ReferenceType == b.ReferenceType && a.ReferenceId == b.ReferenceId;

            private static int ValueFieldsHash(NormalizedValue value)
            {
                unchecked
                {
                    int hash = ((int)value.Kind * 397 ^ (value.BooleanValue ? 1 : 0)) * 397 ^ value.IntegerValue.GetHashCode();
                    hash = hash * 397 ^ (value.StringValue?.GetHashCode() ?? 0);
                    hash = hash * 397 ^ (value.ReferenceType?.GetHashCode() ?? 0);
                    return hash * 397 ^ (value.ReferenceId?.GetHashCode() ?? 0);
                }
            }

            private static bool FlatLeaf(NormalizedValue value) => value != null &&
                value.Items != null && value.Items.GetType() == typeof(List<NormalizedValue>) && value.Items.Count == 0 &&
                value.Properties != null && value.Properties.GetType() == typeof(List<NormalizedValueEntry>) && value.Properties.Count == 0 &&
                value.StringValue?.Length <= 256 && value.ReferenceType?.Length <= 256 && value.ReferenceId?.Length <= 256;

            private static bool CanRecordFlatValue(NormalizedValue value)
            {
                if (value.Items == null || value.Properties == null ||
                    value.Items.GetType() != typeof(List<NormalizedValue>) || value.Properties.GetType() != typeof(List<NormalizedValueEntry>) ||
                    value.Items.Count + value.Properties.Count == 0 || value.Items.Count + value.Properties.Count > 2 ||
                    value.StringValue?.Length > 256 || value.ReferenceType?.Length > 256 || value.ReferenceId?.Length > 256) return false;
                foreach (var item in value.Items) if (!FlatLeaf(item)) return false;
                foreach (var entry in value.Properties)
                    if (entry == null || entry.Name?.Length > 128 || !FlatLeaf(entry.Value)) return false;
                return true;
            }

            // 精确比较全部持久字段及两个列表的次序，不能使用按Kind忽略闲置字段的语义相等。
            // 键只借用于无回调的本次同步摘要，writer释放后全部丢弃。
            private sealed class FlatValueComparer : IEqualityComparer<NormalizedValue>
            {
                internal static readonly FlatValueComparer Instance = new FlatValueComparer();
                public bool Equals(NormalizedValue a, NormalizedValue b)
                {
                    if (!SameValueFields(a, b) || a.Items.Count != b.Items.Count || a.Properties.Count != b.Properties.Count) return false;
                    for (int i = 0; i < a.Items.Count; i++) if (!SameValueFields(a.Items[i], b.Items[i])) return false;
                    for (int i = 0; i < a.Properties.Count; i++)
                        if (a.Properties[i].Name != b.Properties[i].Name || !SameValueFields(a.Properties[i].Value, b.Properties[i].Value)) return false;
                    return true;
                }
                public int GetHashCode(NormalizedValue value)
                {
                    unchecked
                    {
                        int hash = (ValueFieldsHash(value) * 397 ^ value.Items.Count) * 397 ^ value.Properties.Count;
                        foreach (var item in value.Items) hash = hash * 397 ^ ValueFieldsHash(item);
                        foreach (var entry in value.Properties)
                            hash = (hash * 397 ^ (entry.Name?.GetHashCode() ?? 0)) * 397 ^ ValueFieldsHash(entry.Value);
                        return hash;
                    }
                }
            }

            private bool TryWriteFlatValue(NormalizedValue value, TypePlan plan, HashSet<object> active)
            {
                if (!allowFlatValues || !CanRecordFlatValue(value)) return false;
                flatValues ??= new Dictionary<NormalizedValue, byte[]>(FlatValueComparer.Instance);
                if (flatValues.TryGetValue(value, out var bytes))
                {
                    Write(bytes);
                    FlatValueHits++;
                    FlatValueBytes += bytes.Length;
                    return true;
                }
                // 有界工作集；超限仍完整编码，不改变规范流，也不保留额外状态图。
                const int maximumBytes = 4 * 1024 * 1024;
                if (flatValues.Count >= 2048 || flatValueStorageBytes >= maximumBytes) return false;
                flatValueBuffer ??= new MemoryStream();
                flatValueWriter ??= new DigestWriter(flatValueBuffer, this);
                flatValueBuffer.SetLength(0);
                flatValueBuffer.Position = 0;
                WriteObjectFields(flatValueWriter, value, plan, active, false, false);
                flatValueWriter.Flush();
                bytes = flatValueBuffer.ToArray();
                if (bytes.Length <= maximumBytes - flatValueStorageBytes)
                {
                    flatValues.Add(value, bytes);
                    flatValueStorageBytes += bytes.Length;
                }
                Write(bytes);
                return true;
            }
            private Dictionary<string, byte[]> propertyPrefixes;
            private byte[] stringLeafPrefix;

            private Dictionary<string,(OperationWindowState State,byte[] Bytes)> windowRecords;
            private bool? windowLayout;
            private Dictionary<string, (OperationCommandContext State, byte[] Bytes)> commandContexts;
            private int commandContextBytes;
            private bool? commandContextLayout;

            private static bool KnownCommandContext(TypePlan plan)
            {
                string[] fields = { nameof(OperationCommandContext.ActingPlayerId), nameof(OperationCommandContext.MainWindowPlayerIdAtCreation),
                    nameof(OperationCommandContext.OperationWindowId), nameof(OperationCommandContext.OriginMainOperationWindowId),
                    nameof(OperationCommandContext.SourceCommandId), nameof(OperationCommandContext.SourceEffectId),
                    nameof(OperationCommandContext.SourceMainNodeId), nameof(OperationCommandContext.WindowFacts),
                    nameof(OperationCommandContext.WindowGeneration), nameof(OperationCommandContext.WindowKind) };
                if (plan.Fields.Length != fields.Length) return false;
                for (int i = 0; i < fields.Length; i++) if (plan.Fields[i].Field.Name != fields[i]) return false;
                return KnownWindowLayout(KnownDto<OperationWindowState>.Plan);
            }

            private static bool FitsContextRecord(OperationCommandContext context)
            {
                var window = context.WindowFacts;
                return !string.IsNullOrEmpty(context.SourceCommandId) && ShortWindowText(context.SourceCommandId) &&
                    ShortWindowText(context.OperationWindowId) && ShortWindowText(context.OriginMainOperationWindowId) &&
                    ShortWindowText(context.SourceMainNodeId) && ShortWindowText(context.SourceEffectId) && ShortWindowText(context.WindowKind) &&
                    (window == null || (ShortWindowText(window.OperationWindowId) && ShortWindowText(window.WindowKind) &&
                    ShortWindowText(window.SourceMainNodeId) && ShortWindowText(window.SourceEffectId) && ShortWindowText(window.SourceSchedulingGroupId) &&
                    ShortWindowText(window.ParentOperationWindowId) && CanRecordSeats(window.AuthorizedPlayerIds) && CanRecordSeats(window.AvailablePlayerIds)));
            }

            private static bool SameContext(OperationCommandContext a, OperationCommandContext b) =>
                a.ActingPlayerId == b.ActingPlayerId && a.MainWindowPlayerIdAtCreation == b.MainWindowPlayerIdAtCreation &&
                a.OperationWindowId == b.OperationWindowId && a.OriginMainOperationWindowId == b.OriginMainOperationWindowId &&
                a.SourceCommandId == b.SourceCommandId && a.SourceEffectId == b.SourceEffectId && a.SourceMainNodeId == b.SourceMainNodeId &&
                a.WindowGeneration == b.WindowGeneration && a.WindowKind == b.WindowKind &&
                (a.WindowFacts == null ? b.WindowFacts == null : b.WindowFacts != null && SameWindow(a.WindowFacts, b.WindowFacts));

            internal bool TryWriteCommandContext(OperationCommandContext context, TypePlan plan, HashSet<object> active)
            {
                if (leafRecords == null) return false;
                commandContextLayout ??= KnownCommandContext(plan);
                if (commandContextLayout != true || !FitsContextRecord(context)) return false;
                commandContexts ??= new Dictionary<string, (OperationCommandContext, byte[])>(StringComparer.Ordinal);
                if (commandContexts.TryGetValue(context.SourceCommandId, out var stored))
                {
                    if (!SameContext(context, stored.State)) return false;
                    Write(stored.Bytes);
                    return true;
                }
                if (commandContexts.Count >= 384 || commandContextBytes >= 1024 * 1024) return false;
                using (var buffer = new MemoryStream())
                using (var writer = new BinaryWriter(buffer, Utf8, true))
                {
                    WriteObjectFields(writer, context, plan, active, false, false);
                    writer.Flush();
                    byte[] bytes = buffer.ToArray();
                    if (bytes.Length <= 1024 * 1024 - commandContextBytes)
                    {
                        commandContexts.Add(context.SourceCommandId, (context.Clone(), bytes));
                        commandContextBytes += bytes.Length;
                    }
                    Write(bytes);
                    return true;
                }
            }


            private static bool KnownWindowLayout(TypePlan plan)
            {
                string[] fields = { nameof(OperationWindowState.AuthorizedPlayerIds), nameof(OperationWindowState.AvailablePlayerIds),
                    nameof(OperationWindowState.ClosedAtStateRevision), nameof(OperationWindowState.Lifecycle),
                    nameof(OperationWindowState.OpenedAtStateRevision), nameof(OperationWindowState.OpenedOrdinal),
                    nameof(OperationWindowState.OperationWindowId), nameof(OperationWindowState.ParentOperationWindowId),
                    nameof(OperationWindowState.SourceEffectId), nameof(OperationWindowState.SourceMainNodeId),
                    nameof(OperationWindowState.SourceSchedulingGroupId), nameof(OperationWindowState.WindowGeneration), nameof(OperationWindowState.WindowKind) };
                if (plan.Fields.Length!=fields.Length) return false;
                for (int i=0;i<fields.Length;i++) if (plan.Fields[i].Field.Name!=fields[i]) return false;
                return true;
            }
            private static bool SameSeats(List<int> a,List<int> b)
            {
                if (a==null || b==null) return a==b;
                if (a.Count!=b.Count) return false;
                for (int i=0;i<a.Count;i++) if (a[i]!=b[i]) return false;
                return true;
            }
            private static bool CanRecordSeats(List<int> seats) =>
                seats==null || (seats.GetType()==typeof(List<int>) && seats.Count<=16);
            private static bool ShortWindowText(string value) => value==null || value.Length<=256;
            private static bool SameWindow(OperationWindowState a,OperationWindowState b) =>
                a.OperationWindowId==b.OperationWindowId && a.WindowGeneration==b.WindowGeneration && a.WindowKind==b.WindowKind &&
                a.SourceMainNodeId==b.SourceMainNodeId && a.SourceEffectId==b.SourceEffectId &&
                a.SourceSchedulingGroupId==b.SourceSchedulingGroupId && a.ParentOperationWindowId==b.ParentOperationWindowId &&
                a.Lifecycle==b.Lifecycle && a.OpenedOrdinal==b.OpenedOrdinal &&
                a.OpenedAtStateRevision==b.OpenedAtStateRevision && a.ClosedAtStateRevision==b.ClosedAtStateRevision &&
                SameSeats(a.AuthorizedPlayerIds,b.AuthorizedPlayerIds) && SameSeats(a.AvailablePlayerIds,b.AvailablePlayerIds);

            internal bool TryWriteWindow(OperationWindowState window,TypePlan plan,HashSet<object> active)
            {
                if (leafRecords==null) return false;
                windowLayout ??= KnownWindowLayout(plan);
                if (windowLayout!=true || string.IsNullOrEmpty(window.OperationWindowId) ||
                    !ShortWindowText(window.OperationWindowId) || !ShortWindowText(window.WindowKind) || !ShortWindowText(window.SourceMainNodeId) ||
                    !ShortWindowText(window.SourceEffectId) || !ShortWindowText(window.SourceSchedulingGroupId) || !ShortWindowText(window.ParentOperationWindowId) ||
                    !CanRecordSeats(window.AuthorizedPlayerIds) || !CanRecordSeats(window.AvailablePlayerIds))
                    return false;
                if (windowRecords==null) windowRecords=new Dictionary<string,(OperationWindowState,byte[])>(StringComparer.Ordinal);
                if (windowRecords.TryGetValue(window.OperationWindowId,out var cached))
                {
                    if (SameWindow(window,cached.State)) { Write(cached.Bytes); return true; }
                }
                else if (windowRecords.Count>=256) return false;
                using (var output=new MemoryStream())
                using (var original=new BinaryWriter(output,Utf8,true))
                {
                    WriteObjectFields(original,window,plan,active,false,false);
                    original.Flush();
                    byte[] bytes=output.ToArray();
                    windowRecords[window.OperationWindowId]=(GameStateCloneService.DeepClone(window),bytes);
                    Write(bytes);
                }
                return true;
            }


            internal bool TryWriteProperty(NormalizedValueEntry entry, TypePlan plan, HashSet<object> active)
            {
                if (leafRecords == null || entry.Name == null || entry.Name.Length > 128) return false;
                if (propertyPrefixes == null) propertyPrefixes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                if (!propertyPrefixes.TryGetValue(entry.Name, out var prefix))
                {
                    if (propertyPrefixes.Count >= 512 || plan.Fields.Length != 2 ||
                        plan.Fields[0].Field.Name != nameof(entry.Name) || plan.Fields[1].Field.Name != nameof(entry.Value))
                        return false;
                    using (var buffer = new MemoryStream())
                    using (var plain = new BinaryWriter(buffer, Utf8, true))
                    {
                        plain.Write((byte)32); plain.Write(plan.TypeRecord); plain.Write(plan.Fields.Length);
                        plain.Write(plan.Fields[0].Record); plain.Write((byte)1); RuleStateDigestService.WriteText(plain, entry.Name);
                        plain.Write(plan.Fields[1].Record);
                        plain.Flush();
                        prefix = buffer.ToArray();
                    }
                    propertyPrefixes.Add(entry.Name, prefix);
                }
                Write(prefix);
                WriteKnownDto(this, entry.Value, active, false);
                return true;
            }

            // 字符串是此布局最后一个字段。复用空串之前的同一份规范字节，每次编码当前文本。
            private bool TryWriteStringLeaf(NormalizedValue leaf, TypePlan plan, HashSet<object> active)
            {
                if (leaf.Kind != NormalizedValueKind.String || leaf.StringValue == null || leaf.BooleanValue ||
                    leaf.IntegerValue != 0 || leaf.ReferenceType != string.Empty || leaf.ReferenceId != string.Empty)
                    return false;
                if (stringLeafPrefix == null)
                {
                    if (plan.Fields[plan.Fields.Length - 1].Field.Name != nameof(leaf.StringValue)) return false;
                    using (var buffer = new MemoryStream())
                    using (var plain = new BinaryWriter(buffer, Utf8, true))
                    {
                        var empty = new NormalizedValue { Kind = NormalizedValueKind.String };
                        WriteObjectFields(plain, empty, plan, active, false, false);
                        plain.Flush();
                        var prefix = buffer.ToArray();
                        Array.Resize(ref prefix, prefix.Length - sizeof(int));
                        stringLeafPrefix = prefix;
                    }
                }
                Write(stringLeafPrefix);
                WriteText(leaf.StringValue);
                return true;
            }

            // 每次都读取整份叶数据；空容器的精确类型及闲置字段都参与判定。仅在本次摘要内复用相同字节。
            internal bool TryWriteLeaf(NormalizedValue leaf, TypePlan plan, HashSet<object> active)
            {
                if (leafRecords == null) return false;
                if (leaf.Items?.Count > 0 || leaf.Properties?.Count > 0) return TryWriteFlatValue(leaf, plan, active);
                if (leaf.Items == null || leaf.Items.Count != 0 ||
                    leaf.Items.GetType() != typeof(List<NormalizedValue>) || leaf.Properties == null ||
                    leaf.Properties.Count != 0 || leaf.Properties.GetType() != typeof(List<NormalizedValueEntry>)) return false;
                if (leaf.StringValue?.Length > 128 || leaf.ReferenceType?.Length > 128 || leaf.ReferenceId?.Length > 128)
                    return TryWriteStringLeaf(leaf, plan, active);

                var key = (leaf.Kind, leaf.BooleanValue, leaf.IntegerValue, leaf.StringValue, leaf.ReferenceType, leaf.ReferenceId);
                if (!leafRecords.TryGetValue(key, out byte[] bytes))
                {
                    if (leafRecords.Count >= 256) return TryWriteStringLeaf(leaf, plan, active);
                    using (var buffer = new MemoryStream())
                    using (var plainWriter = new BinaryWriter(buffer, Utf8, true))
                    {
                        WriteObjectFields(plainWriter, leaf, plan, active, false, false);
                        plainWriter.Flush();
                        bytes = buffer.ToArray();
                    }
                    leafRecords.Add(key, bytes);
                }
                Write(bytes);
                return true;
            }
#endif
            internal void WriteText(string value)
            {
                if(value.Length==0){Write(0);return;}
                if(value.Length<=128)
                {
                    if(shortTexts.TryGetValue(value,out var record)){Write(record.Length);Write(record);return;}
                    if(shortTexts.Count<4096)
                    {
                        record=Utf8.GetBytes(value);shortTexts.Add(value,record);Write(record.Length);Write(record);return;
                    }
                }
                Write(Utf8.GetByteCount(value));
                for (int offset = 0; offset < value.Length;)
                {
                    int count = Math.Min(1024, value.Length - offset);
                    if (offset + count < value.Length && char.IsHighSurrogate(value[offset + count - 1])) count--;
                    int bytes = Utf8.GetBytes(value, offset, count, textBuffer, 0);
                    Write(textBuffer, 0, bytes); offset += count;
                }
            }
        }

        // 标量与字段记录直接写到同一块规范缓冲区；只在块满或计算完成时调用 SHA 流。
        private sealed class BufferedDigestWriter : DigestWriter
        {
            internal const int BufferSize = 65536;
            private readonly byte[] output = new byte[BufferSize];
            private int used;

            internal BufferedDigestWriter(Stream stream, bool reuseLeafRecords) : base(stream, reuseLeafRecords) { }

            private int Available => output.Length - used;

            private Span<byte> Reserve(int length)
            {
                var span = output.AsSpan(used, length);
                used += length;
                return span;
            }

            private void Append(ReadOnlySpan<byte> bytes)
            {
                while (bytes.Length > Available)
                {
                    int length = Available;
                    bytes.Slice(0, length).CopyTo(Reserve(length));
                    Drain();
                    bytes = bytes.Slice(length);
                }
                bytes.CopyTo(Reserve(bytes.Length));
            }

            private void Drain()
            {
                if (used == 0) return;
                int length = used;
                used = 0;
                OutStream.Write(output, 0, length);
            }

            public override void Flush()
            {
                Drain();
                base.Flush();
            }

            public override void Write(bool value) => Write((byte)(value ? 1 : 0));
            public override void Write(byte value)
            {
                if (used == output.Length) Drain();
                output[used++] = value;
            }

            public override void Write(short value) => Write(unchecked((ushort)value));
            public override void Write(int value) => Write(unchecked((uint)value));
            public override void Write(long value) => Write(unchecked((ulong)value));
            public override void Write(ushort value)
            {
                if (Available >= sizeof(ushort))
                    BinaryPrimitives.WriteUInt16LittleEndian(Reserve(sizeof(ushort)), value);
                else
                {
                    Span<byte> bytes = stackalloc byte[sizeof(ushort)];
                    BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
                    Append(bytes);
                }
            }

            public override void Write(uint value)
            {
                if (Available >= sizeof(uint))
                    BinaryPrimitives.WriteUInt32LittleEndian(Reserve(sizeof(uint)), value);
                else
                {
                    Span<byte> bytes = stackalloc byte[sizeof(uint)];
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
                    Append(bytes);
                }
            }

            public override void Write(ulong value)
            {
                if (Available >= sizeof(ulong))
                    BinaryPrimitives.WriteUInt64LittleEndian(Reserve(sizeof(ulong)), value);
                else
                {
                    Span<byte> bytes = stackalloc byte[sizeof(ulong)];
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
                    Append(bytes);
                }
            }

            public override void Write(float value) => Write(BitConverter.SingleToInt32Bits(value));
            public override void Write(double value) => Write(BitConverter.DoubleToInt64Bits(value));
            public override void Write(byte[] buffer) => Write(buffer, 0, buffer.Length);
            public override void Write(byte[] buffer, int index, int count) => Append(buffer.AsSpan(index, count));
        }

        private static Expression ScalarExpression(Expression writer, Expression value, Type type)
        {
            Expression Byte(byte tag) => Expression.Call(writer, nameof(BinaryWriter.Write), null, Expression.Constant(tag));
            if (type.IsEnum)
            {
                var underlying = Enum.GetUnderlyingType(type);
                return Expression.Block(Byte(20), Expression.Call(writer, nameof(BinaryWriter.Write), null,
                    Expression.Constant(TypeRecord(type))), ScalarExpression(writer, Expression.Convert(value, underlying), underlying));
            }
            if (type == typeof(string))
                return Expression.IfThenElse(Expression.Equal(value, Expression.Constant(null, typeof(string))), Byte(0),
                    Expression.Block(Byte(1), Expression.Call(typeof(RuleStateDigestService).GetMethod(nameof(WriteText), BindingFlags.NonPublic | BindingFlags.Static), writer, value)));
            byte tag = type == typeof(bool) ? (byte)2 : type == typeof(byte) ? (byte)3 : type == typeof(sbyte) ? (byte)4 :
                type == typeof(short) ? (byte)5 : type == typeof(ushort) ? (byte)6 : type == typeof(int) ? (byte)7 :
                type == typeof(uint) ? (byte)8 : type == typeof(long) ? (byte)9 : type == typeof(ulong) ? (byte)10 :
                type == typeof(char) ? (byte)11 : type == typeof(float) ? (byte)12 : type == typeof(double) ? (byte)13 : (byte)0;
            if (tag == 0) return null;
            if (type == typeof(sbyte)) value = Expression.Convert(value, typeof(byte));
            if (type == typeof(char)) value = Expression.Convert(value, typeof(ushort));
            return Expression.Block(Byte(tag), Expression.Call(writer, nameof(BinaryWriter.Write), null, value));
        }

        private static string TypeName(Type type)
        {
            if (type.IsArray) return TypeName(type.GetElementType()) + "[" + type.GetArrayRank().ToString(CultureInfo.InvariantCulture) + "]";
            if (!type.IsGenericType) return type.FullName;
            var name = new StringBuilder(type.GetGenericTypeDefinition().FullName).Append('<');
            Type[] arguments = type.GetGenericArguments();
            for (int i = 0; i < arguments.Length; i++)
            {
                if (i > 0) name.Append(',');
                name.Append(TypeName(arguments[i]));
            }
            return name.Append('>').ToString();
        }

        private static byte[] Record(params string[] values)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Utf8, true))
            {
                foreach (string value in values) WriteText(writer, value);
                writer.Flush();
                return stream.ToArray();
            }
        }

#if ENABLE_IL2CPP || UNITY_EDITOR
        static partial void FindHistoryWriter(Type type, FieldPlan[] fields,
            ref Action<BinaryWriter, object, HashSet<object>, bool, bool> result);
#endif

        private sealed class TypePlan
        {
            internal readonly byte[] TypeRecord;
            internal readonly FieldPlan[] Fields;
            internal readonly int LogMessageCount;
            internal readonly bool HandlesOmittedOptionalFields;
            internal readonly Action<BinaryWriter,object,HashSet<object>,bool,bool> WriteFields;
            internal TypePlan(Type type)
            {
                if (type.IsPrimitive || !Attribute.IsDefined(type, typeof(SerializableAttribute), true))
                    throw new InvalidOperationException("规则摘要要求可序列化 DTO：" + TypeName(type));
                TypeRecord = Record(TypeName(type));
                var fields = new List<FieldInfo>();
                for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
                    foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (!field.IsStatic && !field.IsNotSerialized) fields.Add(field);
                fields.Sort((left, right) =>
                {
                    int owner = StringComparer.Ordinal.Compare(TypeName(left.DeclaringType), TypeName(right.DeclaringType));
                    return owner != 0 ? owner : StringComparer.Ordinal.Compare(left.Name, right.Name);
                });
                Fields = fields.ConvertAll(field => new FieldPlan(field)).ToArray();
                foreach(var field in Fields)if(field.LogMessage)LogMessageCount++;
#if ENABLE_IL2CPP || UNITY_EDITOR
                Action<BinaryWriter, object, HashSet<object>, bool, bool> historyWriter = null;
                FindHistoryWriter(type, Fields, ref historyWriter);
                if (historyWriter != null) { HandlesOmittedOptionalFields = true; WriteFields = historyWriter; return; }
#endif
                try
                {
                    var writer=Expression.Parameter(typeof(BinaryWriter),"writer");
                    var source=Expression.Parameter(typeof(object),"source");
                    var active=Expression.Parameter(typeof(HashSet<object>),"active");
                    var root=Expression.Parameter(typeof(bool),"root");
                    var logs=Expression.Parameter(typeof(bool),"logs");
                    var operations=new List<Expression>();
                    var writeValue=typeof(RuleStateDigestService).GetMethod(nameof(WriteValue),BindingFlags.Static|BindingFlags.NonPublic);
                    foreach(var field in Fields)
                    {
                        var value=Expression.Field(Expression.Convert(source,field.Field.DeclaringType),field.Field);
                        Type fieldType=field.Field.FieldType;
                        Expression nextLogs=Expression.AndAlso(root,Expression.Constant(field.RootLogs));
                        Expression write=ScalarExpression(writer,value,fieldType);
                        if(write==null)
                        {
                            MethodInfo known=null;Type argument=fieldType;
                            if(IsKnownDto(fieldType))known=typeof(RuleStateDigestService).GetMethod(nameof(WriteKnownDto),BindingFlags.Static|BindingFlags.NonPublic);
                            else if(fieldType.IsGenericType && fieldType.GetGenericTypeDefinition()==typeof(List<>) && IsKnownDto(fieldType.GetGenericArguments()[0]))
                            {argument=fieldType.GetGenericArguments()[0];known=typeof(RuleStateDigestService).GetMethod(nameof(WriteKnownList),BindingFlags.Static|BindingFlags.NonPublic);}
                            write=known!=null ? Expression.Call(known.MakeGenericMethod(argument),writer,value,active,nextLogs) :
                                Expression.Call(writeValue,writer,Expression.Convert(value,typeof(object)),active,Expression.Constant(false),nextLogs);
                        }
                        var operation=Expression.Block(Expression.Call(writer,nameof(BinaryWriter.Write),null,Expression.Constant(field.Record)),write);
                        operations.Add(field.LogMessage ? Expression.IfThen(Expression.Not(logs),operation) : (Expression)operation);
                    }
                    operations.Add(Expression.Empty());
                    WriteFields=Expression.Lambda<Action<BinaryWriter,object,HashSet<object>,bool,bool>>(
                        Expression.Block(operations),writer,source,active,root,logs).Compile();
                }
                catch(Exception exception) when(exception is NotSupportedException || exception is MemberAccessException || exception is ArgumentException)
                { WriteFields=null; }
            }
        }

        private sealed class FieldPlan
        {
            internal readonly FieldInfo Field;
            internal readonly Func<object, object> Get;
            internal readonly Action<BinaryWriter, object> WriteScalar;
            internal readonly byte[] Record;
            internal readonly bool RootLogs, LogMessage;
            internal FieldPlan(FieldInfo field)
            {
                Field = field;
                Get = field.GetValue;
                try
                {
                    var target = Expression.Parameter(typeof(object), "target");
                    var value = Expression.Field(Expression.Convert(target, field.DeclaringType), field);
                    Get = Expression.Lambda<Func<object, object>>(Expression.Convert(value, typeof(object)), target).Compile();
                    var writer = Expression.Parameter(typeof(BinaryWriter), "writer");
                    var scalar = ScalarExpression(writer, value, field.FieldType);
                    if (scalar != null) WriteScalar = Expression.Lambda<Action<BinaryWriter, object>>(scalar, writer, target).Compile();
                }
                catch (Exception exception) when (exception is NotSupportedException || exception is MemberAccessException || exception is ArgumentException) { }
                Record = EffectRuntimeState.IsRuleJournalStorage(field)
                    ? RuleStateDigestService.Record(TypeName(field.DeclaringType), nameof(EffectRuntimeState.Journal), TypeName(typeof(List<RuleJournalEntry>)))
                    : RuleStateDigestService.Record(TypeName(field.DeclaringType), field.Name, TypeName(field.FieldType));
                RootLogs = field.DeclaringType == typeof(GameState) && field.Name == nameof(GameState.Logs);
                LogMessage = field.DeclaringType == typeof(GameLogEntry) && field.Name == nameof(GameLogEntry.Message);
            }
        }

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public new bool Equals(object left, object right) => ReferenceEquals(left, right);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }
    }
}
