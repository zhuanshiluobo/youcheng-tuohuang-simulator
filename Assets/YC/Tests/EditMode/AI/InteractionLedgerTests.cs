using System;
using System.Collections.Generic;
using NUnit.Framework;
using YC.AI.Contracts;
using YC.AI.Ledger;
using YC.AI.Observation;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Tests.EditMode.AI
{
    public sealed class InteractionLedgerTests
    {
        private static TacticalDecisionService CreateTactical()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            // 使用固定参考基线隔离环境曲线与 FormulaTuning 偏移，专注验证关系账本公式本身
            return new TacticalDecisionService(new MapQueryService(map), ValueProfileFactory.CreateFixedReferenceBaseline(), new TacticalScoringOptions
            {
                EnableRelationBonus = true,
                RelationLambda = 5.0,
                RelationHalfScale = 30.0,
                RelationClampLimit = 12.0,
                EnableLocalSpatialEval = false
            });
        }

        private static BotObservation CreateDummyObservation(int seatId = 1, int round = 4, string otherName = "P2")
        {
            var view = new GameStateView
            {
                GameId = "ledger-test-game",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = seatId,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = round,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, Name = "Bot1", Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 2, Name = otherName, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 3, Name = "P3", Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 4, Name = "P4", Resources = new ResourceSet() }
                }
            };
            return BotObservationBuilder.Build(view, seatId);
        }

        private static BotCandidate RemoveCandidate(int targetPlayerId, int extraScore = 0)
        {
            var c = new BotCandidate
            {
                CandidateId = "remove:p" + targetPlayerId,
                Category = "effect.influence.remove.target",
                EffectSummary = new CandidateEffectSummary
                {
                    SelfDelta = new AssetDelta { RemoveInfluenceCount = 1, Score = extraScore },
                    CoverageLevel = ValuationCoverageLevel.Full
                }
            };
            var impact = new DirectPlayerImpact { TargetPlayerId = targetPlayerId };
            impact.TargetDelta.RemoveInfluenceCount = -1;
            c.EffectSummary.DirectPlayerImpacts.Add(impact);
            return c;
        }

        [Test]
        public void MartinPositiveAndNegativeAttackPreferencesMatchDesignFormula()
        {
            var ledger = new InteractionLedger { GameId = "ledger-test-game", ObserverPlayerId = 1 };
            var svc = new InteractionLedgerService();

            // 马丁玩家(P2)带来 +30，P3 造成 -20，P4 无交互 0
            Assert.That(svc.ApplySettledUpdate(ledger, new InteractionValueUpdate
            {
                CounterpartyPlayerId = 2, AffectedPlayerId = 1, ImmediateNetValue = 30.0, Round = 2, SettledUpdateId = "u1"
            }), Is.True);
            Assert.That(svc.ApplySettledUpdate(ledger, new InteractionValueUpdate
            {
                CounterpartyPlayerId = 3, AffectedPlayerId = 1, ImmediateNetValue = -20.0, Round = 3, SettledUpdateId = "u2"
            }), Is.True);

            var tactical = CreateTactical();
            var obs = CreateDummyObservation(seatId: 1, round: 4);

            // 基础均 9.0（当前标定 influence.remove=9.0，无额外对抗权重对比时只看基础 9.0 + 关系项）
            tactical.ValueProfile.Profile.OpponentHarmWeight = 0.0;
            double s2 = tactical.ScoreCandidate(obs, RemoveCandidate(2), null, ledger, null).FinalScore;
            double s3 = tactical.ScoreCandidate(obs, RemoveCandidate(3), null, ledger, null).FinalScore;
            double s4 = tactical.ScoreCandidate(obs, RemoveCandidate(4), null, ledger, null).FinalScore;

            // w = min(1, 9/10) = 0.9; f(30)=0.5 => -5*0.5*0.9=-2.25 => 6.75; f(-20)=-0.4 => +5*0.4*0.9=+1.8 => 10.8; f(0)=0 => 9.0
            Assert.That(s2, Is.EqualTo(6.75).Within(1e-6));
            Assert.That(s3, Is.EqualTo(10.8).Within(1e-6));
            Assert.That(s4, Is.EqualTo(9.0).Within(1e-6));

            // 关系不是免伤协议：高收益（+1分=15）打 P2 仍高于低收益打 P4
            double highS2 = tactical.ScoreCandidate(obs, RemoveCandidate(2, extraScore: 1), null, ledger, null).FinalScore;
            Assert.That(highS2, Is.GreaterThan(s4));
        }

        [Test]
        public void DeduplicationAndRollbackAndPrivacyBoundariesHold()
        {
            var ledger = new InteractionLedger { GameId = "ledger-test-game", ObserverPlayerId = 1 };
            var svc = new InteractionLedgerService();

            var upd = new InteractionValueUpdate
            {
                CounterpartyPlayerId = 2,
                AffectedPlayerId = 1,
                ImmediateNetValue = 15.0,
                Round = 2,
                SettledUpdateId = "settled-100"
            };
            Assert.That(svc.ApplySettledUpdate(ledger, upd), Is.True);
            Assert.That(svc.ApplySettledUpdate(ledger, upd), Is.False, "同一结算位置不可重复记账");
            Assert.That(ledger.GetRelation(2), Is.EqualTo(15.0).Within(1e-6));

            // 互为相反的影响（帮助与攻击抵消）
            Assert.That(svc.ApplySettledUpdate(ledger, new InteractionValueUpdate
            {
                CounterpartyPlayerId = 2, AffectedPlayerId = 1, ImmediateNetValue = -15.0, Round = 3, SettledUpdateId = "settled-101"
            }), Is.True);
            Assert.That(ledger.GetRelation(2), Is.EqualTo(0.0).Within(1e-6));

            // 改昵称不影响按稳定 PlayerId 记账；历史回合切换不重算已有累计值
            var obsRenamed = CreateDummyObservation(seatId: 1, round: 7, otherName: "RenamedMartin");
            var tactical = CreateTactical();
            tactical.ValueProfile.Profile.OpponentHarmWeight = 0.0;
            Assert.That(tactical.ScoreCandidate(obsRenamed, RemoveCandidate(2), null, ledger, null).FinalScore, Is.EqualTo(9.0).Within(1e-6));

            // 多人效果关系总加项受 clamp 上限 L=12 约束
            var multiTarget = new BotCandidate
            {
                CandidateId = "multi",
                EffectSummary = new CandidateEffectSummary { CoverageLevel = ValuationCoverageLevel.Full }
            };
            for (int p = 2; p <= 4; p++)
            {
                svc.ApplySettledUpdate(ledger, new InteractionValueUpdate
                {
                    CounterpartyPlayerId = p, AffectedPlayerId = 1, ImmediateNetValue = -1000.0, Round = 4, SettledUpdateId = "mass-" + p
                });
                var imp = new DirectPlayerImpact { TargetPlayerId = p };
                imp.TargetDelta.PureOriginium = -2;
                multiTarget.EffectSummary.DirectPlayerImpacts.Add(imp);
            }
            double bonus = InteractionLedgerService.ComputeRelationBonus(ledger, 1, multiTarget.DirectPlayerImpacts,
                tactical.ValueProfile, 4, lambda: 10.0, halfScale: 10.0, clampLimit: 12.0);
            Assert.That(bonus, Is.LessThanOrEqualTo(12.0 + 1e-6));
        }
    }
}
