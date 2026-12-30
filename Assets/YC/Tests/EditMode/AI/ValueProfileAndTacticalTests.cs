using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using NUnit.Framework;
using YC.AI.Contracts;
using YC.AI.Observation;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Domain.CityStyles;
using YC.Domain.Facilities;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace YC.Tests.EditMode.AI
{
    public sealed class ValueProfileAndTacticalTests
    {
        [Test]
        public void FourExchangesSatisfyIdentityAndEndgameBoundaryValues()
        {
            var defaultSvc = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var lin = new AssetDelta { GoldVoucher = -130, PureOriginium = 10 };
            var trade = new AssetDelta { Iron = -6, GoldVoucher = 24 };
            var johnMom = new AssetDelta { Score = -1, GoldVoucher = 20 };
            var buyIron = new AssetDelta { GoldVoucher = -25, Iron = 6 };

            foreach (var delta in new[] { lin, trade, johnMom, buyIron })
            {
                var ex = defaultSvc.EvaluateDelta(delta, round: 4, isExchange: true);
                var direct = defaultSvc.EvaluateDelta(delta, round: 4, isExchange: false);
                Assert.That(ex.BaseNetValue + ex.ConversionDelta, Is.EqualTo(direct.BaseNetValue).Within(1e-6));
                Assert.That(direct.ConversionDelta, Is.EqualTo(0.0));
            }

            // 终局边界（按 Score=12, PureOriginium=12 锚点：c钱=-1, c分=0, 1矿=0, 6铁=8碎=-0.50, 9土=-5/9）
            var boundarySvc = new ValueProfileService(ValueProfileFactory.CreateEndgameBoundaryProfile());
            Assert.That(boundarySvc.EvaluateDelta(lin, 8, true).TotalValue, Is.EqualTo(120.0).Within(1e-6));
            Assert.That(boundarySvc.EvaluateDelta(trade, 8, true).TotalValue, Is.EqualTo(-12.0).Within(1e-6));
            Assert.That(boundarySvc.EvaluateDelta(johnMom, 8, true).TotalValue, Is.EqualTo(-12.0).Within(1e-6));
            Assert.That(boundarySvc.EvaluateDelta(buyIron, 8, true).TotalValue, Is.EqualTo(12.0).Within(1e-6));
        }

        [Test]
        public void RoundTripSplitMergeAndWholeActionRulesHoldConsistent()
        {
            var svc = new ValueProfileService(ValueProfileFactory.CreateDefault());

            // 原路往返净值为 0
            var forward = new AssetDelta { GoldVoucher = -24, Iron = 6 };
            var backward = new AssetDelta { GoldVoucher = 24, Iron = -6 };
            double net = svc.EvaluateDelta(forward, 3, true).TotalValue + svc.EvaluateDelta(backward, 3, true).TotalValue;
            Assert.That(net, Is.EqualTo(0.0).Within(1e-6));

            // 拆分多步与合并一步一致
            var step1 = new AssetDelta { Iron = 3 };
            var step2 = new AssetDelta { Iron = 3 };
            var merged = new AssetDelta { Iron = 6 };
            double sumSteps = svc.EvaluateDelta(step1, 5, false).TotalValue + svc.EvaluateDelta(step2, 5, false).TotalValue;
            Assert.That(sumSteps, Is.EqualTo(svc.EvaluateDelta(merged, 5, false).TotalValue).Within(1e-6));

            // 替换影响力整体 17，不叠加移除 9 + 放置 10
            var replace = new AssetDelta { ReplaceInfluenceCount = 1, PlaceInfluenceCount = 1, RemoveInfluenceCount = 1 };
            Assert.That(svc.EvaluateDelta(replace, 3, false).TotalValue, Is.EqualTo(17.0).Within(1e-6));

            // 矿转分扣除矿既有估值，不凭空双倍计分
            var oreToScore = new AssetDelta { PureOriginium = -1, Score = 1 };
            var endSvc = new ValueProfileService(ValueProfileFactory.CreateEndgameBoundaryProfile());
            Assert.That(endSvc.EvaluateDelta(oreToScore, 8, true).TotalValue, Is.EqualTo(0.0).Within(1e-6));

            // 组合影响力配对：拔自己1+下1 严格等价于 move(5)（不加跨区重排溢价）；下1+收尾拔自己1 等价于 move(5)+租期(3)
            var removeAndPlace = new AssetDelta { PlaceInfluenceCount = 1, RemoveOwnInfluenceCount = 1 };
            Assert.That(svc.EvaluateDelta(removeAndPlace, 3, false).TotalValue, Is.EqualTo(5.0).Within(1e-6));
            var placeAndDelayedRemove = new AssetDelta { PlaceInfluenceCount = 1, DelayedRemoveOwnInfluenceCount = 1 };
            Assert.That(svc.EvaluateDelta(placeAndDelayedRemove, 3, false).TotalValue, Is.EqualTo(8.0).Within(1e-6));
            var liskarmCombo = new AssetDelta { PlaceInfluenceCount = 2, DelayedRemoveOwnInfluenceCount = 1 };
            Assert.That(svc.EvaluateDelta(liskarmCombo, 3, false).TotalValue, Is.EqualTo(18.0).Within(1e-6));
            var dorothyCombo = new AssetDelta { PlaceInfluenceCount = 3, RemoveOwnInfluenceCount = 2 };
            Assert.That(svc.EvaluateDelta(dorothyCombo, 3, false).TotalValue, Is.EqualTo(20.0).Within(1e-6));
        }

        [Test]
        public void EndgameRoundingStepRewardsCompletingThresholdsOverExcessTail()
        {
            var svc = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var inv5 = new ResourceSet { Iron = 5 };
            var inv6 = new ResourceSet { Iron = 6 };

            double step5To6 = svc.EvaluateEndgameRoundingDelta(inv5, new AssetDelta { Iron = 1 }).TotalValue;
            double step6To7 = svc.EvaluateEndgameRoundingDelta(inv6, new AssetDelta { Iron = 1 }).TotalValue;

            Assert.That(step5To6, Is.GreaterThan(8.0));
            Assert.That(step6To7, Is.LessThan(2.0));
            Assert.That(step5To6, Is.GreaterThan(step6To7 * 5.0));
        }

        [Test]
        public void LocalReadOnlyEvaluatorsDoNotMutateViewAndDetectEmptyConditionRightSide()
        {
            var packRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(packRoot);
            HeadlessMatchSessionFactory.EnsureStaticDatabasesInitialized(pack);

            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var svc = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var view = new GameStateView
            {
                GameId = "readonly-check",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 3,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "A-01", InfluenceSupply = 5, Resources = new ResourceSet { GoldVoucher = 10 } }
                },
                Effects = new List<EffectNodeView>
                {
                    new EffectNodeView
                    {
                        EffectId = "cond-1",
                        EffectTypeId = "effect.flow.condition",
                        PlayerId = 1,
                        NormalizedArguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "GoldVoucher", Value = NormalizedValue.CreateInteger(5) }
                        })
                    }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req-cond",
                        OwnerEffectId = "cond-1",
                        Kind = "effect.condition.confirm",
                        AnsweringPlayerId = 1,
                        Status = "open",
                        AllowDecline = true,
                        AnswerSchema = "boolean_accept",
                        PromptParameters = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "rightEffectType", Value = NormalizedValue.CreateString("effect.influence.remove") }
                        })
                    }
                }
            };

            string snapshotBefore = JsonConvert.SerializeObject(view);
            var obs = BotObservationBuilder.Build(view, 1);

            var condCand = new BotCandidate
            {
                CandidateId = "accept:req-cond",
                RequestId = "req-cond",
                RequestKind = "effect.condition.confirm"
            };
            var pairEval = ConditionPairEvaluator.Evaluate(obs, condCand, svc);
            Assert.That(pairEval.IsConditionEntry, Is.True);
            Assert.That(pairEval.RightSideEmptyOrUnachievable, Is.True);
            Assert.That(pairEval.NetPairedValue, Is.LessThan(0.0));

            var spatial = new SpatialValuationService(mapQuery);
            spatial.EvaluateCandidateSpatialDelta(obs, new BotCandidate { Category = "deploy_influence", TargetId = "location:A-01:0" }, svc);
            var styleEval = new OneStepCityStyleEvaluator();
            styleEval.EvaluatePlacement(view, 1, "building_001", 0);

            Assert.That(JsonConvert.SerializeObject(view), Is.EqualTo(snapshotBefore));
        }

        [Test]
        public void LuaScriptSummaryHashGuardPassesForOfficialAndFailsOnDrift()
        {
            string coreRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var bindings = LuaCardValuationRegistry.BuildBuiltinBindings();
            var issues = LuaCardValuationRegistry.ValidateScriptHashes(bindings, coreRoot);
            Assert.That(issues, Is.Empty, "官方未修改脚本的 SHA-256 绑定必须全部校验通过");

            string tempRoot = Path.Combine(Path.GetTempPath(), "NoMadCity_LuaDrift_" + Guid.NewGuid().ToString("N"));
            try
            {
                string firstRel = bindings[0].ScriptRelativePath.Replace('/', Path.DirectorySeparatorChar);
                string dst = Path.Combine(tempRoot, firstRel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                File.WriteAllText(dst, "-- modified script content\nreturn {}\n");

                var driftIssues = LuaCardValuationRegistry.ValidateScriptHashes(bindings, tempRoot);
                Assert.That(driftIssues, Is.Not.Empty);
                Assert.That(driftIssues[0].Reason, Is.EqualTo("lua_script_hash_mismatch"));
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        [Test]
        public void EnterpriseRoutePlacementPrioritizesActiveTollSavingsAndCollectionOverDeadRoutesAndDuplicates()
        {
            var map = new MapQueryService(StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId));
            var spatial = new SpatialValuationService(map);
            var factory = ValueProfileFactory.CreateDefault();
            var campVp = new ValueProfileService(ValueProfileFactory.ComposeEffectiveProfile(
                factory, "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: true));

            var view = new GameStateView
            {
                GameId = "editmode-route-spatial",
                StateRevision = 1,
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 1,
                MaxRounds = 8,
                Phase = GamePhase.ActionRound2,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "G-01", InfluenceSupply = 23, Resources = new ResourceSet { GoldVoucher = 10 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "A-01", InfluenceSupply = 24, Resources = new ResourceSet { GoldVoucher = 4 } },
                    new PlayerStateView { PlayerId = 3, CityLocationId = "A-03", InfluenceSupply = 24, Resources = new ResourceSet { GoldVoucher = 18 } },
                    new PlayerStateView { PlayerId = 4, CityLocationId = "B-03", InfluenceSupply = 24, Resources = new ResourceSet { GoldVoucher = 10 } }
                },
                Map = new PublicMapStateView
                {
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "b_b01", PlayerId = 1, LocationId = "B-01", SlotId = "location:B-01:0" },
                        new InfluencePlacementView { InfluenceId = "y_a02", PlayerId = 3, LocationId = "A-02", SlotId = "location:A-02:0" },
                        new InfluencePlacementView { InfluenceId = "g_b02", PlayerId = 4, LocationId = "B-02", SlotId = "location:B-02:0" }
                    },
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = "G-01", ResourceType = ResourceType.Iron, Amount = 1 },
                        new ResourceTokenView { LocationId = "B-01", ResourceType = ResourceType.OriginiumShard, Amount = 1 },
                        new ResourceTokenView { LocationId = "A-01", ResourceType = ResourceType.OriginiumShard, Amount = 1 },
                        new ResourceTokenView { LocationId = "A-02", ResourceType = ResourceType.Originium, Amount = 1 },
                        new ResourceTokenView { LocationId = "A-03", ResourceType = ResourceType.Iron, Amount = 1 },
                        new ResourceTokenView { LocationId = "B-02", ResourceType = ResourceType.Originium, Amount = 1 },
                        new ResourceTokenView { LocationId = "B-03", ResourceType = ResourceType.OriginiumShard, Amount = 1 }
                    }
                }
            };

            var obs1 = BotObservationBuilder.Build(view, 1);
            double r2 = spatial.EvaluateCandidateSpatialDelta(obs1, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = "route:R2:0" }, campVp);
            double r1 = spatial.EvaluateCandidateSpatialDelta(obs1, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = "route:R1:0" }, campVp);
            double e1 = spatial.EvaluateCandidateSpatialDelta(obs1, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = "route:E1:0" }, campVp);
            Assert.That(r2, Is.GreaterThan(r1 + 3.0));
            Assert.That(r2, Is.GreaterThan(e1 + 5.0));

            view.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "b_r2", PlayerId = 1, RouteId = "R2", SlotId = "route:R2:0" });
            view.StateRevision++;
            var obs2 = BotObservationBuilder.Build(view, 1);
            double c2 = spatial.EvaluateCandidateSpatialDelta(obs2, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = "route:C2:0" }, campVp);
            double e1Second = spatial.EvaluateCandidateSpatialDelta(obs2, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = "route:E1:0" }, campVp);
            double r2Dup = spatial.EvaluateCandidateSpatialDelta(obs2, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = "route:R2:1" }, campVp);
            Assert.That(c2, Is.GreaterThan(e1Second + 3.0));
            Assert.That(r2Dup, Is.LessThan(c2 - 5.0));
        }
    }
}
