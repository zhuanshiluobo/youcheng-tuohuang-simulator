using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using YC.AI.Adapters;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Ledger;
using YC.AI.Observation;
using YC.AI.Persistence;
using YC.AI.Tactical;
using YC.Application.Sessions;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace YC.Tests.EditMode.AI
{
    public sealed class BotMultiplayerRecoveryAndDifficultyTests
    {
        [Test]
        public void ClientModeCannotDriveBotsAndHostRestoresLedgerWithoutRevaluation()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);

            // Client 模式绝不允许驱动 Bot
            Assert.That(BotMatchController.CanDriveBots(LaunchMode.Client), Is.False);
            Assert.That(BotMatchController.CanDriveBots(LaunchMode.Host), Is.True);
            Assert.That(BotMatchController.CanDriveBots(LaunchMode.Local), Is.True);

            var clientController = new BotMatchController(LaunchMode.Client, mapQuery);
            Assert.Throws<InvalidOperationException>(() =>
                clientController.ConfigureBotSeat(new BotSeatConfiguration { PlayerId = 2 }, mapQuery, "game-net-1"));

            // Host 端配置与恢复测试
            var host = new BotMatchController(LaunchMode.Host, mapQuery);
            host.ConfigureBotSeat(new BotSeatConfiguration
            {
                PlayerId = 2,
                Difficulty = BotDifficultyId.Hard,
                Style = BotRelationStyleId.Vindictive,
                BotRngSeed = 777
            }, mapQuery, "game-net-1");

            var ledgerSvc = new InteractionLedgerService();
            var rt = host.Coordinator.Seats[2];
            Assert.That(ledgerSvc.ApplySettledUpdate(rt.Ledger, new InteractionValueUpdate
            {
                CounterpartyPlayerId = 1,
                AffectedPlayerId = 2,
                ImmediateNetValue = -25.0,
                Round = 3,
                SettledUpdateId = "upd-301"
            }), Is.True);

            string botStateJson = host.ExportBotStateJson("game-net-1");
            Assert.That(botStateJson, Does.Contain("upd-301"));

            // 恢复到新房主实例，不重算历史值也不重复累计相同 SettledUpdateId
            var recoveredHost = new BotMatchController(LaunchMode.Host, mapQuery);
            Assert.That(recoveredHost.RestoreFromBotStateJson(botStateJson, mapQuery), Is.True);
            var recoveredRt = recoveredHost.Coordinator.Seats[2];
            Assert.That(recoveredRt.Ledger.GetRelation(1), Is.EqualTo(-25.0).Within(1e-6));

            Assert.That(ledgerSvc.ApplySettledUpdate(recoveredRt.Ledger, new InteractionValueUpdate
            {
                CounterpartyPlayerId = 1,
                AffectedPlayerId = 2,
                ImmediateNetValue = -25.0,
                Round = 3,
                SettledUpdateId = "upd-301"
            }), Is.False, "读档恢复后相同 SettledUpdateId 绝不能重复累计");
        }

        [Test]
        public void DifficultyAndRelationStyleAreOrthogonalAndDiyFallbackAdvancesSafely()
        {
            var easyNeutral = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Easy, BotRelationStyleId.Neutral);
            var hardNeutral = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Neutral);
            var hardVindictive = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Vindictive);

            Assert.That(easyNeutral.ScoringOptions.RelationLambda, Is.EqualTo(0.0));
            Assert.That(hardNeutral.ScoringOptions.RelationLambda, Is.EqualTo(0.0));
            Assert.That(hardVindictive.ScoringOptions.RelationLambda, Is.GreaterThan(0.0));
            Assert.That(easyNeutral.ScoringOptions.Temperature, Is.GreaterThan(hardNeutral.ScoringOptions.Temperature));

            // 未知 DIY 请求在保持 Uncovered 诊断的同时可安全产生合法候选，不静默崩溃
            var view = new GameStateView
            {
                GameId = "diy-uncovered-test",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 2,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "diy-req-1",
                        Kind = "diy.custom.unknown_choice",
                        AnsweringPlayerId = 1,
                        Status = "open",
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        AllowDecline = true,
                        CandidateIds = new List<string> { "opt_a", "opt_b" }
                    }
                }
            };

            var obs = BotObservationBuilder.Build(view, 1);
            Assert.That(obs.MissingDiagnostics, Does.Contain("unregistered_request:diy.custom.unknown_choice/candidate_id"));

            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var adapter = new BotCandidateAdapter(mapQuery);
            var candidates = adapter.EnumerateCandidates(obs);
            Assert.That(candidates.Count, Is.GreaterThanOrEqualTo(2));
            Assert.That(candidates.All(c => c.CoverageLevel != ValuationCoverageLevel.Full || c.EffectSummary.IsDeclineOrEnd), Is.True);

            var tactical = new TacticalDecisionService(mapQuery);
            var decision = tactical.SelectDecision(obs, candidates, null, null, null, new Random(42));
            Assert.That(decision, Is.Not.Null);
            Assert.That(decision.Breakdown.CoverageGaps, Is.Not.Empty);
        }
    }
}
