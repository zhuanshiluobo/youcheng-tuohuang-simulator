using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace YC.Domain.State
{
    // 只在显式端侧性能采样中启用。记录标识和单调时钟，不持有世界、候选或私密载荷。
    public sealed class EffectStepTiming : IDisposable
    {
        public readonly struct Sample
        {
            public readonly string EffectId, ParentId, TypeId, Stage;
            public readonly long Start, End;
            public readonly long? WorldCloneTicks, WorldCopyTicks, ThreadAllocatedBytes;
            internal Sample(string id, string parent, string type, string stage, long start, long end, long cloneTicks, long copyTicks, long? allocated)
            {
                EffectId = id; ParentId = parent; TypeId = type; Stage = stage; Start = start; End = end;
                WorldCloneTicks = cloneTicks == 0 ? (long?)null : cloneTicks;
                WorldCopyTicks = copyTicks == 0 ? (long?)null : copyTicks;
                ThreadAllocatedBytes = allocated;
            }
        }

        [ThreadStatic] private static EffectStepTiming current;
        private readonly EffectStepTiming previous;
        private readonly List<Sample> samples = new List<Sample>();
        private long worldCloneTicks, worldCopyTicks;
        // 仅显式的分配采样启用。运行时可能实现了API却始终返回0，先在规则线程验证。
        [ThreadStatic] private static int allocationSupport;
        private readonly bool measureMemory;
        private readonly long initialBytes;
        private readonly int initialCollections;
        private long cloneBytes, copyBytes, otherWorldBytes;
        private bool missingWorldBytes;
        public sealed class MemorySample
        {
            public long? RuleThreadBytes, WorldCloneBytes, WorldCopyBytes, OtherWorldBytes;
            public int? ProcessGen0Collections;
        }
        public MemorySample Memory { get; private set; }

        private static long ReadAllocated()
        {
            try { return GC.GetAllocatedBytesForCurrentThread(); }
            catch (Exception) { allocationSupport = -1; return -1; }
        }
        private static int ReadCollections()
        {
            try { return GC.CollectionCount(0); }
            catch (Exception) { return -1; }
        }
        private long CaptureBytes() => measureMemory && allocationSupport == 1 ? ReadAllocated() : -1;
        private long? EndBytes(long start)
        {
            if (start < 0) return null;
            long end = CaptureBytes();
            return end >= start ? end - start : (long?)null;
        }
        internal static long BeginWorldBytes() => current?.CaptureBytes() ?? -1;
        // 沿用规则线程已有的整图计时。子阶段和包住它的 execute 各保留自己的区间，分析时按包含关系拆分。
        internal static void RecordWorldOperation(string phase, long ticks, long startBytes)
        {
            var capture = current;
            if (capture == null) return;
            if (phase == "handler.clone") capture.worldCloneTicks += ticks;
            else if (phase == "handler.copy") capture.worldCopyTicks += ticks;
            if (capture.measureMemory)
            {
                var bytes = capture.EndBytes(startBytes);
                if (!bytes.HasValue) capture.missingWorldBytes = true;
                else if (phase == "handler.clone") capture.cloneBytes += bytes.Value;
                else if (phase == "handler.copy") capture.copyBytes += bytes.Value;
                else capture.otherWorldBytes += bytes.Value;
            }
        }
        public int Omitted { get; private set; }
        public EffectStepTiming() : this(false) { }
        public EffectStepTiming(bool measureMemory)
        {
            this.measureMemory = measureMemory;
            if (measureMemory)
            {
                if (allocationSupport == 0)
                {
                    long before = ReadAllocated();
                    var probe = new byte[4096];
                    long after = ReadAllocated();
                    allocationSupport = before >= 0 && after >= before && after - before >= probe.Length ? 1 : -1;
                    GC.KeepAlive(probe);
                }
                initialCollections = ReadCollections();
                initialBytes = CaptureBytes();
            }
            previous = current; current = this;
        }
        public Sample[] ToArray() => samples.ToArray();
        public void Dispose()
        {
            if (!ReferenceEquals(current, this)) return;
            current = previous;
            if (!measureMemory) return;
            long? total = EndBytes(initialBytes);
            int collections = ReadCollections();
            bool complete = total.HasValue && !missingWorldBytes && cloneBytes + copyBytes + otherWorldBytes <= total.Value;
            Memory = new MemorySample {
                RuleThreadBytes = total, WorldCloneBytes = complete ? cloneBytes : (long?)null,
                WorldCopyBytes = complete ? copyBytes : (long?)null, OtherWorldBytes = complete ? otherWorldBytes : (long?)null,
                ProcessGen0Collections = initialCollections >= 0 && collections >= initialCollections ? collections - initialCollections : (int?)null
            };
        }

        public readonly struct Span : IDisposable
        {
            private readonly EffectStepTiming owner;
            private readonly string id, parent, type, stage;
            private readonly long start;
            private readonly long cloneAtStart, copyAtStart, bytesAtStart;
            internal Span(EffectStepTiming owner, EffectNodeRuntimeState node, string stage)
            {
                this.owner = owner; this.stage = stage;
                id = node.EffectId; parent = node.ParentEffectId; type = node.EffectTypeId;
                cloneAtStart = owner.worldCloneTicks; copyAtStart = owner.worldCopyTicks;
                bytesAtStart = owner.CaptureBytes();
                start = Stopwatch.GetTimestamp();
            }
            public void Dispose()
            {
                if (owner == null) return;
                long end = Stopwatch.GetTimestamp();
                if (owner.samples.Count < 4096) owner.samples.Add(new Sample(id, parent, type, stage, start, end,
                    owner.worldCloneTicks - cloneAtStart, owner.worldCopyTicks - copyAtStart, owner.EndBytes(bytesAtStart)));
                else owner.Omitted++;
            }
        }
        internal static Span Measure(EffectNodeRuntimeState node, string stage) =>
            current == null || node == null ? default : new Span(current, node, stage);
    }
}
