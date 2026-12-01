using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using YC.Application.Sessions;
using YC.Domain.State;

namespace YC.Tests.EditMode.ExpansionRules
{
    public sealed class PreparedEffectPublicationTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void PublicationPreservesExistingReferencesAndCopiesNewEntries(bool aliases)
        {
            GameState Target()
            {
                var state = new GameState();
                var first = new PlayerState { PlayerId = 1, Name = "甲" };
                state.Players.Add(first);
                state.Players.Add(aliases ? first : new PlayerState { PlayerId = 2, Name = "乙" });
                return state;
            }

            var actual = Target();
            var reference = Target();
            var source = GameStateCloneService.DeepClone(actual);
            source.Players[0].Name = "第一处";
            source.Players[1].Name = "第二处";
            source.Players.Add(new PlayerState { PlayerId = 3, Name = "新席" });
            var retained = actual.Players.ToArray();
            var publish = typeof(GameStateCloneService).GetMethod("PublishPreparedState", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(publish, Is.Not.Null);
            GameStateCloneService.CopyTo(reference, source);
            using (GameStateCloneService.VerifySchedulingPublicationCopies())
                publish.Invoke(null, new object[] { actual, source });
            Assert.That(GameStateCloneService.AreEquivalent(actual, reference), Is.True);
            Assert.That(actual.Players[0], Is.SameAs(retained[0]));
            Assert.That(actual.Players[1], Is.SameAs(retained[1]));
            Assert.That(ReferenceEquals(actual.Players[0], actual.Players[1]), Is.EqualTo(aliases));
            Assert.That(actual.Players[2], Is.Not.SameAs(source.Players[2]));
            source.Players[2].Name = "源图后续变动";
            Assert.That(actual.Players[2].Name, Is.EqualTo("新席"));
        }
    }

    public sealed class PublicationShapeTraversalTests
    {
        [Serializable] private sealed class DerivedValues : List<NormalizedValue> { public NormalizedValue Extra; }
        [Serializable] private sealed class DerivedPlayers : List<PlayerState> { public NormalizedValue Extra; }
        private static readonly MethodInfo Prove = typeof(GameStateCloneService).GetMethod("HasUniqueMutableReferences", BindingFlags.NonPublic | BindingFlags.Static);
        private static bool Unique(GameState state) => (bool)Prove.Invoke(null, new object[] { state });
        [Test]
        public void NormalizedPayloadComparisonPreservesInactiveFieldsNullEntriesAndDerivedListState()
        {
            var method = typeof(GameStateCloneService).GetMethod("IdenticalNormalizedField", BindingFlags.NonPublic | BindingFlags.Static);
            var compare = (Func<NormalizedValue,NormalizedValue,bool,bool>)method.CreateDelegate(typeof(Func<NormalizedValue,NormalizedValue,bool,bool>));
            var label = new string('源', 2);
            var source = NormalizedValue.CreateInteger(5);
            source.StringValue = label;
            source.Properties = new List<NormalizedValueEntry> { null, new NormalizedValueEntry { Name = label, Value = null } };
            var clone = GameStateCloneService.DeepClone(source);
            foreach (bool readOnly in new[] { false, true })
            {
                Assert.That(compare(source, clone, readOnly), Is.True);
                clone.Properties[1].Name = new string('源', 2);
                Assert.That(compare(source, clone, readOnly), Is.False);
                clone.Properties[1].Name = label;
                clone.Items = null;
                Assert.That(compare(source, clone, readOnly), Is.False);
                clone.Items = new List<NormalizedValue>();
                clone.StringValue = "";
                Assert.That(compare(source, clone, readOnly), Is.False);
                clone.StringValue = label;
            }
            source.Items = new DerivedValues { Extra = NormalizedValue.CreateInteger(7) };
            clone.Items = new DerivedValues { Extra = NormalizedValue.CreateInteger(7) };
            Assert.That(compare(source, clone, true), Is.True);
            Assert.That(compare(source, clone, false), Is.False);
            ((DerivedValues)clone.Items).Extra.IntegerValue++;
            Assert.That(compare(source, clone, true), Is.False);
        }

        [Test]
        public void NativeListPlansUseExactListTypesAndPreserveComparisonAndCopyRules()
        {
            var get = typeof(GameStateCloneService).GetMethod("GetNativeListPlan", BindingFlags.Static | BindingFlags.NonPublic);
            foreach (var type in new[] { typeof(List<string>), typeof(List<PlayerState>), typeof(List<NormalizedValue>) })
                Assert.That(get.Invoke(null, new object[] { type }), Is.Not.Null, type.FullName);
            Assert.That(get.Invoke(null, new object[] { typeof(DerivedPlayers) }), Is.Null);
            var source = State();
            var label = new string('甲', 2);
            source.EffectRuntime.DispatchReceipts.Add(new DispatchReceipt { AttachedEffectIds = new List<string> { label, null, label } });
            var clone = GameStateCloneService.DeepClone(source);
            var ids = clone.EffectRuntime.DispatchReceipts[0].AttachedEffectIds;
            Assert.That(ids, Is.Not.SameAs(source.EffectRuntime.DispatchReceipts[0].AttachedEffectIds));
            Assert.That(ids[0], Is.SameAs(label));
            var identical = typeof(GameStateCloneService).GetMethod("HasIdenticalReadOnlyBaseline",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(identical.Invoke(null, new object[] { clone, source }), Is.True);
            ids[0] = new string('甲', 2);
            Assert.That(identical.Invoke(null, new object[] { clone, source }), Is.False);
            Assert.That(GameStateCloneService.AreEquivalent(source, clone), Is.True);
            ids.RemoveAt(1);
            Assert.That(GameStateCloneService.AreEquivalent(source, clone), Is.False);
            Assert.That(GameStateCloneService.AreEquivalentIgnoringEffectRuntime(source, clone), Is.True);
            GameStateCloneService.CopyTo(clone, source);
            Assert.That(clone.EffectRuntime.DispatchReceipts[0].AttachedEffectIds, Is.SameAs(ids));
            Assert.That(ids, Is.EqualTo(new[] { label, null, label }));
            Assert.That(ids[0], Is.SameAs(label));
        }
        [Test]
        public void CompiledStatePlansIncludeEffectNodesAndPreserveHistoricalFieldsAndReferences()
        {
            var loadPlan = typeof(GameStateCloneService).GetMethod("GetNativeStatePlan",
                BindingFlags.Static | BindingFlags.NonPublic);
            foreach (var type in new[] { typeof(EffectNodeRuntimeState), typeof(RuleEvent), typeof(DispatchReceipt) })
                Assert.That(loadPlan.Invoke(null, new object[] { type }), Is.Not.Null, type.FullName);
            var state = State();
            var originalEvent = state.EffectRuntime.RuleEvents[0];
            var work = GameStateCloneService.DeepClone(state);
            work.EffectRuntime.RuleEvents[0].PlayerId = 23;
            work.EffectRuntime.RuleEvents[0].HostOnlyPayload = NormalizedValue.CreateString("私有结算");
            work.EffectRuntime.DispatchReceipts.Add(new DispatchReceipt { AttachedEffectIds = new List<string> { "child" } });
            GameStateCloneService.CopyTo(state, work);
            Assert.That(state.EffectRuntime.RuleEvents[0], Is.SameAs(originalEvent));
            Assert.That(originalEvent.PlayerId, Is.EqualTo(23));
            Assert.That(originalEvent.HostOnlyPayload.StringValue, Is.EqualTo("私有结算"));
            work.EffectRuntime.DispatchReceipts[0].AttachedEffectIds.Clear();
            Assert.That(state.EffectRuntime.DispatchReceipts[0].AttachedEffectIds, Is.EqualTo(new[] { "child" }));
        }
        private static GameState State()
        {
            var state = new GameState { GameId = "isolated.publication.shape" };
            state.Players.Add(new PlayerState { PlayerId = 1 });
            state.EffectRuntime.RuleEvents.Add(new RuleEvent { EventId = "event", Payload = NormalizedValue.CreateObject(new[] {
                new NormalizedValueEntry { Name = "array", Value = NormalizedValue.CreateArray(new[] { NormalizedValue.CreateString("甲"), NormalizedValue.CreateString("乙") }) } }) });
            return state;
        }
        [Test]
        public void AliasesCyclesDormantListsAndDerivedContainersMatchTheOriginalFullTraversal()
        {
            var changes = new Action<GameState>[] {
                s => { },
                s => s.EffectRuntime.RuleEvents.Add(new RuleEvent { EventId = "alias", Payload = s.EffectRuntime.RuleEvents[0].Payload }),
                s => { var v=s.EffectRuntime.RuleEvents[0].Payload.Properties[0].Value; v.Items[1]=v.Items[0]; },
                s => { var v=s.EffectRuntime.RuleEvents[0].Payload.Properties[0].Value; v.Items[1].Properties=v.Items[0].Properties; },
                s => { var v=s.EffectRuntime.RuleEvents[0].Payload.Properties[0].Value; v.Items.Add(v); },
                s => { var v=s.EffectRuntime.RuleEvents[0].Payload; v.Kind=NormalizedValueKind.Integer; v.Items.Add(v); },
                s => { var v=s.EffectRuntime.RuleEvents[0].Payload; v.Items=null; v.Properties[0].Value.Properties=null; },
                s => { var v=s.EffectRuntime.RuleEvents[0].Payload; v.Items=new DerivedValues { Extra=v }; },
                s => { var v=s.EffectRuntime.RuleEvents[0].Payload; v.Items=new DerivedValues { Extra=NormalizedValue.CreateInteger(3) }; },
                s => s.Players.Add(s.Players[0]),
                s => { var values=new DerivedPlayers { Extra=s.EffectRuntime.RuleEvents[0].Payload }; values.Add(s.Players[0]); s.Players=values; },
                s => { var values=new DerivedPlayers { Extra=NormalizedValue.CreateInteger(4) }; values.Add(s.Players[0]); s.Players=values; },
                s => s.EffectRuntime.PlayerOrderSnapshot = s.LaunchPlayerOrder,
                s => { s.LaunchPlayerOrder=null; s.Players=null; },
                s => { s.LaunchPlayerOrder.AddRange(new[] { 1, 2, 3, 1 }); }
            };
            for (int i=0;i<changes.Length;i++)
            {
                var state=State(); changes[i](state); bool reference;
                using (GameStateCloneService.UseFullPublicationShapeTraversalForDiagnostics()) reference=Unique(state);
                Assert.That(Unique(state),Is.EqualTo(reference),"案例"+i);
                using (GameStateCloneService.VerifySchedulingPublicationCopies()) Assert.That(Unique(state),Is.EqualTo(reference));
            }
        }

        [Test]
        public void OptionalRecordedGraphChecksMatchOriginalTraversalAndMeasureBothPaths()
        {
            string Arg(string key) => Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith(key + "="))?.Substring(key.Length + 1);
            string sources = Arg("--yc-publication-profile-sources"), report = Arg("--yc-publication-profile-report");
            if (sources == null || report == null) Assert.Ignore("仅显式提供原检查点与新报告路径时执行；不计正常界面验收。");
            var results = new List<object>();
            foreach (string source in sources.Split('|'))
            {
                var data = JsonConvert.DeserializeObject<MatchSaveData>((string)JObject.Parse(File.ReadAllText(source))["Payload"]);
                var settings = (JsonSerializerSettings)typeof(HostRecoveryService).GetField("ArchiveSettings", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                var state = JsonConvert.DeserializeObject<HostSessionArchiveDto>(data.ArchiveJson, settings).Snapshot.State;
                var baseline = GameStateCloneService.DeepClone(state);
                bool original;
                using (GameStateCloneService.UseFullPublicationShapeTraversalForDiagnostics()) original = Unique(state);
                Assert.That(Unique(state), Is.EqualTo(original));
                for (int i = 0; i < 4; i++)
                    foreach (bool full in i % 2 == 0 ? new[] { true, false } : new[] { false, true })
                    {
                        using var mode = full ? GameStateCloneService.UseFullPublicationShapeTraversalForDiagnostics() : null;
                        long allocated = GC.GetAllocatedBytesForCurrentThread(); var clock = Stopwatch.StartNew();
                        bool actual = Unique(state); clock.Stop();
                        results.Add(new { Source = Path.GetFileName(source), Index = i, FullTraversal = full, Seconds = clock.Elapsed.TotalSeconds,
                            AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated, Unique = actual });
                        Assert.That(actual, Is.EqualTo(original));
                    }
                using (GameStateCloneService.VerifySchedulingPublicationCopies()) Assert.That(Unique(state), Is.EqualTo(original));
                Assert.That(GameStateCloneService.AreEquivalent(state, baseline), Is.True, "引用检查不能改写原检查点。");
            }
            File.WriteAllText(report, JsonConvert.SerializeObject(new { Scope = "七处原检查点引用检查隔离对照，不计正常点击P95", AllEquivalent = true,
                OriginalUnchanged = true, ForcedGc = false, Results = results }, Formatting.Indented));
        }
    }
}
