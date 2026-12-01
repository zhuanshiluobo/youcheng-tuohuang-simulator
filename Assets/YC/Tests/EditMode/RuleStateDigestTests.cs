using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using NUnit.Framework;
using YC.Application.Sessions;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Tests.EditMode
{
    public sealed class RuleStateDigestTests
    {
        private static JsonSerializerSettings ArchiveSettings => (JsonSerializerSettings)typeof(HostRecoveryService)
            .GetField("ArchiveSettings", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

        [TestCase(typeof(DispatchReceipt))]
        [TestCase(typeof(EffectNodeRuntimeState))]
        [TestCase(typeof(InteractionRequest))]
        [TestCase(typeof(RuleEvent))]
        [TestCase(typeof(RuleJournalEntry))]
        [TestCase(typeof(NormalizedValue))]
        [TestCase(typeof(NormalizedValueEntry))]
        public void HistoryPlanWritesTheCanonicalBytesOfEveryField(Type type)
        {
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            const BindingFlags methods = BindingFlags.NonPublic | BindingFlags.Static;
            var service = typeof(RuleStateDigestService);
            var planType = service.GetNestedType("TypePlan", BindingFlags.NonPublic);
            var plan = Activator.CreateInstance(planType, instance, null, new object[] { type }, null);
            var fields = (Array)planType.GetField("Fields", instance).GetValue(plan);
            object[] arguments = { type, fields, null };
            service.GetMethod("FindHistoryWriter", methods).Invoke(null, arguments);
            var write = (Action<BinaryWriter, object, HashSet<object>, bool, bool>)arguments[2];
            Assert.That(write, Is.Not.Null, type.Name);
            var value = Activator.CreateInstance(type);
            var genericWrite = service.GetMethod("WriteValue", methods);

            void CompareFields()
            {
                using var expected = new MemoryStream();
                using var actual = new MemoryStream();
                using var reference = new BinaryWriter(expected);
                using var generated = new BinaryWriter(actual);
                foreach (object entry in fields)
                {
                    var fieldType = entry.GetType();
                    var field = (FieldInfo)fieldType.GetField("Field", instance).GetValue(entry);
                    reference.Write((byte[])fieldType.GetField("Record", instance).GetValue(entry));
                    genericWrite.Invoke(null, new object[] { reference, field.GetValue(value), new HashSet<object>(), false, false });
                }
                write(generated, value, new HashSet<object>(), false, false);
                reference.Flush();
                generated.Flush();
                Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()), type.Name);
            }

            CompareFields();
            foreach (var field in type.GetFields())
            {
                if (field.IsStatic) continue;
                if (field.FieldType == typeof(string)) field.SetValue(value, field.Name + "中😀");
                else if (field.FieldType == typeof(int)) field.SetValue(value, int.MinValue);
                else if (field.FieldType == typeof(long)) field.SetValue(value, long.MaxValue);
                else if (field.FieldType == typeof(bool)) field.SetValue(value, true);
                else if (field.FieldType.IsEnum) field.SetValue(value, Enum.ToObject(field.FieldType, 77));
                else if (field.FieldType == typeof(NormalizedValue)) field.SetValue(value, NormalizedValue.CreateString("历史"));
            }
            CompareFields();
            foreach (var field in type.GetFields())
                if (!field.IsStatic && !field.FieldType.IsValueType) field.SetValue(value, null);
            CompareFields();
        }

        private static GameState SmallState()
        {
            var state = new GameState { GameId = "规则摘要-α", Round = 2, ActionRound = 1, CurrentPlayerId = 1,
                EventDeckSeed = 71, ContentPackHash = "fixed-content", RandomRuntime = GameplayRandomRuntime.Create("规则摘要-α") };
            state.Players.Add(new PlayerState { PlayerId = 1, Name = "玩家甲", Score = 3 });
            state.Decks.CharacterDeck.Values.AddRange(new[] { "hidden-a", "hidden-b", "hidden-c" });
            GameplayRandomRuntime.Next(state.RandomRuntime, state.GameId, state.EventDeckSeed, GameplayRandomRuntime.DeckShuffle, 10);
            state.EffectRuntime.InteractionRequests.Add(new InteractionRequest { InteractionId = "digest-request", RequestId = "digest-request",
                AnsweringPlayerId = 1, CandidateIds = new List<string> { "choice-a", "choice-b" }, Status = "open" });
            state.Logs.Add(new GameLogEntry { Sequence = 1, CommandId = "digest-command", PlayerId = 1, Message = "本地显示正文" });
            return state;
        }

        [Test]
        public void BoundaryHashTimingCountsCanonicalBytesAcrossBufferedWrites()
        {
            var state = SmallState();
            var measured = typeof(RuleStateDigestService).GetMethod("ComputeWithHashTiming", BindingFlags.NonPublic | BindingFlags.Static);
            long Check()
            {
                object[] arguments = { state, 0L, 0L };
                Assert.That(measured.Invoke(null, arguments), Is.EqualTo(RuleStateDigestService.Compute(state)));
                Assert.That((long)arguments[1], Is.GreaterThanOrEqualTo(0));
                Assert.That((long)arguments[2], Is.GreaterThan(0));
                return (long)arguments[2];
            }
            long original = Check();
            const int extraBytes = 2 * 65536 + 13;
            state.Players[0].Name += new string('x', extraBytes);
            Assert.That(Check() - original, Is.EqualTo(extraBytes));
        }

        [Test]
        public void PropertyAndStringPrefixesPreserveHistoryAfterCacheFills()
        {
            var state = SmallState();
            var fields = new NormalizedValue { Kind = NormalizedValueKind.Object };
            for (int i = 0; i < 570; i++)
            {
                var item = new NormalizedValue { Kind = NormalizedValueKind.Object };
                item.Properties.Add(new NormalizedValueEntry { Name = "字段" + i, Value = NormalizedValue.CreateString("编号" + i) });
                state.EffectRuntime.Journal.Add(new RuleJournalEntry { Payload = item });
            }
            state.EffectRuntime.Journal.Add(new RuleJournalEntry { Payload = fields });
            var repeated = new NormalizedValueEntry { Name = "字段0", Value = NormalizedValue.CreateString(new string('文', 150) + "😀") };
            fields.Properties.Add(repeated);
            fields.Properties.Add(new NormalizedValueEntry { Name = null, Value = null });
            fields.Properties.Add(null);
            var baseline = typeof(RuleStateDigestService).GetMethod("ComputeCore", BindingFlags.NonPublic | BindingFlags.Static);
            string Compare()
            {
                string actual = RuleStateDigestService.Compute(state);
                Assert.That(actual, Is.EqualTo((string)baseline.Invoke(null, new object[] { state, false })));
                return actual;
            }
            var before = Compare();
            repeated.Value.ReferenceId = null;
            Assert.That(Compare(), Is.Not.EqualTo(before));
            before = Compare();
            repeated.Value.StringValue = null;
            Assert.That(Compare(), Is.Not.EqualTo(before));
            repeated.Value = fields;
            Assert.Throws<InvalidOperationException>(() => RuleStateDigestService.Compute(state));
        }

        [Test]
        public void RepeatedHistoryLeavesPreserveAllCanonicalBytes()
        {
            var state = SmallState();
            var baseline = typeof(RuleStateDigestService).GetMethod("ComputeCore", BindingFlags.NonPublic | BindingFlags.Static);
            void Compare() => Assert.That(RuleStateDigestService.Compute(state),
                Is.EqualTo((string)baseline.Invoke(null, new object[] { state, false })));

            var first = NormalizedValue.CreateString("中文😀");
            var second = NormalizedValue.CreateString("中文😀");
            var values = new[] { first, second };
            foreach (var value in values) state.EffectRuntime.Journal.Add(new RuleJournalEntry { Payload = value });
            Compare();
            var previous = RuleStateDigestService.Compute(state);
            foreach (Action change in new Action[] {
                () => second.BooleanValue = true, () => second.IntegerValue = long.MinValue,
                () => second.Kind = (NormalizedValueKind)41, () => second.ReferenceId = null,
                () => second.ReferenceType = "引用", () => second.StringValue = null,
                () => second.Items = null, () => second.Properties.Add(new NormalizedValueEntry { Name = "子项", Value = first }) })
            {
                change();
                Compare();
                var current = RuleStateDigestService.Compute(state);
                Assert.That(current, Is.Not.EqualTo(previous));
                previous = current;
            }
            for (int i = 0; i < 300; i++)
                state.EffectRuntime.Journal.Add(new RuleJournalEntry { Payload = NormalizedValue.CreateInteger(i) });
            Compare();
            second.Properties[0].Value = second;
            Assert.Throws<InvalidOperationException>(() => RuleStateDigestService.Compute(state));
        }

        [Test]
        public void FormalState_CloneAndHostSerializationRoundTripMatchWithoutMutation()
        {
            string path = Environment.GetEnvironmentVariable("YC_RULE_DIGEST_STATE");
            GameState state;
            if (string.IsNullOrEmpty(path)) state = SmallState();
            else
            {
                // 检查输入按持久字段原值加载；避免初始化列表与输入叠加。
                var inputSerializer = JsonSerializer.Create(ArchiveSettings);
                inputSerializer.ObjectCreationHandling = ObjectCreationHandling.Replace;
                using (var input = new JsonTextReader(File.OpenText(path))) state = inputSerializer.Deserialize<GameState>(input);
            }
            ItemZoneLegacyProjection.Bind(state);
            string digest = RuleStateDigestService.Compute(state);
            Assert.That(digest, Does.Match("^[0-9a-f]{64}$"));
            var clone = GameStateCloneService.DeepClone(state);
            Assert.That(RuleStateDigestService.Compute(clone), Is.EqualTo(digest));
            string archive = HostRecoveryService.SerializeArchive(new HostSessionArchiveDto { Snapshot = new HostSnapshotDto { State = state } });
            var restored = JsonConvert.DeserializeObject<HostSessionArchiveDto>(archive, ArchiveSettings).Snapshot.State;
            ItemZoneLegacyProjection.Bind(restored);
            Assert.That(RuleStateDigestService.Compute(restored), Is.EqualTo(digest));
            Assert.That(GameStateCloneService.AreEquivalent(state, clone), Is.True, "摘要计算必须不修改权威字段图。");
        }

        [Test]
        public void RuleFacts_RandomHiddenOrderRequestResultAndRevisionChangeDigest()
        {
            var state = SmallState();
            string baseline = RuleStateDigestService.Compute(state);
            GameplayRandomRuntime.Next(state.RandomRuntime, state.GameId, state.EventDeckSeed, GameplayRandomRuntime.DeckShuffle, 10);
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline), "真实连续随机推进必须被捕获。");
            baseline = RuleStateDigestService.Compute(state);
            string first = state.Decks.CharacterDeck.Values[0];
            state.Decks.CharacterDeck.Values[0] = state.Decks.CharacterDeck.Values[1]; state.Decks.CharacterDeck.Values[1] = first;
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline), "隐藏牌原顺序必须保留。");
            baseline = RuleStateDigestService.Compute(state);
            state.EffectRuntime.InteractionRequests[0].NormalizedAnswer = NormalizedValue.CreateString("choice-a");
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline), "开放请求结果不能漏掉。");
            baseline = RuleStateDigestService.Compute(state);
            state.EffectRuntime.StateRevision++;
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline));
        }

        [Test]
        public void Encoding_ExcludesOnlyProvenLogTextAndKeepsCultureLengthAndNullDistinct()
        {
            var state = SmallState();
            string baseline = RuleStateDigestService.Compute(state);
            state.Logs[0].Message = "不同语言的本地日志正文";
            Assert.That(RuleStateDigestService.Compute(state), Is.EqualTo(baseline));
            state.Logs[0].CommandId = "different-id";
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline), "日志幂等事实不能一并排除。");
            baseline = RuleStateDigestService.Compute(state);
            var culture = CultureInfo.CurrentCulture; var uiCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR"); CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar-SA");
                Assert.That(RuleStateDigestService.Compute(state), Is.EqualTo(baseline));
            }
            finally { CultureInfo.CurrentCulture = culture; CultureInfo.CurrentUICulture = uiCulture; }
            state.Players[0].Name = null; baseline = RuleStateDigestService.Compute(state);
            state.Players[0].Name = ""; Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline));
            state.PendingChoice = new PendingChoiceState { OptionIds = new List<string> { "ab", "c" } }; baseline = RuleStateDigestService.Compute(state);
            state.PendingChoice.OptionIds = new List<string> { "a", "bc" }; Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline));
            baseline = RuleStateDigestService.Compute(state);
            state.EffectRuntime.LastFaultMessage = "不同的规则故障";
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline));
            Assert.Throws<ArgumentNullException>(() => RuleStateDigestService.Compute(null));
        }

        public static readonly List<string> VerifiedOperationFields = new List<string>();

        [Test]
        public void NewOperationWindowAndEveryPersistedContextMemberRemainVisible()
        {
            var state = SmallState();
            FieldInfo windows = typeof(EffectRuntimeState).GetField("OperationWindows");
            Assert.That(windows, Is.Not.Null, "需要共享稳定后的真实Domain字段，不能用替身宣称窗口兼容。");
            var records = (IList)windows.GetValue(state.EffectRuntime);
            var window = Activator.CreateInstance(windows.FieldType.GetGenericArguments()[0]); records.Add(window);
            VerifiedOperationFields.Clear();
            CheckMembers(state, window, "EffectRuntime.OperationWindows[*]");
            CheckMember(state, state.EffectRuntime, typeof(EffectRuntimeState).GetField("OperationWindowSchemaVersion"), "EffectRuntime");
            CheckMember(state, state.EffectRuntime, typeof(EffectRuntimeState).GetField("NextOperationWindowOrdinal"), "EffectRuntime");
            Type contextType = typeof(GameState).Assembly.GetType("YC.Domain.State.OperationCommandContext", true);
            CheckContext(state, state.EffectRuntime, "CurrentOperationContext", contextType, "EffectRuntime");
            var node = new EffectNodeRuntimeState(); state.EffectRuntime.EffectNodes.Add(node);
            CheckContext(state, node, "OperationContext", contextType, "EffectRuntime.EffectNodes[*]");
            CheckContext(state, node, "ContinuationOperationContext", contextType, "EffectRuntime.EffectNodes[*]");
            CheckContext(state, state.EffectRuntime.InteractionRequests[0], "OperationContext", contextType, "EffectRuntime.InteractionRequests[*]");
            var ruleEvent = new RuleEvent(); state.EffectRuntime.RuleEvents.Add(ruleEvent);
            CheckContext(state, ruleEvent, "OperationContext", contextType, "EffectRuntime.RuleEvents[*]");
            Assert.That(RuleStateDigestService.Compute(GameStateCloneService.DeepClone(state)), Is.EqualTo(RuleStateDigestService.Compute(state)));
        }

        private static void CheckContext(GameState state, object target, string name, Type type, string path)
        {
            FieldInfo field = target.GetType().GetField(name);
            Assert.That(field, Is.Not.Null, path + "." + name);
            string baseline = RuleStateDigestService.Compute(state);
            var context = Activator.CreateInstance(type); field.SetValue(target, context);
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(baseline), path + "." + name);
            CheckMembers(state, context, path + "." + name);
        }

        private static void CheckMembers(GameState state, object target, string path)
        {
            foreach (FieldInfo field in target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public).Where(field => !field.IsNotSerialized))
                CheckMember(state, target, field, path);
        }

        private static void CheckMember(GameState state, object target, FieldInfo field, string path)
        {
            Assert.That(field, Is.Not.Null);
            string before = RuleStateDigestService.Compute(state);
            if (field.FieldType == typeof(string)) field.SetValue(target, ((string)field.GetValue(target) ?? "") + "-changed");
            else if (field.FieldType == typeof(int)) field.SetValue(target, (int)field.GetValue(target) + 1);
            else if (field.FieldType == typeof(long)) field.SetValue(target, (long)field.GetValue(target) + 1);
            else if (field.FieldType.IsEnum) field.SetValue(target, Enum.ToObject(field.FieldType, Convert.ToInt32(field.GetValue(target)) == 0 ? 1 : 0));
            else if (field.FieldType == typeof(List<int>)) ((List<int>)field.GetValue(target)).Add(99);
            else if (field.FieldType.FullName == "YC.Domain.State.OperationWindowState")
            {
                var nested = Activator.CreateInstance(field.FieldType); field.SetValue(target, nested);
                Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(before), path + "." + field.Name);
                VerifiedOperationFields.Add(path + "." + field.Name);
                CheckMembers(state, nested, path + "." + field.Name);
                return;
            }
            else Assert.Fail("新增窗口字段需要明确兼容小例：" + path + "." + field.Name);
            Assert.That(RuleStateDigestService.Compute(state), Is.Not.EqualTo(before), path + "." + field.Name);
            VerifiedOperationFields.Add(path + "." + field.Name);
        }
    }
}
