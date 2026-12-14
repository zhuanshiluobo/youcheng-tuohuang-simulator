using System.Linq;
using NUnit.Framework;
using YC.Domain.Effects;
using YC.Domain.State;
using YC.Domain.Travel;

namespace YC.Tests.EditMode.ExpansionRules
{
    public sealed partial class RouteResourceSelectionTests
    {
        [Test]
        public void ImmediateExploreCancellationReturnsToEntrySelectionAndDeclineKeepsBudget()
        {
            Production(out var state, out var registry, out _);
            var engine = new EffectTreeExecutor(state, registry);
            string root = engine.CreateRoot(CompileLua("Effect.ExecuteMainAction({player=ctx.playerId,executionMode='immediate',allowedActionTypes={'explore'}})"));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);

            var entry = state.EffectRuntime.InteractionRequests.Last(r => r.Status == "open");
            Assert.That(entry.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(engine.TrySubmitInteraction(entry.GetStableInteractionId(), 1, entry.StateRevision,
                NormalizedValue.CreateString("explore"), out string reason), Is.True, reason);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);

            var request = Selection(state);
            Submit(state, registry, request, new[] { request.CandidateIds.Single(id => id.EndsWith(".cancel", System.StringComparison.Ordinal)) });

            // 取消探索后应自动退回主要行动入口选择，而非消耗或直接失败
            var returned = state.EffectRuntime.InteractionRequests.Last(r => r.Status == "open");
            Assert.That(returned.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(RouteTollEscrowService.QueryBalance(state, 1).Reserved, Is.Zero);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));

            state = ExploreRecover(state, registry, "即时探索取消后退回入口冷恢复");
            engine = new EffectTreeExecutor(state, registry);
            returned = state.EffectRuntime.InteractionRequests.Last(r => r.Status == "open");
            Assert.That(engine.TrySubmitInteraction(returned.GetStableInteractionId(), 1, returned.StateRevision,
                NormalizedValue.CreateBoolean(false), out reason), Is.True, reason);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);

            var node = ExploreRoot(state, root);
            Assert.That(node.Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(ItemTransferEffectExecutor.Text(node.NormalizedResult, "outcome"), Is.EqualTo("declined"));
            Assert.That(ItemTransferEffectExecutor.Value(node.NormalizedResult, "executed").BooleanValue, Is.False);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
        }

        [TestCase(false)][TestCase(true)]
        public void ImmediateExploreExecutesNestedAndWaitsForResponsesAcrossRecovery(bool fault)
        {
            Production(out var state, out var registry, out _);
            if (fault) registry.RegisterEventHandler(new EffectEventHandlerRegistration("api18.event_fault", EventCardEffectEventTypeIds.Revealed, "*", "api18.event_fault",
                c => { throw new KernelException("api18.event_fault", "API-18 隔离必要响应故障。"); }, role: EffectHandlerRole.Observer));
            var engine = new EffectTreeExecutor(state, registry);
            string root = engine.CreateRoot(CompileLua("Effect.ExecuteMainAction({player=ctx.playerId,executionMode='immediate',allowedActionTypes={'explore'}})"));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);

            var entry = state.EffectRuntime.InteractionRequests.Last(r => r.Status == "open");
            Assert.That(entry.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(engine.TrySubmitInteraction(entry.GetStableInteractionId(), 1, entry.StateRevision,
                NormalizedValue.CreateString("explore"), out string entryReason), Is.True, entryReason);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);

            var exploreChild = state.EffectRuntime.EffectNodes.Single(n => n.ParentEffectId == root && n.EffectTypeId == ExplorationEffectTypeIds.Explore);
            Assert.That(ItemTransferEffectExecutor.Number(exploreChild.NormalizedArguments, "apiVersion"), Is.EqualTo(3));
            Assert.That(ItemTransferEffectExecutor.Value(exploreChild.NormalizedArguments, "consumeMainAction").BooleanValue, Is.False);

            state = ExploreRecover(state, registry, "即时探索共用地图待答"); var q = Selection(state);
            engine = new EffectTreeExecutor(state, registry);
            Assert.That(engine.TrySubmitInteraction(q.GetStableInteractionId(), 1, q.StateRevision,
                NormalizedValue.CreateArray(SelectionAnswer(q, "A-01", "A1", "A2").Select(NormalizedValue.CreateString).ToList()), out string reason), Is.True, reason);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.EqualTo(fault), state.EffectRuntime.LastFaultMessage);
            Assert.That(ExploreRoot(state, root).Status, Is.Not.EqualTo(EffectNodeStatus.Completed));
            Assert.That(RouteTollEscrowService.QueryBalance(state, 1).Reserved, Is.EqualTo(4));
            Assert.That(state.EffectRuntime.RuleEvents.Any(e => e.EventType == "EffectCompleted" && e.SourceEffectId == root), Is.False);
            state = ExploreRecover(state, registry, fault ? "即时探索故障现场" : "即时探索已托管待必要响应");
            if (fault)
            {
                int count = state.EffectRuntime.EffectNodes.Count;
                Assert.That(new EffectTreeExecutor(state, registry).RunUntilQuiescent().Faulted, Is.True);
                Assert.That(state.EffectRuntime.EffectNodes.Count, Is.EqualTo(count));
                Assert.That(ExploreRoot(state, root).Status, Is.Not.EqualTo(EffectNodeStatus.Completed));
            }
            else
            {
                FinishEvents(state, registry);
                var finished = ExploreRoot(state, root);
                Assert.That(finished.Status, Is.EqualTo(EffectNodeStatus.Completed));
                Assert.That(ItemTransferEffectExecutor.Text(finished.NormalizedResult, "outcome"), Is.EqualTo("completed"));
                Assert.That(ItemTransferEffectExecutor.Value(finished.NormalizedResult, "executed").BooleanValue, Is.True);
                Assert.That(RouteTollEscrowService.QueryBalance(state, 1).Reserved, Is.Zero);
                Assert.That(state.EffectRuntime.RuleEvents.Count(e => e.EventType == "EffectCompleted" && e.SourceEffectId == root), Is.EqualTo(1));
                state = ExploreRecover(state, registry, "即时探索完成后不重放");
                Assert.That(new EffectTreeExecutor(state, registry).RunUntilQuiescent().Completed, Is.True);
                Assert.That(state.EffectRuntime.RuleEvents.Count(e => e.EventType == "EffectCompleted" && e.SourceEffectId == root), Is.EqualTo(1));
            }
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).CompletedMainActionsThisTurn, Is.Zero);
            Assert.That(state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == ContentPrimitiveEffectExecutor.RetiredExplorationSelectionTypeId), Is.False);
        }
    }
}
