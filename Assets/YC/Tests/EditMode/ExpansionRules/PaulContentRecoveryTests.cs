using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using YC.Application.Sessions;
using YC.Domain.Effects;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Cards;
using YC.Domain.Exploration;
using YC.Domain.Movement;
using YC.Domain.Travel;
using YC.Domain.Rules;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;
namespace YC.Tests.EditMode.ExpansionRules
{
    public sealed class PaulContentRecoveryTests
    {
        private PaulContentTestFixture f;
        [TearDown] public void End() => f?.Dispose();
        [Test] public void TypeChoicePendingAnswerAndCompletedLeafResumeWithoutSecondPlacement()
        {
            f = new PaulContentTestFixture(); string slot = InfluenceService.GetLocationSlotId(f.Location, 0);
            string root = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slot));
            var pending = f.Request(root, "effect.choice.execute"); string requestId = pending.GetStableInteractionId();
            f.Restore("P09Choice待答"); pending = f.Open.Single(x => x.GetStableInteractionId() == requestId); f.Answer(pending, "gang");
            int count = f.State.Map.Influences.Count; int records = f.State.EffectRuntime.InfluencePlaceMappings.Count;
            f.Restore("P09Choice已答及叶完成"); f.Pump();
            Assert.That(f.State.Map.Influences.Count, Is.EqualTo(count)); Assert.That(f.State.EffectRuntime.InfluencePlaceMappings.Count, Is.EqualTo(records));
            Assert.That(f.Engine.TrySubmitInteraction(requestId, 1, NormalizedValue.CreateString("ordinary"), out _), Is.False);
        }

        [TestCase("P01")][TestCase("P02")]
        public void EarlyPlacementUsesLastGangThenKeepsOriginalWhenSupplyIsEmpty(string face)
        {
            f = new PaulContentTestFixture(); f.Choose(1, face);
            var slots = f.Map.Locations.Where(location => !location.IsRedZone)
                .SelectMany(location => Enumerable.Range(0, location.InfluenceSlotCount)
                    .Select(index => InfluenceService.GetLocationSlotId(location.LocationId, index)))
                .Where(slot => f.State.Map.Influences.All(value => value.SlotId != slot)).Take(5).ToArray();
            Assert.That(slots.Length, Is.EqualTo(5));
            for (int i = 0; i < 3; i++)
            {
                string placed = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slots[i], itemTypeId: "entrepreneur.gang_marker"));
                Assert.That(f.State.EffectRuntime.EffectNodes.Single(node => node.EffectId == placed).Status, Is.EqualTo(EffectNodeStatus.Completed));
            }
            string last = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slots[3]));
            var choice = f.Request(last, "effect.choice.execute");
            Assert.That(choice.CandidateIds, Is.EquivalentTo(new[] { "ordinary", "gang" }));
            f.Answer(choice, "gang");
            Assert.That(f.State.EffectRuntime.EffectNodes.Single(node => node.EffectId == last).Status, Is.EqualTo(EffectNodeStatus.Completed));
            string ordinary = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slots[4]));
            Assert.That(f.State.EffectRuntime.EffectNodes.Single(node => node.EffectId == ordinary).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(f.State.EffectRuntime.InfluencePlaceMappings.Any(mapping => mapping.ActualRootEffectId == ordinary), Is.False);
            var influence = f.State.Map.Influences.Single(value => value.SlotId == slots[4]);
            Assert.That(f.State.ItemZones.Items.Single(item => item.ItemId == influence.InfluenceId).TypeId, Is.EqualTo("core.player_marker"));
            Assert.That(f.Open.Any(request => f.Within(request.OwnerEffectId, ordinary)), Is.False);
            f.Restore("帮派用尽后保留原放置");
        }

        [Test] public void EarlyQueuedPlacementsDoNotOfferAnAlreadyConsumedGangMarker()
        {
            f = new PaulContentTestFixture(); f.Choose(1, "P01");
            var slots = f.Map.Locations.Where(location => !location.IsRedZone)
                .SelectMany(location => Enumerable.Range(0, location.InfluenceSlotCount)
                    .Select(index => InfluenceService.GetLocationSlotId(location.LocationId, index)))
                .Where(slot => f.State.Map.Influences.All(value => value.SlotId != slot)).Take(5).ToArray();
            Assert.That(slots.Length, Is.EqualTo(5));
            for (int i = 0; i < 3; i++) f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slots[i], itemTypeId: "entrepreneur.gang_marker"));
            f.Registry.Register("fixture.paul.queued-placements", context => context.Node.FlowStage == ""
                ? EffectStepResult.Continue("waiting").AddChildren(new[] {
                    InfluenceEffectSpecFactory.PlaceInfluence(1, slots[3]), InfluenceEffectSpecFactory.PlaceInfluence(1, slots[4]) })
                : context.ChildNodes.Any(node => node.Status != EffectNodeStatus.Completed)
                    ? EffectStepResult.NoProgress() : EffectStepResult.Completed());
            string root = f.Run(EffectSpec.Create("fixture.paul.queued-placements", playerId: 1));
            f.Answer(f.Request(root, "effect.choice.execute"), "gang");
            var later = f.Open.LastOrDefault(request => f.Within(request.OwnerEffectId, root) && request.InteractionTypeId == "effect.choice.execute");
            if (later != null)
            {
                Assert.That(later.CandidateIds, Does.Not.Contain("gang"));
                f.Answer(later, "ordinary");
            }
            Assert.That(f.State.EffectRuntime.EffectNodes.Single(node => node.EffectId == root).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(f.State.Map.Influences.Count(value => value.SlotId == slots[3] || value.SlotId == slots[4]), Is.EqualTo(2));
        }

        [Test] public void GangChoiceReopensWithLiveStockWhenItChangesBeforeAnswer()
        {
            f = new PaulContentTestFixture(); f.Choose(1, "P01");
            var slots = f.Map.Locations.Where(location => !location.IsRedZone)
                .SelectMany(location => Enumerable.Range(0, location.InfluenceSlotCount)
                    .Select(index => InfluenceService.GetLocationSlotId(location.LocationId, index)))
                .Where(slot => f.State.Map.Influences.All(value => value.SlotId != slot)).Take(5).ToArray();
            Assert.That(slots.Length, Is.EqualTo(5));
            for (int i = 0; i < 3; i++) f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slots[i], itemTypeId: "entrepreneur.gang_marker"));
            string root = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slots[3]));
            var pending = f.Request(root, "effect.choice.execute");
            string oldId = pending.GetStableInteractionId();
            f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slots[4], itemTypeId: "entrepreneur.gang_marker"));
            // 仅隔离模拟并发请求已发布的最新版本；实际请求版本由正式并发协议发布。
            pending = f.Open.Single(value => value.GetStableInteractionId() == oldId);
            pending.StateRevision = f.State.EffectRuntime.StateRevision;
            Assert.That(f.Engine.TrySubmitInteraction(oldId, 1, pending.StateRevision, NormalizedValue.CreateString("gang"), out string reason), Is.True, reason);
            f.Pump();
            var renewed = f.Request(root, "effect.choice.execute");
            Assert.That(renewed.GetStableInteractionId(), Is.Not.EqualTo(oldId));
            Assert.That(renewed.CandidateIds, Is.EquivalentTo(new[] { "ordinary" }));
            Assert.That(renewed.Presentation.Options.Select(option => option.CandidateId), Is.EquivalentTo(renewed.CandidateIds));
            f.Restore("帮派库存变化后重新选择");
            f.Answer(f.Request(root, "effect.choice.execute"), "ordinary");
            Assert.That(f.State.EffectRuntime.EffectNodes.Single(node => node.EffectId == root).Status, Is.EqualTo(EffectNodeStatus.Completed));
        }
        [TestCase(0)][TestCase(1)] public void StrictShortLeftAndConditionResultRestoreWithoutUpgradingToFault(int count)
        {
            f = new PaulContentTestFixture(); f.Choose(5, "P05"); f.DockCity(f.Location); for (int i = 0; i < count; i++) f.Place(f.Location, i);
            string root = f.Invoke("entrepreneur.face.P05"); var q = f.Request(root); string id = q.GetStableInteractionId();
            f.Restore("P5条件执行待答" + count); f.Answer(f.Open.Single(x => x.GetStableInteractionId() == id), "continue");
            var condition = f.State.EffectRuntime.EffectNodes.Single(n => f.Within(n.EffectId, root) && n.EffectTypeId == "effect.flow.condition");
            Assert.That(Text(condition.NormalizedResult, "outcome"), Is.EqualTo("condition_not_met"));
            string facts = JsonConvert.SerializeObject(new { f.State.Map.Influences, f.State.FindPlayer(1).Resources });
            f.Restore("P5左式足额失败后" + count); f.Pump();
            Assert.That(JsonConvert.SerializeObject(new { f.State.Map.Influences, f.State.FindPlayer(1).Resources }), Is.EqualTo(facts));
        }
        [Test] public void ShareOriginalPointAndBeneficiaryTreePersistAcrossSelectedBranch()
        {
            f = new PaulContentTestFixture(); f.Choose(3, "P03"); string gang = f.Place(f.OtherLocation, 0, type: "entrepreneur.gang_marker"); f.Place(f.OtherLocation, 1, 2);
            U10ShareTestSupport.AddDepartureWait(f);
            string root = U10ShareTestSupport.StartCleanup(f, "P03"); f.Answer(f.Request(root, "action.decline_effect"), "continue");
            var selected = f.Request(root, "effect.influence.remove.target"); string id = selected.GetStableInteractionId(); f.Restore("分享U12真实实例选择待答");
            selected = f.Open.Single(x => x.GetStableInteractionId() == id);
            Assert.That(f.Engine.TrySubmitInteraction(id, 2, selected.StateRevision, NormalizedValue.CreateString(gang), out _), Is.False);
            f.Answer(selected, gang);
            Assert.That(f.State.EffectRuntime.EffectNodes.Any(n => f.Within(n.EffectId, root) && n.EffectTypeId == ResourceEffectTypeIds.Gain), Is.False, "必要离场响应待答时不得发收益。");
            var wait = f.Open.Single(q => q.InteractionTypeId == "qy007.u10.departure.wait"); string waitId = wait.GetStableInteractionId();
            f.Restore("分享真实移除已提交而必要响应待答"); f.Answer(f.Open.Single(q => q.GetStableInteractionId() == waitId), "ack");
            U10ShareTestSupport.AssertOneCondition(f, root);
            Assert.That(f.Engine.TrySubmitInteraction(id, 1, NormalizedValue.CreateString(gang), out _), Is.False);
            var nodes = f.State.EffectRuntime.EffectNodes.Where(n => f.Within(n.EffectId, root) && n.EffectTypeId == "effect.resource.gain").ToList();
            Assert.That(nodes.Count, Is.EqualTo(2)); Assert.That(nodes.Select(n => Value(n.NormalizedArguments, "executingPlayer").ReferenceId).Distinct(), Is.EquivalentTo(new[] { "p1", "p2" }));
            string paid = JsonConvert.SerializeObject(f.State.Players.Select(p => p.Resources).ToList()); f.Restore("分享收益已构造到账"); f.Pump();
            Assert.That(JsonConvert.SerializeObject(f.State.Players.Select(p => p.Resources).ToList()), Is.EqualTo(paid));
        }
        [Test]
        public void ForcedGangPlacementUsesLastMarkerThenCompletesEmptyWithOrdinaryMarkersStillAvailable()
        {
            f = new PaulContentTestFixture();
            f.Choose(3, "P03");
            ExhaustGangMarkers();
            int previousCount = f.State.Map.Influences.Count;
            int ordinary = f.State.FindPlayer(1).InfluenceSupply;
            string empty = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, ""));
            f.Restore("强制帮派标记耗尽"); f.Pump();
            var leaf = InfluencePlaceAttachment.ResultNode(f.State, empty);
            Assert.That(leaf.Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(Text(leaf.NormalizedResult, "reasonCode"), Is.EqualTo("insufficient_supply"));
            Assert.That(f.Open.Any(q => f.Within(q.OwnerEffectId, empty)), Is.False);
            Assert.That(f.State.Map.Influences.Count, Is.EqualTo(previousCount));
            Assert.That(f.State.FindPlayer(1).InfluenceSupply, Is.EqualTo(ordinary));
        }

        private void ExhaustGangMarkers(params string[] reservedRoutes)
        {
            var service = new InfluenceService(new MapQueryService(f.Map));
            var player = ItemSubjectRef.Player(1);
            string supply = FindZone(f.State, "supply", 1).ZoneId;
            int stock = f.State.ItemZones.Items.Count(i => i.TypeId == "entrepreneur.gang_marker" && i.ZoneId == supply);
            Assert.That(stock, Is.Positive);
            int ordinary = f.State.FindPlayer(1).InfluenceSupply;
            Assert.That(ordinary, Is.Positive);
            for (int i = 0; i < stock; i++)
            {
                string slot = service.GetLegalPlacementSlotIds(f.State, player, "entrepreneur.gang_marker")
                    .First(s => s.StartsWith("route:", System.StringComparison.Ordinal) &&
                        !reservedRoutes.Any(id => s.StartsWith("route:" + id + ":", System.StringComparison.Ordinal)));
                string root = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slot));
                var placed = InfluencePlaceAttachment.ResultNode(f.State, root);
                Assert.That(Value(placed.NormalizedResult, "changed").BooleanValue, Is.True);
            }
            Assert.That(f.State.ItemZones.Items.Any(i => i.TypeId == "entrepreneur.gang_marker" && i.ZoneId == supply), Is.False);
        }

        [TestCase("P03", 3, false)]
        [TestCase("P03", 4, true)]
        [TestCase("P04", 4, false)]
        public void PaulExploresThenMovesCityWithExhaustedGangSupply(string face, int round, bool exhaustOrdinary)
        {
            const string origin = "A-01", target = "A-02";
            string moveTarget = face == "P04" ? "B-01" : target;
            f = new PaulContentTestFixture(setupOnly: true);
            var map = new MapQueryService(f.Map);
            var route = map.FindRoute(origin, target);
            FinishEntrance(origin);
            f.Choose(3, face);
            ExhaustGangMarkers(route.RouteId, map.FindRoute(origin, moveTarget).RouteId);
            if (exhaustOrdinary)
            {
                string supply = FindZone(f.State, "supply", 1).ZoneId;
                var markers = f.State.ItemZones.Items.Where(i => i.ZoneId == supply && i.TypeId == "core.player_marker").Select(i => i.ItemId).ToArray();
                string move = f.Run(ItemMovementV4.TransferSpec(1, markers, supply, FindZone(f.State, "retired").ZoneId,
                    required: markers.Length, profile: ItemMovementV4.DirectTransferProfile));
                Assert.That(f.Engine.GetNode(move).Status, Is.EqualTo(EffectNodeStatus.Completed), f.Engine.GetNode(move).FailureReason);
                Assert.That(f.State.FindPlayer(1).InfluenceSupply, Is.Zero);
            }
            var influence = new InfluenceService(map);
            var decks = new EventDeckService();
            var tokens = new ResourceTokenService();
            var travel = new TravelCostService(map);
            EventCardEffectExecutor.Register(f.Registry, map, influence, decks, tokens);
            ExplorationEffectExecutor.Register(f.Registry, map, new ExplorationService(map, influence, decks, tokens), decks, tokens);
            ExplorationActionEffectExecutor.Register(f.Registry, map);
            CityMoveEffectExecutor.Register(f.Registry, map, influence, new CityMovementService(map, influence, travel, decks, tokens), travel, tokens);
            f.State.Round = round;
            f.State.Phase = GamePhase.ActionRound1;
            f.State.ActionRound = f.State.CurrentPlayerId = 1;
            var budget = new MainActionBudgetService();
            budget.ResetForNewActionTurn(f.State, 1);
            budget.GrantAdditionalMainActions(f.State, 1, 1);
            f.Run(ResourceEffectSpecFactory.Gain(1, ResourceType.GoldVoucher, 12, "fixture.travel"));
            int ordinary = f.State.FindPlayer(1).InfluenceSupply;
            f.Run(ResourceEffectSpecFactory.Gain(1, ResourceType.OriginiumShard, travel.GetCityMoveBaseCost().OriginiumShard, "fixture.travel"));
            var view = GameStateViewFactory.Create(f.State, GameStateViewer.Player(1));
            var preview = new RouteResourceSelectionService(map).TryCreateExplorationPreview(f.State, view, 1, out var session, out _, out _);
            Assert.That(preview.IsValid, Is.True, preview.Reason);
            Assert.That(session.SelectableLocationUpperBound, Does.Contain(target));
            var explore = ExplorationActionEffectExecutor.Create(1, target, new[] { route.RouteId }, System.Array.Empty<RouteRecipientChoice>());
            FinishTravel(explore);
            Assert.That(f.State.Map.ResourceTokens.Any(t => t.LocationId == target), Is.True);
            Assert.That(f.State.Map.ResourceTokens.Any(t => t.LocationId == moveTarget), Is.EqualTo(moveTarget == target));
            FinishTravel(CityMoveEffectSpecFactory.Move(1, moveTarget));
            Assert.That(f.State.FindPlayer(1).CityLocationId, Is.EqualTo(moveTarget));
            Assert.That(f.State.Map.ResourceTokens.Any(t => t.LocationId == moveTarget), Is.True);
            Assert.That(f.State.FindPlayer(1).InfluenceSupply, Is.EqualTo(ordinary));
            Assert.That(f.State.FindPlayer(1).CompletedMainActionsThisTurn, Is.EqualTo(2));
        }

        private void FinishEntrance(string origin)
        {
            for (int i = 0; i < 100; i++)
            {
                var request = f.Open.FirstOrDefault(q => !q.IsInternalMainlineInteraction());
                if (request == null) break;
                if (request.InteractionTypeId == PlayerEntranceEffectExecutor.InteractionTypeId)
                {
                    f.Answer(request, request.AnsweringPlayerId == 1 ? origin : "C-01");
                    continue;
                }
                var answer = FifthNumberContentTestFixture.AutomaticAnswer(request);
                Assert.That(f.Engine.TrySubmitInteraction(request.GetStableInteractionId(), request.AnsweringPlayerId,
                    request.StateRevision, answer, out string reason), Is.True, reason);
                f.Pump();
            }
            Assert.That(f.State.HasPendingChoice(), Is.False);
            Assert.That(f.State.FindPlayer(1).CityLocationId, Is.EqualTo(origin));
        }

        private void FinishTravel(EffectSpec spec)
        {
            string root = f.Run(spec);
            for (int i = 0; i < 16; i++)
            {
                var request = f.Open.FirstOrDefault(q => f.Within(q.OwnerEffectId, root));
                if (request == null) break;
                Assert.That(request.InteractionTypeId, Is.Not.EqualTo("effect.influence.place.target"));
                f.Answer(request, request.CandidateIds.First());
            }
            var action = f.Engine.GetNode(root);
            Assert.That(action.Status, Is.EqualTo(EffectNodeStatus.Completed), action.FailureReason);
            if (action.EffectTypeId == CityMoveEffectTypeIds.Move)
                Assert.That(Text(action.NormalizedResult, "postMoveContinuationOutcome"), Is.EqualTo("completed"));
            Assert.That(f.Open.Any(q => f.Within(q.OwnerEffectId, root)), Is.False);
            Assert.That(f.State.EffectRuntime.EffectNodes.Where(n => f.Within(n.EffectId, root) && n.EffectTypeId == InfluenceEffectTypeIds.PlaceInfluence)
                .Any(n => n.Status == EffectNodeStatus.Completed && Text(n.NormalizedArguments, "itemTypeId") == "entrepreneur.gang_marker" &&
                    Text(n.NormalizedResult, "reasonCode") == "insufficient_supply"), Is.True);
            f.Restore("缺帮派标记的行动完成");
        }

        [TestCase("P03")][TestCase("P04")]
        public void SelectedGrantAndCompletedReplacementRestoreWithoutSecondPlacement(string face)
        {
            f = new PaulContentTestFixture(); f.Choose(3, face); f.Restore("R3正式选面收据与grant已提交");
            string slot = InfluenceService.GetLocationSlotId(f.OtherLocation, 0);
            string root = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slot));
            var placed = f.State.Map.Influences.Single(i => i.SlotId == slot);
            Assert.That(f.State.ItemZones.Items.Single(i => i.ItemId == placed.InfluenceId).TypeId, Is.EqualTo("entrepreneur.gang_marker"));
            var mapping = f.State.EffectRuntime.InfluencePlaceMappings.Single(m => m.LogicalOperationId == root);
            Assert.That(mapping.Sources.Single(s => s.AbilityId == "entrepreneur.P09.place").GrantingSourceRefs, Is.Not.Empty);
            int count = f.State.Map.Influences.Count, mappings = f.State.EffectRuntime.InfluencePlaceMappings.Count;
            f.Restore("R3真实帮派替代完成"); f.Pump();
            Assert.That(f.State.Map.Influences.Count, Is.EqualTo(count)); Assert.That(f.State.EffectRuntime.InfluencePlaceMappings.Count, Is.EqualTo(mappings));
        }
        [Test] public void RevokedTargetGrantRestoresPendingOrdinaryChoiceWithoutRegranting()
        {
            f = new PaulContentTestFixture(); f.Choose(1, "P01"); f.Choose(3, "P03");
            var group = f.State.EntrepreneurSetup.Players.Single(p => p.PlayerId == 1).RoundGroups.Single(g => g.RoundNumber == 3);
            string item = group.Candidates.Single(c => c.CandidateId == group.SelectedCandidateId).EntityItemId;
            var targetKeys = f.Registry.QuerySources(f.State, 1).Where(s => s.ItemId == item).Select(s => s.SourceKey).ToList(); Assert.That(targetKeys, Is.Not.Empty);
            var ability = f.State.ItemZones.Items.Single(i => i.ItemId == f.AbilityItem);
            Assert.That(Value(ability.LocalState, "grantingSourceRefs").Items.RemoveAll(v => targetKeys.Contains(v.StringValue)), Is.EqualTo(targetKeys.Count));
            f.Artifacts.WriteLabeledText("R3撤销grant隔离前提", "只从P09授权表撤销P03真实key，P03实际选面仍有效；另一面grant保留。后续进入真实挂接/请求/恢复。");
            string slot = InfluenceService.GetLocationSlotId(f.OtherLocation, 0), root = f.Run(InfluenceEffectSpecFactory.PlaceInfluence(1, slot));
            string id = f.Request(root, "effect.choice.execute").GetStableInteractionId();
            f.Restore("R3撤销后普通帮派Choice待答"); f.Answer(f.Open.Single(q => q.GetStableInteractionId() == id), "ordinary");
            var placed = f.State.Map.Influences.Single(i => i.SlotId == slot);
            Assert.That(f.State.ItemZones.Items.Single(i => i.ItemId == placed.InfluenceId).TypeId, Is.EqualTo("core.player_marker"));
            Assert.That(f.Registry.QuerySources(f.State, 1).Single(s => s.AbilityId == "entrepreneur.P09.place").GrantingSourceRefs.Intersect(targetKeys), Is.Empty);
            int count = f.State.Map.Influences.Count; f.Restore("R3撤销后明确普通叶已完成"); f.Pump(); Assert.That(f.State.Map.Influences.Count, Is.EqualTo(count));
        }
        [Test] public void P09ResponsesToStrictBatchPrecedeP5RewardAndRestoreOnce()
        {
            f = new PaulContentTestFixture(); f.Choose(1, "P01"); f.Choose(5, "P05"); f.DockCity(f.Location);
            string first = f.Place(f.Location, 0, type: "entrepreneur.gang_marker"), second = f.Place(f.Location, 1, type: "entrepreneur.gang_marker");
            f.Place(f.OtherLocation, 0, type: "entrepreneur.gang_marker");
            var point = f.State.Map.ResourceTokens.Single(p => p.LocationId == f.OtherLocation); int before = f.Resource(1, point.ResourceType);
            string root = f.Invoke("entrepreneur.face.P05"); string qid = f.Request(root).GetStableInteractionId();
            f.Restore("R3批次条件执行前"); f.Answer(f.Open.Single(q => q.GetStableInteractionId() == qid), "continue");
            var departures = f.State.EffectRuntime.InfluenceDepartures.Where(d => d.ItemId == first || d.ItemId == second).ToList();
            Assert.That(departures, Has.Count.EqualTo(2)); Assert.That(departures.Select(d => d.BatchId).Distinct().Count(), Is.EqualTo(1));
            var city = f.State.Map.Influences.Where(i => i.LocationId == f.Location).ToList(); Assert.That(city, Has.Count.EqualTo(2));
            Assert.That(city.All(i => f.State.ItemZones.Items.Single(item => item.ItemId == i.InfluenceId).TypeId == "core.player_marker"), Is.True);
            var departureIds = departures.Select(d => d.DepartureId).ToList();
            var events = f.State.EffectRuntime.RuleEvents.Where(e => e.EventType == "InfluenceRemoved" && departureIds.Contains(Text(e.Payload, "departureId"))).ToList();
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(f.State.EffectRuntime.AbilitySourceUses.Count(u => u.AbilityId == "entrepreneur.P09.departure" && events.Any(e => e.EventId == u.TriggerEventId) && u.SourceRef.ItemId == f.AbilityItem && u.Outcome == "completed"), Is.EqualTo(2));
            Assert.That(f.Resource(1, point.ResourceType) - before, Is.EqualTo(point.Amount));
            string facts = JsonConvert.SerializeObject(new { f.State.Map.Influences, f.State.FindPlayer(1).Resources, f.State.EffectRuntime.InfluenceDepartures });
            int uses = f.State.EffectRuntime.AbilitySourceUses.Count; f.Restore("R3两份P09必要补放与P5收益结清"); f.Pump();
            Assert.That(JsonConvert.SerializeObject(new { f.State.Map.Influences, f.State.FindPlayer(1).Resources, f.State.EffectRuntime.InfluenceDepartures }), Is.EqualTo(facts));
            Assert.That(f.State.EffectRuntime.AbilitySourceUses.Count, Is.EqualTo(uses));
        }
        [Test] public void MissingSourceSelectionReceiptIsRejectedByRealHost()
        {
            f = new PaulContentTestFixture(); f.Choose(7, "P07");
            string raw = HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(f.State)); var archive = JObject.Parse(raw); int changed = 0;
            foreach (var item in archive.Descendants().OfType<JObject>().Where(x => (string)x["DefinitionId"] == "entrepreneur.round.P.7" && x["LocalState"] is JObject).ToList())
            {
                var properties = item["LocalState"]["Properties"] as JArray; if (properties == null) continue;
                foreach (var property in properties.OfType<JObject>().Where(x => (string)x["Name"] == "sourceSelectionReceipt").ToList()) { property.Remove(); changed++; }
            }
            Assert.That(changed, Is.GreaterThan(0), "必须真正命中快照或StateAfter原始来源字段");
            f.Artifacts.WriteLabeledText("损坏归档原串", archive.ToString());
            var result = HostRecoveryService.RecoverJson(archive.ToString(), f.Registry); Assert.That(result.Succeeded, Is.False); f.Artifacts.WriteLabeledText("Host拒绝诊断", result.Diagnostic);
        }
    }
}
