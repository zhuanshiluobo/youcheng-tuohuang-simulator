using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Tests.EditMode.ExpansionRules
{
    public sealed class RuleDigestStreamingCompatibilityTests
    {
        private enum Small : sbyte { Negative = -12 }
        [Serializable] private sealed class Mixed
        {
            private int privateValue = -23;
            public string Text = null;
            public Small Enum = Small.Negative;
            public bool Boolean = true;
            public byte Byte = 255;
            public sbyte SignedByte = -127;
            public short Short = short.MinValue;
            public ushort UnsignedShort = ushort.MaxValue;
            public int Integer = int.MinValue;
            public uint UnsignedInteger = uint.MaxValue;
            public long Long = long.MinValue;
            public ulong UnsignedLong = ulong.MaxValue;
            public char Character = '\u96ea';
            public float Float = float.NaN;
            public double Double = double.NegativeInfinity;
            public decimal Decimal = 0.100m;
            public DateTime Date = new DateTime(2026,11,3,1,2,3,DateTimeKind.Utc);
            public DateTimeOffset Offset = new DateTimeOffset(2026,11,3,9,2,3,TimeSpan.FromHours(8));
            public Guid Guid = System.Guid.Parse("f841c154-04e4-4600-b665-0123456789ab");
            public TimeSpan Span = TimeSpan.FromTicks(-31);
            public List<object> Values = new List<object>{null, "混合😀", -3, new[]{"雪",null}, NormalizedValue.CreateInteger(-7)};
            public object Array = System.Array.CreateInstance(typeof(int),new[]{2,2},new[]{-1,3});
            [NonSerialized] public string Ignored = "不入摘要";
        }
        private static byte[] Bytes(Type service, object value, bool bufferedWriter = false)
        {
            using var stream = new MemoryStream();
            using var writer = bufferedWriter
                ? (BinaryWriter)Activator.CreateInstance(service.GetNestedType("BufferedDigestWriter", BindingFlags.NonPublic),
                    BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { stream, true }, null)
                : new BinaryWriter(stream,new UTF8Encoding(false,true),true);
            service.GetMethod("WriteValue",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,
                new object[]{writer,value,new HashSet<object>(),false,false});
            writer.Flush();return stream.ToArray();
        }
        [Test]
        public void FieldWritersKeepEveryExistingScalarEnumPrivateFieldAndContainerByte()
        {
            var prior = CultureInfo.CurrentCulture;
            try
            {
                foreach(string culture in new[]{"zh-CN","fr-FR","en-US"})
                {
                    CultureInfo.CurrentCulture = new CultureInfo(culture);
                    foreach (object value in new object[] { new Mixed(), null, new Mixed { Text = "斜线\\引号\"\n😀" },
                        new Mixed { Text = new string('雪', 22000) + "😀" + new string('字', 22003) } })
                    {
                        byte[] expected = Bytes(typeof(LegacyRuleStateDigestReference), value);
                        Assert.That(Bytes(typeof(RuleStateDigestService), value), Is.EqualTo(expected), culture);
                        Assert.That(Bytes(typeof(RuleStateDigestService), value, bufferedWriter: true), Is.EqualTo(expected), culture);
                    }
                }
            }
            finally { CultureInfo.CurrentCulture = prior; }
        }
        [Test]
        public void ContentLockSnapshotUsesNewDigestVersion()
        {
            // 独立参考编码器逐字段写入；为完整字段编码比较填充可选扩展字段。
            // 这些字段为空时的 R956 旧摘要由 PreparationR956SaveFixtureTests 单独验证。
            var state = new GameState { GameId = "event-choice-digest-version", PreparationRuntime = new PreparationRuntimeState() };
            Assert.That(RuleStateDigestService.DigestVersion, Is.EqualTo("yc.rule-state.sha256.v3"));
            Assert.That(RuleStateDigestService.Compute(state), Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(LegacyRuleStateDigestReference.Compute(state)));
            state.RuleConfiguration = new YC.Domain.Rules.GameRuleConfiguration();
            string before = RuleStateDigestService.Compute(state);
            state.RuleConfiguration.LockedContentPacks.Add(new YC.Domain.Rules.ContentPackLock { PackId = "demo.pack", Version = "1.0.0", ContentHash = new string('a', 64) });
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(before));
            var clone = state.RuleConfiguration.Clone(); clone.LockedContentPacks[0].Version = "2.0.0";
            Assert.That(state.RuleConfiguration.LockedContentPacks[0].Version, Is.EqualTo("1.0.0"));
        }

        [Test]
        public void StreamingUtf8KeepsLongSurrogateBoundariesNullsAndInvalidInputBehavior()
        {
            var state = new GameState {GameId = new string('雪',1023)+"😀"+new string('x',4096), ContentPackHash=null,
                PreparationRuntime = new PreparationRuntimeState()};
            state.Logs.Add(new GameLogEntry{Message="本地日志正文应继续排除"});
            string expected = LegacyRuleStateDigestReference.ComputeCurrent(state);
            Assert.That(RuleStateDigestService.Compute(state), Is.EqualTo(expected));
            var baseline = typeof(RuleStateDigestService).GetMethod("ComputeWithBufferedStreamForDiagnostics",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(baseline.Invoke(null, new object[] { state }), Is.EqualTo(expected));
            state.GameId="invalid\ud800";
            Assert.Throws<EncoderFallbackException>(()=>RuleStateDigestService.Compute(state));
            Assert.Throws<EncoderFallbackException>(()=>LegacyRuleStateDigestReference.ComputeCurrent(state));
            state.GameId="after invalid text";
            Assert.That(RuleStateDigestService.Compute(state),Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
        }

        [Test]
        public void RepeatedShortTextsPastWorkingSetCapacityKeepBytesAndLaterInputChanges()
        {
            var state=new GameState{GameId="isolated.digest.short-texts",ContentPackHash=new string('雪',129),
                PreparationRuntime = new PreparationRuntimeState()};
            for(int i=0;i<5000;i++)
            {
                string text=i.ToString("D6",CultureInfo.InvariantCulture)+new string('雪',120+i%3);
                state.Decks.CharacterDeck.Values.Add(text);state.Decks.CharacterDiscard.Values.Add(text);
            }
            var before=RuleStateDigestService.Compute(state);
            Assert.That(before,Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
            state.Decks.CharacterDiscard.Values[0]="changed";
            Assert.That(RuleStateDigestService.Compute(state),Is.Not.EqualTo(before));
            Assert.That(RuleStateDigestService.Compute(state),Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
        }

        private static NormalizedValue FlatPayload(long value) => NormalizedValue.CreateObject(new List<NormalizedValueEntry> {
            new NormalizedValueEntry { Name = "first", Value = NormalizedValue.CreateInteger(value) },
            new NormalizedValueEntry { Name = "second", Value = NormalizedValue.CreateString("相同历史😀") }
        });

        private static GameState PayloadState(NormalizedValue first, NormalizedValue second)
        {
            var state = new GameState { GameId = "digest.flat-records", PreparationRuntime = new PreparationRuntimeState() };
            state.EffectRuntime.Journal.Add(new RuleJournalEntry { Payload = first });
            state.EffectRuntime.Journal.Add(new RuleJournalEntry { Payload = second });
            return state;
        }

        [Test]
        public void FlatPayloadReuseReadsDormantFieldsAndOrderedPropertiesEveryTime()
        {
            var mutations = new Action<NormalizedValue>[] {
                v => v.BooleanValue = true, v => v.IntegerValue = -8,
                v => v.StringValue = null, v => v.ReferenceType = "unused", v => v.ReferenceId = "other",
                v => v.Kind = NormalizedValueKind.Array, v => v.Properties.Reverse(),
                v => v.Properties[0].Name = null, v => v.Properties[0].Value.Kind = NormalizedValueKind.Null,
                v => v.Properties[0].Value.BooleanValue = true, v => v.Properties[0].Value.IntegerValue++,
                v => v.Properties[0].Value.StringValue = "unused", v => v.Properties[0].Value.ReferenceType = "player",
                v => v.Properties[0].Value.ReferenceId = "p2", v => v.Properties[0].Value.Items = null,
                v => v.Properties[0].Value.Properties = null,
                v => v.Items.Add(NormalizedValue.CreateString("额外元素"))
            };
            foreach (var mutate in mutations)
            {
                var second = FlatPayload(3);
                var state = PayloadState(FlatPayload(3), second);
                string before = RuleStateDigestService.Compute(state);
                Assert.That(before, Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
                mutate(second);
                string after = RuleStateDigestService.Compute(state);
                Assert.That(after, Is.Not.EqualTo(before));
                Assert.That(after, Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
            }
        }

        [Test]
        public void FlatPayloadWorkingSetLimitAndIndependentCallsKeepTheCompleteDigest()
        {
            var state = PayloadState(FlatPayload(0), FlatPayload(0));
            for (int i = 1; i <= 4300; i++)
            {
                state.EffectRuntime.Journal.Add(new RuleJournalEntry { Payload = FlatPayload(i) });
                state.EffectRuntime.Journal.Add(new RuleJournalEntry { Payload = FlatPayload(i) });
            }
            string before = RuleStateDigestService.Compute(state);
            Assert.That(before, Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
            state.EffectRuntime.Journal[state.EffectRuntime.Journal.Count - 1].Payload.Properties[1].Value.StringValue = "变更后";
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(before));
            Assert.That(RuleStateDigestService.Compute(state), Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
            var other = PayloadState(FlatPayload(-2), FlatPayload(-2));
            string expected = LegacyRuleStateDigestReference.ComputeCurrent(other);
            System.Threading.Tasks.Parallel.For(0, 4, _ => Assert.That(RuleStateDigestService.Compute(other), Is.EqualTo(expected)));
        }

        [Test]
        public void FlatPayloadFallbackKeepsCycleAndInvalidUtf8Rejection()
        {
            var second = FlatPayload(1);
            var state = PayloadState(FlatPayload(1), second);
            Assert.That(RuleStateDigestService.Compute(state), Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
            second.Properties[0].Value = second;
            Assert.Throws<InvalidOperationException>(() => RuleStateDigestService.Compute(state));
            second.Properties[0].Value = NormalizedValue.CreateString("invalid\ud800");
            Assert.Throws<EncoderFallbackException>(() => RuleStateDigestService.Compute(state));
            second.Properties[0].Value = NormalizedValue.CreateString("恢复正常");
            Assert.That(RuleStateDigestService.Compute(state), Is.EqualTo(LegacyRuleStateDigestReference.ComputeCurrent(state)));
        }
    }
}
