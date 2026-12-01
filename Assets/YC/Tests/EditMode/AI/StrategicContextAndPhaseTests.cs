using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using NUnit.Framework;
using YC.AI.Contracts;
using YC.AI.Observation;
using YC.AI.Strategic;
using YC.AI.Valuation;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace YC.Tests.EditMode.AI
{
    public sealed class StrategicContextAndPhaseTests
    {
        [Test]
        public void T0DoesNotLeakHiddenOpponentEnterpriseCandidates()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var svc = new StrategicContextService(mapQuery, new ValueProfileService());

            GameStateView MakeView(string ownEntDef) => new GameStateView
            {
                GameId = "t0-privacy",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 0,
                Phase = GamePhase.Entrance,
                StateRevision = 10,
                LaunchPlayerOrder = new List<int> { 1, 2, 3, 4 },
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1 },
                    new PlayerStateView { PlayerId = 2 },
                    new PlayerStateView { PlayerId = 3 },
                    new PlayerStateView { PlayerId = 4 }
                },
                Entrepreneurs = new EntrepreneurStateView
                {
                    Enabled = true,
                    Stage = "choosing",
                    OwnEnterpriseCandidates = new List<EnterpriseCandidateCardView>
                    {
                        new EnterpriseCandidateCardView { ItemId = "ent-a", DefinitionId = ownEntDef }
                    }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req-ent",
                        Kind = EntrepreneurFlow.ChooseInteraction,
                        AnsweringPlayerId = 1,
                        Status = "open",
                        CandidateIds = new List<string> { "entrepreneur.ability.M13", "entrepreneur.ability.T09" }
                    }
                }
            };

            var obs1 = BotObservationBuilder.Build(MakeView("enterprise.rhine_lab"), 1);
            var obs2 = BotObservationBuilder.Build(MakeView("enterprise.rhine_lab"), 1);

            var ctx1 = svc.UpdateIfNeeded(new StrategicContext { SeatPlayerId = 1 }, obs1);
            var ctx2 = svc.UpdateIfNeeded(new StrategicContext { SeatPlayerId = 1 }, obs2);

            Assert.That(ctx1.EnterpriseComboScores, Is.Not.Empty);
            Assert.That(JsonConvert.SerializeObject(ctx1.EnterpriseComboScores), Is.EqualTo(JsonConvert.SerializeObject(ctx2.EnterpriseComboScores)));
            Assert.That(ctx1.LastTriggerNode, Is.EqualTo(StrategicTriggerNode.T0_BeforeEntrepreneur));
        }

        [Test]
        public void T5InvalidationSwitchesStyleAndT6ClearsMidgamePreferences()
        {
            var pack = ExternalContentPack.Load(HeadlessMatchSessionFactory.ResolveDefaultContentRoot());
            HeadlessMatchSessionFactory.EnsureStaticDatabasesInitialized(pack);

            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var svc = new StrategicContextService(new MapQueryService(map), new ValueProfileService());

            var view = new GameStateView
            {
                GameId = "t5-t6-test",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 2,
                Phase = GamePhase.Entrance,
                StateRevision = 20,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, CityLocationId = "A-01" } },
                Decks = new PublicDeckStateView
                {
                    PublicCityStyleSupplyIds = new List<string> { "city_style_military_industrial_area", "city_style_source_stone_industrial_hub" }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView { InteractionId = "loc-1", Kind = "entrance.location", AnsweringPlayerId = 1, Status = "open", CandidateIds = new List<string> { "A-01" } }
                }
            };

            var ctx = svc.UpdateIfNeeded(new StrategicContext { SeatPlayerId = 1 }, BotObservationBuilder.Build(view, 1));
            Assert.That(ctx.PrimaryStyleDirection, Is.Not.Null);
            string firstPrimary = ctx.PrimaryStyleDirection.CityStyleId;

            // T5: 主样式被他人宣告后从供应区消失，应自动切换
            view.Interactions.Clear();
            view.StateRevision = 25;
            view.Phase = GamePhase.ActionRound1;
            view.Decks.PublicCityStyleSupplyIds.Remove(firstPrimary);
            ctx = svc.UpdateIfNeeded(ctx, BotObservationBuilder.Build(view, 1));
            Assert.That(ctx.LastTriggerNode, Is.EqualTo(StrategicTriggerNode.T5_ConditionInvalidated));
            Assert.That(ctx.PrimaryStyleDirection.CityStyleId, Is.Not.EqualTo(firstPrimary));

            // T6: 进入第 7 回合终局转换，撤销经营保留偏好
            ctx.RolePreferences["operator.elysium"] = 5.0;
            ctx.ValueAdjustments.Add(new StrategicValueAdjustment { SourceId = "midgame", TargetKey = "build_facility", Delta = 4.0, ValidUntilRound = 6 });
            view.Round = 7;
            view.StateRevision = 90;
            ctx = svc.UpdateIfNeeded(ctx, BotObservationBuilder.Build(view, 1));
            Assert.That(ctx.LastTriggerNode, Is.EqualTo(StrategicTriggerNode.T6_EndgameTransition));
            Assert.That(ctx.EndgameModeActive, Is.True);
            Assert.That(ctx.RolePreferences, Is.Empty);
            Assert.That(ctx.ValueAdjustments, Is.Empty);

            // 同 StateRevision 且无脏标记时不重评
            int beforeCount = ctx.InvalidationConditions.Count;
            svc.UpdateIfNeeded(ctx, BotObservationBuilder.Build(view, 1));
            Assert.That(ctx.InvalidationConditions.Count, Is.EqualTo(beforeCount));
        }
    }
}
