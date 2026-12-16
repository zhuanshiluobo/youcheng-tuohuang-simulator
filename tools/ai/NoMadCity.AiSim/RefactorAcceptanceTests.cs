using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using YC.AI.Adapters;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Diagnostics;
using YC.AI.Ledger;
using YC.AI.Observation;
using YC.AI.Persistence;
using YC.AI.Strategic;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Gameplay;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.Scoring;
using YC.Domain.State;
using YC.Domain.Travel;
using YC.Infrastructure.Lua;

namespace NoMadCity.AiSim
{
    /// <summary>
    /// 《人机第二层与第三层重构方案》第七节验收矩阵（T01～T14）与第八节边界自动检查。
    /// </summary>
    internal static class RefactorAcceptanceTests
    {
        public static int Run(Dictionary<string, string> opts)
        {
            var results = new List<object>();
            int passed = 0;
            int failed = 0;

            void RunCase(string id, Action body)
            {
                try
                {
                    body();
                    passed++;
                    results.Add(new { Id = id, Passed = true, Error = string.Empty });
                }
                catch (Exception ex)
                {
                    failed++;
                    results.Add(new { Id = id, Passed = false, Error = ex.Message });
                }
            }

            RunCase("T01_action_budget_triad_and_narrowest_batch", TestT01ActionBudgetTriad);
            RunCase("T02_terminal_liquidation_large_inv_spend_tie_and_cleanup_outlet", TestT02TerminalLiquidation);
            RunCase("T03_per_target_public_pricing_and_multi_impact_merge", TestT03PerTargetPricing);
            RunCase("T04_role_preference_pure_rebuild_and_zone_invalidation", TestT04RolePreferencePureRebuild);
            RunCase("T05_unified_config_resolver_manifest_and_single_relation_scale", TestT05ConfigResolverAndManifest);
            RunCase("T06_collection_zero_bridge_shared_toll_and_recipient_keys", TestT06CollectionRouteBundles);
            RunCase("T07_operation_intent_receipts_cancel_and_condition_pair", TestT07OperationIntentAndCondition);
            RunCase("T08_resource_constraint_solver_fixed_plus_flexible_and_contention", TestT08ResourceConstraintSolver);
            RunCase("T09_split_merge_roundtrip_nonlinear_random_and_invoke_omit", TestT09SplitMergeRandomAndInvokeOmit);
            RunCase("T10_style_exclusivity_single_source_goal_and_unreachable_cell", TestT10StyleExclusivityAndSingleGoal);
            RunCase("T11_terminal_zero_future_harvest_and_scoring_parity", TestT11TerminalZeroFutureHarvest);
            RunCase("T12_cache_isolation_no_cross_version_fallback_and_persistence", TestT12CacheIsolationAndPersistence);
            RunCase("T13_order_invariance_frozen_breakdown_and_cross_root_isolation", TestT13OrderInvarianceAndFrozenBreakdown);
            RunCase("T14_diy_primitive_composition_and_unified_phase_scoring", TestT14DiyPrimitivesAndUnifiedPhases);

            var payload = new
            {
                Suite = "L2_L3_Refactor_Acceptance_T01_T14",
                Total = passed + failed,
                Passed = passed,
                Failed = failed,
                Cases = results
            };
            Console.WriteLine(JsonConvert.SerializeObject(payload, Formatting.Indented));
            return failed == 0 ? 0 : 2;
        }

        private static void Assert(bool cond, string msg)
        {
            if (!cond) throw new InvalidOperationException(msg);
        }

        private static HeadlessMatchSession CreateStandardSession(int seed = 20261216)
        {
            return HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = Path.GetFullPath("Assets/StreamingAssets/Content/core"),
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                PlayerCount = 4,
                GameId = "refactor-t-suite-" + seed,
                ExplicitSeed = seed
            });
        }

        private static void TestT01ActionBudgetTriad()
        {
            var p = new PlayerStateView
            {
                PlayerId = 1,
                ActedMainActionThisTurn = false,
                RemainingMainActionsThisTurn = 2,
                MainActionBudgetBatches = new List<MainActionBudgetBatch>
                {
                    new MainActionBudgetBatch { Remaining = 1, AllowedActionTypes = new List<string> { MainActionBudgetService.Build } },
                    new MainActionBudgetBatch { Remaining = 1, AllowedActionTypes = new List<string>() }
                },
                DeclaredCityStyles = new List<CityStyleDeclarationView>
                {
                    new CityStyleDeclarationView { CityStyleId = "city_style_core_commercial_area", MarkerArea = "uses", RemainingSpecialActionUses = 2 }
                }
            };

            var ar1 = SeatActionBudgetFacts.FromPlayerView(p, GamePhase.ActionRound1, 8, 8, 1);
            Assert(ar1.CurrentTotalAvailable == 2, $"AR1 current expected 2, got {ar1.CurrentTotalAvailable}");
            Assert(ar1.FutureRegularOpportunitiesThisRound == 1, $"AR1 future expected 1, got {ar1.FutureRegularOpportunitiesThisRound}");
            Assert(ar1.TotalRemainingMainActionsThisRound == 3, $"AR1 total expected 3, got {ar1.TotalRemainingMainActionsThisRound}");

            // 最窄批次优先消费：build 必须先消耗限定 build 的批次 0
            Assert(ar1.TryPreviewConsumeNarrowestBatch(MainActionBudgetService.Build, out var afterBuild, out int idxBuild), "build should consume batch");
            Assert(idxBuild == 0, $"build expected narrowest batch index 0, got {idxBuild}");
            Assert(afterBuild.CanSpendMainAction(MainActionBudgetService.MoveCity), "remaining unrestricted batch should allow move_city");

            // 若先消耗 move_city，则只能消耗批次 1，剩余仅限 build 的批次不可用于 move_city/special
            Assert(ar1.TryPreviewConsumeNarrowestBatch(MainActionBudgetService.MoveCity, out var afterMove, out int idxMove), "move should consume unrestricted batch");
            Assert(idxMove == 1, $"move expected unrestricted batch index 1, got {idxMove}");
            Assert(afterMove.CanSpendMainAction(MainActionBudgetService.Build), "remaining build-only batch should allow build");
            Assert(!afterMove.CanSpendMainAction(MainActionBudgetService.MoveCity), "build-only batch must reject move_city");
            Assert(!afterMove.CanSpendMainAction(MainActionBudgetService.Special), "build-only batch must reject special");

            // 采集与收尾常规机会均为 0，可用收尾独立保留在 NonRegularOpportunities
            var fakeView = new GameStateView
            {
                ViewerPlayerId = 1,
                CharacterSettlementOptions = new List<CharacterSettlementOption>
                {
                    new CharacterSettlementOption { OptionId = "cln-1", OwnerEffectId = "eff-cln", AnsweringPlayerId = 1, VisibleToViewer = true, IsEnabled = true }
                }
            };
            var rc = SeatActionBudgetFacts.FromPlayerView(p, GamePhase.ResourceCollection, 8, 8, 0, fakeView);
            Assert(rc.TotalRemainingMainActionsThisRound == 0, $"ResourceCollection total expected 0, got {rc.TotalRemainingMainActionsThisRound}");
            Assert(rc.HasAnyCleanupOrQuickOpportunity, "Cleanup opportunity should remain tracked in NonRegularOpportunities");

            var rs = SeatActionBudgetFacts.FromPlayerView(p, GamePhase.RoundStart, 8, 8, 0);
            Assert(rs.FutureRegularOpportunitiesThisRound == 2 && rs.TotalRemainingMainActionsThisRound == 2,
                $"RoundStart expected 2 regular opportunities, got {rs.TotalRemainingMainActionsThisRound}");
        }

        private static void TestT02TerminalLiquidation()
        {
            var session = CreateStandardSession(202602);
            var policy = (TacticalDecisionService)Program.CreatePolicy("hard", session.MapQuery);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Interactions.Clear();
            view.Round = 8;
            view.MaxRounds = 8;
            view.Phase = GamePhase.ResourceCollection;
            var self = view.Players.Single(p => p.PlayerId == 1);
            self.ActedMainActionThisTurn = true;
            self.RemainingMainActionsThisTurn = 0;
            self.MainActionBudgetBatches = null;

            // 1. 大库存零头不得反超整分：已有 5 铁 0 碎 0 岩，拿 1 铁(+1分) 必须严格大于 拿 7 碎 + 8 岩(0分)
            self.Resources = new ResourceSet { Iron = 5, OriginiumShard = 0, Originium = 0, GoldVoucher = 0 };
            var obs = BotObservationBuilder.Build(view, 1);
            var ctx = new StrategicContext { SeatPlayerId = 1, EndgameModeActive = true, DynamicBoardEngines = new DynamicBoardEnginePlan() };
            var c1Iron = new BotCandidate { CandidateId = "c_1iron", EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { Iron = 1 } } };
            var cTailFlood = new BotCandidate { CandidateId = "c_tails", EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { OriginiumShard = 7, Originium = 8 } } };
            double v1 = policy.ScoreCandidate(obs, c1Iron, ctx, null, null).FinalScore;
            double vTails = policy.ScoreCandidate(obs, cTailFlood, ctx, null, null).FinalScore;
            Assert(Math.Abs(v1 - 12.0) < 1e-6 && Math.Abs(vTails) < 1e-6 && v1 > vTails,
                $"Large-inv tail must not beat VP: 1iron={v1}, 7shard+8orig={vTails}");

            // 2. 支出比较：已有 6 铁 1 碎，付 1 铁(-1分) 严格劣于 付 1 碎(0分)
            self.Resources = new ResourceSet { Iron = 6, OriginiumShard = 1 };
            var obsSpend = BotObservationBuilder.Build(view, 1);
            double payIron = policy.ScoreCandidate(obsSpend, new BotCandidate { EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { Iron = -1 } } }, ctx, null, null).FinalScore;
            double payShard = policy.ScoreCandidate(obsSpend, new BotCandidate { EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { OriginiumShard = -1 } } }, ctx, null, null).FinalScore;
            Assert(payIron < -11.9 && Math.Abs(payShard) < 1e-6, $"Spend mismatch: payIron={payIron}, payShard={payShard}");

            // 3. 同分与金券平局：100 金券绝不反超 1 胜利分，但同分时金券更多者微弱领先
            self.Resources = new ResourceSet { Iron = 5, GoldVoucher = 0 };
            var obsTie = BotObservationBuilder.Build(view, 1);
            double v100Gold = policy.ScoreCandidate(obsTie, new BotCandidate { EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { GoldVoucher = 100 } } }, ctx, null, null).FinalScore;
            double v1IronPlus1Gold = policy.ScoreCandidate(obsTie, new BotCandidate { EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { Iron = 1, GoldVoucher = 1 } } }, ctx, null, null).FinalScore;
            Assert(v100Gold < v1, $"100 gold ({v100Gold}) must not beat 1 VP ({v1})");
            Assert(v1IronPlus1Gold > v1, $"Same VP + 1 gold ({v1IronPlus1Gold}) should break tie over {v1}");

            // 4. 有可用收尾出口（付 6 铁得 2 分）：已有 5 铁时，拿 1 铁开启收尾得 2 分 (24.0) 胜过仅得 1 分 (12.0)
            var ctxWithOutlet = new StrategicContext
            {
                SeatPlayerId = 1,
                EndgameModeActive = true,
                DynamicBoardEngines = new DynamicBoardEnginePlan
                {
                    StructuredOutlets = new List<StructuredOutletSpec>
                    {
                        new StructuredOutletSpec
                        {
                            SourceId = "test.cleanup.6iron_2vp",
                            FixedCost = new AssetDelta { Iron = 6 },
                            MaxUses = 1,
                            OutputDelta = new AssetDelta { Score = 2 },
                            DeliverableGrossValue = 24.0,
                            IsCleanupOrQuick = true
                        }
                    }
                }
            };
            double vWithOutlet = policy.ScoreCandidate(obsTie, c1Iron, ctxWithOutlet, null, null).FinalScore;
            Assert(Math.Abs(vWithOutlet - 24.0) < 1e-5, $"Cleanup 6iron->2VP outlet expected 24.0, got {vWithOutlet}");
        }

        private static void TestT03PerTargetPricing()
        {
            var session = CreateStandardSession(202603);
            var policy = (TacticalDecisionService)Program.CreatePolicy("hard", session.MapQuery);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Interactions.Clear();
            view.Round = 8;
            view.MaxRounds = 8;
            view.Phase = GamePhase.Cleanup;
            var p1 = view.Players.Single(p => p.PlayerId == 1);
            var p2 = view.Players.Single(p => p.PlayerId == 2);
            p1.ActedMainActionThisTurn = true;
            p1.RemainingMainActionsThisTurn = 0;
            p2.ActedMainActionThisTurn = true;
            p2.RemainingMainActionsThisTurn = 0;
            var ctx = new StrategicContext { SeatPlayerId = 1, EndgameModeActive = true, DynamicBoardEngines = new DynamicBoardEnginePlan() };

            // 同分支给 P2 两次各 +1 铁（合计 +2 铁）：当 P2 已有 4 铁时合并后正好跨 6 铁分线！
            var twoHits = new BotCandidate();
            twoHits.DirectPlayerImpacts.Add(new DirectPlayerImpact { TargetPlayerId = 2, TargetDelta = new AssetDelta { Iron = 1 } });
            twoHits.DirectPlayerImpacts.Add(new DirectPlayerImpact { TargetPlayerId = 2, TargetDelta = new AssetDelta { Iron = 1 } });

            p1.Resources = new ResourceSet { Iron = 0 };
            p2.Resources = new ResourceSet { Iron = 4 };
            double sSelf0Opp4 = policy.ScoreCandidate(BotObservationBuilder.Build(view, 1), twoHits, ctx, null, null).FinalScore;

            p1.Resources = new ResourceSet { Iron = 5 };
            p2.Resources = new ResourceSet { Iron = 4 };
            double sSelf5Opp4 = policy.ScoreCandidate(BotObservationBuilder.Build(view, 1), twoHits, ctx, null, null).FinalScore;

            p2.Resources = new ResourceSet { Iron = 0 };
            double sSelf5Opp0 = policy.ScoreCandidate(BotObservationBuilder.Build(view, 1), twoHits, ctx, null, null).FinalScore;

            Assert(Math.Abs(sSelf0Opp4 - sSelf5Opp4) < 1e-6, $"Target valuation must not vary with self inv: {sSelf0Opp4} vs {sSelf5Opp4}");
            Assert(sSelf0Opp4 < sSelf5Opp0 - 1.0, $"Merged +2 iron crossing P2's 6-iron VP line ({sSelf0Opp4}) must hurt more than 0->2 ({sSelf5Opp0})");
        }

        private static void TestT04RolePreferencePureRebuild()
        {
            var session = CreateStandardSession(202604);
            var policy = (TacticalDecisionService)Program.CreatePolicy("hard", session.MapQuery);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Interactions.Clear();
            view.Round = 3;
            view.Phase = GamePhase.ActionRound1;
            var self = view.Players.Single(p => p.PlayerId == 1);
            self.CityLocationId = "A-01";
            var handZone = view.ItemZones.Zones.First(z => z.Zone.OwnerPlayerId == 1 && z.Zone.TemplateId == "core.zone.character_hand").Zone;
            var persistentZone = view.ItemZones.Zones.First(z => z.Zone.OwnerPlayerId == 1 && z.Zone.TemplateId == "core.zone.character_persistent").Zone;
            var dorothy = new ItemInstanceState { ItemId = "t04-dorothy", DefinitionId = "operator.dorothy", TypeId = "core.operator_card", ZoneId = handZone.ZoneId };
            view.ItemZones.Items.Add(dorothy);

            var stratSvc = new StrategicContextService(session.MapQuery, policy.ValueProfile,
                session.ActiveCatalog.TextCatalog, session.EffectRegistry, session.ActiveCatalog.ContentDefinitions);
            var ctx = new StrategicContext { SeatPlayerId = 1, Dirty = true, RouteStance = StrategicRouteStance.RedZone };

            // 1. 供应 1->0->1->0->1 往复变化，偏好完全稳定
            var prefs = new List<double>();
            foreach (int sup in new[] { 1, 0, 1, 0, 1 })
            {
                self.InfluenceSupply = sup;
                view.StateRevision++;
                var obs = BotObservationBuilder.Build(view, 1);
                ctx = stratSvc.UpdateIfNeeded(ctx, obs, policy.ResolveProfileForObservation(obs, ctx));
                ctx.RolePreferences.TryGetValue("operator.dorothy", out double pref);
                prefs.Add(pref);
            }
            Assert(Math.Abs(prefs[0] - prefs[2]) < 1e-6 && Math.Abs(prefs[0] - prefs[4]) < 1e-6,
                $"RolePreferences drifted: {string.Join(",", prefs)}");

            // 2. 冷启动全量重建与增量更新逐项一致
            var obsNow = BotObservationBuilder.Build(view, 1);
            var rebuilt = stratSvc.RebuildFromFacts(obsNow, policy.ResolveProfileForObservation(obsNow, null));
            rebuilt.RolePreferences.TryGetValue("operator.dorothy", out double rebuiltPref);
            Assert(Math.Abs(rebuiltPref - prefs[4]) < 1e-6, $"RebuildFromFacts ({rebuiltPref}) != incremental ({prefs[4]})");

            // 3. 移入持续区再离开持续区：离开后引擎标志必须彻底失效
            dorothy.ZoneId = persistentZone.ZoneId;
            view.StateRevision++;
            var obsInPers = BotObservationBuilder.Build(view, 1);
            var ctxInPers = stratSvc.RebuildFromFacts(obsInPers, policy.ResolveProfileForObservation(obsInPers, null));
            Assert(ctxInPers.ComboSynergy.HasActiveRemoveOwnEngine, "Dorothy in persistent zone must activate remove-own engine");

            dorothy.ZoneId = handZone.ZoneId;
            view.StateRevision++;
            var obsLeftPers = BotObservationBuilder.Build(view, 1);
            var ctxLeftPers = stratSvc.RebuildFromFacts(obsLeftPers, policy.ResolveProfileForObservation(obsLeftPers, null));
            Assert(!ctxLeftPers.ComboSynergy.HasActiveRemoveOwnEngine, "Dorothy leaving persistent zone must invalidate active remove-own engine");
        }

        private static void TestT05ConfigResolverAndManifest()
        {
            var factory = ValueProfileFactory.CreateDefault();
            var manifest = BotConfigResolver.ExportParameterManifest(factory);
            Assert(manifest.Parameters.Count >= 5, "Manifest should export parameter definitions");

            // 校验 infected 工厂值 0.0268 与 -4.9659 在搜索域内无截断
            var inf = factory.EnvironmentProfiles["infected"];
            var ar1Spec = manifest.Parameters.Single(p => p.Key == "ar1_hold_scale");
            var cpSpec = manifest.Parameters.Single(p => p.Key == "cp_approach");
            Assert(inf.Ar1CharacterHoldThresholdScale >= ar1Spec.SearchMin && inf.Ar1CharacterHoldThresholdScale <= ar1Spec.SearchMax,
                $"ar1_hold_scale {inf.Ar1CharacterHoldThresholdScale} outside [{ar1Spec.SearchMin},{ar1Spec.SearchMax}]");
            Assert(inf.CampOverlay.RedZoneApproachPotential >= cpSpec.SearchMin && inf.CampOverlay.RedZoneApproachPotential <= cpSpec.SearchMax,
                $"cp_approach {inf.CampOverlay.RedZoneApproachPotential} outside [{cpSpec.SearchMin},{cpSpec.SearchMax}]");

            // 校验关系风格倍率严格只应用一次（Balanced = 1.0, Neutral = 0.0, Vindictive = 2.0）
            var bal = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto);
            var neu = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Neutral, BotRouteStrategyId.Auto);
            var vin = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Vindictive, BotRouteStrategyId.Auto);
            double modelL = inf.FormulaTuning.RelationLambda;
            var testProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "infected", "", false, false);
            Assert(Math.Abs(BotConfigResolver.ResolveEffectiveRelationLambda(testProf, bal.ScoringOptions) - modelL) < 1e-6, "Balanced must be 1.0x");
            Assert(Math.Abs(BotConfigResolver.ResolveEffectiveRelationLambda(testProf, neu.ScoringOptions)) < 1e-6, "Neutral must be 0.0x");
            Assert(Math.Abs(BotConfigResolver.ResolveEffectiveRelationLambda(testProf, vin.ScoringOptions) - 2.0 * modelL) < 1e-6, "Vindictive must be 2.0x");

            // 校验旧包重复写 ScoringOptions.RelationLambda == FormulaTuning.RelationLambda 时自动纠偏不二次缩放
            string legacyJson = JsonConvert.SerializeObject(new
            {
                StyleId = "balanced",
                ValueProfile = new { FormulaTuning = new { RelationLambda = 3.3568 } },
                ScoringOptions = new { EnableRelationBonus = true, RelationLambda = 3.3568 }
            });
            var loaded = BotConfigResolver.LoadBundleFromJson(legacyJson);
            double resolvedLegacy = BotConfigResolver.ResolveEffectiveRelationLambda(loaded.ValueProfile, loaded.ScoringOptions);
            Assert(Math.Abs(resolvedLegacy - 3.3568) < 1e-4, $"Legacy duplicate RelationLambda should resolve to 3.3568, got {resolvedLegacy}");
        }

        private static void TestT06CollectionRouteBundles()
        {
            // 构造最小两跳桥接采集场景：起点城市在可停泊点，邻接有 1 岩低价值点（0分）和经空桥 2 跳到达 1 铁跨整分线矿点（+1分）
            var mapDef = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var map = new MapQueryService(mapDef);
            var startLoc = map.Map.Locations.First(l => l.CanDockCity && !l.IsRedZone);
            var adjLocs = map.GetAdjacentLocations(startLoc.LocationId).Where(l => !l.IsRedZone).ToList();
            Assert(adjLocs.Count >= 2, "Need at least 2 adjacent non-red locations for bridge test");
            var decoyLoc = adjLocs[0];
            var bridgeLoc = adjLocs[1];
            var decoyAdjIds = new HashSet<string>(map.GetAdjacentLocations(decoyLoc.LocationId).Select(l => l.LocationId), StringComparer.Ordinal);
            var adjIdSet = new HashSet<string>(adjLocs.Select(l => l.LocationId), StringComparer.Ordinal);
            var farLoc = map.GetAdjacentLocations(bridgeLoc.LocationId)
                .FirstOrDefault(l => !l.IsRedZone && l.LocationId != startLoc.LocationId && !adjIdSet.Contains(l.LocationId) && !decoyAdjIds.Contains(l.LocationId))
                ?? map.GetAdjacentLocations(bridgeLoc.LocationId)
                    .FirstOrDefault(l => !l.IsRedZone && l.LocationId != startLoc.LocationId && l.LocationId != decoyLoc.LocationId);
            Assert(farLoc != null, "Need 2-hop non-red target behind bridge");

            var state = new GameState
            {
                GameId = "t06-bridge-probe",
                MapId = mapDef.MapId,
                Round = 8,
                MaxRounds = 8,
                Phase = GamePhase.ResourceCollection,
                CurrentPlayerId = 1,
                Players = new List<PlayerState>
                {
                    new PlayerState
                    {
                        PlayerId = 1,
                        CityLocationId = startLoc.LocationId,
                        ActedMainActionThisTurn = true,
                        RemainingMainActionsThisTurn = 0,
                        ResourceCollectionStartGoldVoucher = 4,
                        Resources = new ResourceSet { Iron = 5, GoldVoucher = 4 }
                    },
                    new PlayerState { PlayerId = 2, Resources = new ResourceSet { Iron = 0, GoldVoucher = 0 } },
                    new PlayerState { PlayerId = 3, Resources = new ResourceSet { Iron = 0, GoldVoucher = 0 } },
                    new PlayerState { PlayerId = 4, Resources = new ResourceSet { Iron = 0, GoldVoucher = 0 } }
                },
                EffectRuntime = new EffectRuntimeState { StateRevision = 42 }
            };

            // decoyLoc 有 1 源岩（已有0岩，末轮0分），bridgeLoc 零收益空桥，farLoc 有 1 异铁（已有5铁，跨6铁得+1分！）
            state.Map.ResourceTokens.Add(new ResourceTokenState { LocationId = decoyLoc.LocationId, ResourceType = ResourceType.Originium, Amount = 1 });
            state.Map.ResourceTokens.Add(new ResourceTokenState { LocationId = farLoc.LocationId, ResourceType = ResourceType.Iron, Amount = 1 });
            // 规则要求：采集目标点必须有己方影响力（或己方城市停泊）
            state.Map.Influences.Add(new InfluencePlacement { InfluenceId = "inf-p1-decoy", PlayerId = 1, LocationId = decoyLoc.LocationId, SlotId = $"location:{decoyLoc.LocationId}:0" });
            state.Map.Influences.Add(new InfluencePlacement { InfluenceId = "inf-p1-far", PlayerId = 1, LocationId = farLoc.LocationId, SlotId = $"location:{farLoc.LocationId}:0" });

            // 给通向 bridgeLoc 的航道放 P2 与 P3 的影响力，制造同路径双收款人（player:2 vs player:3）
            var rBridge = map.FindRoute(startLoc.LocationId, bridgeLoc.LocationId);
            var rFar = map.FindRoute(bridgeLoc.LocationId, farLoc.LocationId);
            state.Map.Influences.Add(new InfluencePlacement { InfluenceId = "inf-p2", PlayerId = 2, RouteId = rBridge.RouteId, SlotId = $"route:{rBridge.RouteId}:0" });
            state.Map.Influences.Add(new InfluencePlacement { InfluenceId = "inf-p3", PlayerId = 3, RouteId = rBridge.RouteId, SlotId = $"route:{rBridge.RouteId}:1" });
            state.Map.Influences.Add(new InfluencePlacement { InfluenceId = "inf-p2-far", PlayerId = 2, RouteId = rFar.RouteId, SlotId = $"route:{rFar.RouteId}:0" });

            var ownerNode = new EffectNodeRuntimeState
            {
                EffectId = "t06-owner-node",
                EffectTypeId = "route_resource.selection",
                PlayerId = 1,
                Status = EffectNodeStatus.Blocked
            };
            state.EffectRuntime.EffectNodes.Add(ownerNode);

            var allLocIds = map.Map.Locations.Select(l => l.LocationId).ToArray();
            var authority = new RouteSelectionSessionAuthority(map);
            var openRes = authority.TryOpen(state, ownerNode, new RouteSelectionOptions
            {
                SchemaVersion = 1,
                Purpose = RouteSelectionPurpose.NormalHarvest,
                PlayerId = 1,
                StartLocationId = startLoc.LocationId,
                SelectableLocationUpperBound = allLocIds,
                MinimumLocations = 1,
                MaximumLocations = 1,
                AllowCancelBeforeCommit = false
            }, out var routeSession);
            Assert(openRes.IsValid && routeSession != null, "TryOpen failed: " + openRes.ErrorCode);

            var eligible = RouteResourceSelectionEffectExecutor.GetSelectableLocations(state, routeSession, map)
                .Where(id => routeSession.SelectableLocationUpperBound.Contains(id)).ToArray();
            var prepRes = authority.TryPrepareRequest(state, ownerNode, routeSession, eligible, out var binding, out var candIds);
            Assert(prepRes.IsValid && binding != null && candIds != null, "TryPrepareRequest failed: " + prepRes.ErrorCode);

            state.EffectRuntime.StateRevision = binding.RequestStateRevision;
            var sessionRecord = ownerNode.ContinuationData.Properties.First(p => p.Name == "routeSelection").Value;
            var req = new InteractionRequest
            {
                InteractionId = "t06-route-req",
                InteractionTypeId = "route_resource.selection",
                Kind = "route_resource.selection",
                OwnerEffectId = ownerNode.EffectId,
                AnsweringPlayerId = 1,
                Status = "open",
                AnswerSchema = "candidate_ids",
                MinSelections = 1,
                MaxSelections = 8,
                CandidateSetId = binding.CandidateSetId,
                CandidateSetVersion = binding.CandidateSetVersion,
                StateRevision = binding.RequestStateRevision,
                CandidateIds = candIds.ToList(),
                PromptParameters = sessionRecord
            };
            state.EffectRuntime.InteractionRequests.Clear();
            state.EffectRuntime.InteractionRequests.Add(req);

            var view = GameStateViewProjector.ProjectForPlayer(state, 1);
            var obs = BotObservationBuilder.Build(view, 1);
            Assert(obs.OpenRequests.Count == 1, $"Expected 1 open request, got {obs.OpenRequests.Count}");
            var readCheck = authority.TryRead(view, obs.OpenRequests[0], out _, out _);
            Assert(readCheck.IsValid, $"RouteAuthority.TryRead failed: {readCheck.ErrorCode}");
            var policy = (TacticalDecisionService)Program.CreatePolicy("hard", map);
            var adapter = new BotCandidateAdapter(map);
            var cands = adapter.EnumerateCandidates(obs, valueProfileService: policy.ResolveProfileForObservation(obs, null));

            // 必须生成经空桥到达 farLoc 的候选，且包含两个不同收款人(player:2 与 player:3)的独立规范键，且不含被裁剪冗余路！
            var farCands = cands.Where(c => c.CandidateId.Contains(farLoc.LocationId)).ToList();
            Assert(farCands.Count >= 2,
                $"Expected >=2 candidates reaching {farLoc.LocationId} behind empty bridge {bridgeLoc.LocationId}, got {farCands.Count} (all={string.Join(",", cands.Select(c => c.CandidateId))})");
            Assert(farCands.Any(c => c.CandidateId.Contains($"{rBridge.RouteId}=player:2")) &&
                   farCands.Any(c => c.CandidateId.Contains($"{rBridge.RouteId}=player:3")),
                "Different toll recipients on the same route must produce distinct canonical candidate keys");
            Assert(farCands.All(c => c.EffectSummary.SelfDelta.GoldVoucher == -4),
                $"Expected exact 2-route toll cost -4 GoldVoucher, got {string.Join(",", farCands.Select(c => c.EffectSummary.SelfDelta.GoldVoucher))}");
            Assert(cands.All(c => !c.CandidateId.Contains("greedy_") && !c.CandidateId.Contains("hop1")),
                "Candidate keys must be canonical without greedy/hop ordinal tags");

            // 统一评分器必须选择跨过空桥拿 1 铁(+1分) 的候选，而不是近处的 1 岩(0分)
            var decision = policy.SelectDecision(obs, cands, new StrategicContext { SeatPlayerId = 1, EndgameModeActive = true, DynamicBoardEngines = new DynamicBoardEnginePlan() }, null, null, new Random(1));
            Assert(decision.SelectedCandidateId.Contains(farLoc.LocationId),
                $"Expected solver to choose 2-hop farLoc (+1 VP) over 1-hop decoy (0 VP), chose {decision.SelectedCandidateId}");
        }

        private static void TestT07OperationIntentAndCondition()
        {
            var intent = new CurrentOperationIntent
            {
                OperationId = "root-A",
                RootEffectId = "root-A",
                SourceEffectId = "pay-A1",
                RequestId = "req-A1",
                StartedRound = 3,
                StartedRevision = 10
            };
            // 主机刚接受命令仅入 PendingCommands，不得记为已确认收据
            intent.PendingCommands.Add(new PendingOperationStep
            {
                CommandId = "cmd-1",
                RootEffectId = "root-A",
                NodeEffectId = "pay-A1",
                RequestId = "req-A1",
                CandidateId = "answer:pay",
                SubmittedRevision = 10,
                ExpectedCost = new AssetDelta { GoldVoucher = 3 }
            });
            Assert(!intent.TryGetConfirmedPaidForRoot("root-A", out _), "Accepted pending command must not count as confirmed payment receipt");

            // 投影中出现已完成的支付节点 pay-A1（归属 root-A）及兄弟节点 pay-B1（归属 root-B）
            var view = new GameStateView
            {
                GameId = "t07",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                Round = 3,
                StateRevision = 11,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { GoldVoucher = 5 } } },
                Effects = new List<EffectNodeView>
                {
                    new EffectNodeView { EffectId = "root-A", EffectTypeId = EffectTypeIds.Condition, Status = EffectNodeStatus.Blocked },
                    new EffectNodeView
                    {
                        EffectId = "pay-A1",
                        ParentEffectId = "root-A",
                        EffectTypeId = "resource.pay",
                        Status = EffectNodeStatus.Completed,
                        NormalizedArguments = ItemTransferEffectExecutor.Object(
                            "resourceType", NormalizedValue.CreateString("GoldVoucher"),
                            "amount", NormalizedValue.CreateInteger(3))
                    },
                    new EffectNodeView { EffectId = "root-B", EffectTypeId = EffectTypeIds.Condition, Status = EffectNodeStatus.Blocked },
                    new EffectNodeView
                    {
                        EffectId = "pay-B1",
                        ParentEffectId = "root-B",
                        EffectTypeId = "resource.pay",
                        Status = EffectNodeStatus.Completed,
                        NormalizedArguments = ItemTransferEffectExecutor.Object(
                            "resourceType", NormalizedValue.CreateString("GoldVoucher"),
                            "amount", NormalizedValue.CreateInteger(3))
                    }
                }
            };
            var reqA2 = new InteractionView { InteractionId = "req-A2", OwnerEffectId = "root-A", AnsweringPlayerId = 1, Status = "open", Kind = "effect.condition.confirm" };
            intent.ReconcileFromView(view, 1, new[] { reqA2 });

            Assert(intent.TryGetConfirmedPaidForRoot("root-A", out var paidA) && paidA.GoldVoucher == 3,
                $"Expected confirmed 3 gold for root-A, got {paidA?.GoldVoucher}");
            Assert(!intent.TryGetConfirmedPaidForRoot("root-B", out _),
                "Sibling root-B payment must not be merged into root-A");
        }

        private static void TestT08ResourceConstraintSolver()
        {
            double ScoreFn(ResourceSet r) => FinalScoringService.CalculateResourceScore(r) * 12.0;

            // 1. 固定费 1 碎 + 岩/铁合计 3 -> 得 2 分(24.0)：验证单色 3+0、混合 2+1、单色 0+3 全覆盖
            var flexOpp = new ResourceUseOpportunity
            {
                OpportunityId = "comp_power",
                FixedCost = new AssetDelta { OriginiumShard = 1 },
                FlexibleTotalAmount = 3,
                FlexibleAllowedKinds = new List<AssetValueKind> { AssetValueKind.Originium, AssetValueKind.Iron },
                MaxUses = 1,
                OutputDelta = new AssetDelta { Score = 2 }
            };
            foreach (var (o, ir) in new[] { (3, 0), (2, 1), (1, 2), (0, 3) })
            {
                var res = ResourceConstraintSolver.Solve(new ResourceSet { OriginiumShard = 1, Originium = o, Iron = ir }, new[] { flexOpp }, ScoreFn, 12.0);
                Assert(res.IsExact && Math.Abs(res.TotalOptimalValue - 24.0) < 1e-6 && res.ChosenUsages.Count == 1,
                    $"Flexible combo ({o}O+{ir}I) should execute for 24.0, got {res.TotalOptimalValue}");
            }

            // 2. 争用异铁：6 铁，单一收尾 6 铁 -> 1 分，增益严格为 0；改为 2 分，增益精确为 12.0；两个 6 铁->2 分出口争用最多兑现其一
            var inv6Iron = new ResourceSet { Iron = 6 };
            var out1Vp = new ResourceUseOpportunity { OpportunityId = "out1", FixedCost = new AssetDelta { Iron = 6 }, MaxUses = 1, OutputDelta = new AssetDelta { Score = 1 } };
            var res1 = ResourceConstraintSolver.Solve(inv6Iron, new[] { out1Vp }, ScoreFn, 12.0);
            Assert(Math.Abs(res1.OpportunityGain) < 1e-6, $"6 iron -> 1VP vs keeping 6 iron should have 0 gain, got {res1.OpportunityGain}");

            var out2VpA = new ResourceUseOpportunity { OpportunityId = "out2a", FixedCost = new AssetDelta { Iron = 6 }, MaxUses = 1, OutputDelta = new AssetDelta { Score = 2 } };
            var out2VpB = new ResourceUseOpportunity { OpportunityId = "out2b", FixedCost = new AssetDelta { Iron = 6 }, MaxUses = 1, OutputDelta = new AssetDelta { Score = 2 } };
            var res2 = ResourceConstraintSolver.Solve(inv6Iron, new[] { out2VpA }, ScoreFn, 12.0);
            Assert(Math.Abs(res2.OpportunityGain - 12.0) < 1e-6, $"6 iron -> 2VP gain should be 12.0, got {res2.OpportunityGain}");

            var resContend = ResourceConstraintSolver.Solve(inv6Iron, new[] { out2VpA, out2VpB }, ScoreFn, 12.0);
            Assert(Math.Abs(resContend.TotalOptimalValue - 24.0) < 1e-6 && resContend.ChosenUsages.Sum(u => u.Uses) == 1,
                $"Two 6-iron outlets competing for 6 iron must execute at most one (24.0), got {resContend.TotalOptimalValue}");

            // 3. 一次性标记争用：两出口共享 1 枚一次性标记，绝不超用
            var mkA = new ResourceUseOpportunity { OpportunityId = "mkA", RequiredMarkerKey = "oneshot", RequiredMarkerPerUse = 1, MaxUses = 1, OutputDelta = new AssetDelta { Score = 1 } };
            var mkB = new ResourceUseOpportunity { OpportunityId = "mkB", RequiredMarkerKey = "oneshot", RequiredMarkerPerUse = 1, MaxUses = 1, OutputDelta = new AssetDelta { Score = 2 } };
            var resMk = ResourceConstraintSolver.Solve(new ResourceSet(), new[] { mkA, mkB }, ScoreFn, 12.0,
                oneShotMarkerCounts: new Dictionary<string, int> { ["oneshot"] = 1 });
            Assert(Math.Abs(resMk.TotalOptimalValue - 24.0) < 1e-6 && resMk.ChosenUsages.Count == 1 && resMk.ChosenUsages[0].OpportunityId == "mkB",
                $"One-shot marker must be used once by higher outlet mkB (24.0), got {resMk.TotalOptimalValue}");
        }

        private static void TestT09SplitMergeRandomAndInvokeOmit()
        {
            var session = CreateStandardSession(202609);
            var policy = (TacticalDecisionService)Program.CreatePolicy("hard", session.MapQuery);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Interactions.Clear();
            view.Round = 8;
            view.MaxRounds = 8;
            view.Phase = GamePhase.Cleanup;
            var self = view.Players.Single(p => p.PlayerId == 1);
            self.ActedMainActionThisTurn = true;
            self.RemainingMainActionsThisTurn = 0;
            self.Resources = new ResourceSet { Iron = 5 };
            var obs = BotObservationBuilder.Build(view, 1);
            var ctx = new StrategicContext { SeatPlayerId = 1, EndgameModeActive = true, DynamicBoardEngines = new DynamicBoardEnginePlan() };
            var vp = policy.ResolveProfileForObservation(obs, ctx);

            // 1. 随机跨档：已有 5 铁，等概率 +0 或 +2 铁，精确期望应为 0.5 分 = 6.0（若先平均成 +1 铁会误报 12.0）
            var randSummary = new CandidateEffectSummary
            {
                ProbabilisticBranches = new List<ProbabilisticBranchOutcome>
                {
                    new ProbabilisticBranchOutcome { Probability = 0.5, Outcome = new CandidateEffectSummary { SelfDelta = new AssetDelta { Iron = 0 } } },
                    new ProbabilisticBranchOutcome { Probability = 0.5, Outcome = new CandidateEffectSummary { SelfDelta = new AssetDelta { Iron = 2 } } }
                }
            };
            double randVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(randSummary, vp, view, 1, 8);
            Assert(Math.Abs(randVal - 6.0) < 1e-6, $"50% (+0/+2 iron) at 5 iron must be 6.0 (0.5 VP), got {randVal}");

            // 2. 拆分与合并守恒 + 往返闭环净值为 0
            double merged6 = vp.EvaluateDelta(new AssetDelta { Iron = 6 }, 8, false).TotalValue;
            double first3 = vp.EvaluateDelta(new AssetDelta { Iron = 3 }, 8, false).TotalValue;
            self.Resources.Iron = 8;
            var vpAfter3 = policy.ResolveProfileForObservation(BotObservationBuilder.Build(view, 1), ctx);
            double next3 = vpAfter3.EvaluateDelta(new AssetDelta { Iron = 3 }, 8, false).TotalValue;
            Assert(Math.Abs((first3 + next3) - merged6) < 1e-6, $"Split ({first3}+{next3}) != Merged ({merged6})");

            double gain2 = vp.EvaluateDelta(new AssetDelta { Iron = 2 }, 8, false).TotalValue;
            self.Resources.Iron = 7;
            var vpAt7 = policy.ResolveProfileForObservation(BotObservationBuilder.Build(view, 1), ctx);
            double lose2 = vpAt7.EvaluateDelta(new AssetDelta { Iron = -2 }, 8, false).TotalValue;
            Assert(Math.Abs(gain2 + lose2) < 1e-6, $"Roundtrip +2/-2 iron must be 0, got {gain2 + lose2}");
        }

        private static void TestT10StyleExclusivityAndSingleGoal()
        {
            var session = CreateStandardSession(202610);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Round = 5;
            view.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
            var defs = session.ActiveCatalog.ContentDefinitions;
            string facBlue = defs.Facilities.First(f => string.Equals(f.Color, "blue", StringComparison.OrdinalIgnoreCase)).FacilityId;
            string facYellow = defs.Facilities.First(f => string.Equals(f.Color, "yellow", StringComparison.OrdinalIgnoreCase)).FacilityId;
            // 在 0,1 放蓝色设施，4 放黄色设施：既满足 2 格小样式，也差 1 格凑 3 格核心商业区
            view.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 0 });
            view.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 1 });
            view.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facYellow, CityBoardSlotIndex = 4 });

            var eval = new OneStepCityStyleEvaluator(defs);
            var styles = new[] { "city_style_core_commercial_area", "city_style_material_relay_station" };

            // 无剩余建设机会时，缺 1 格大样式净机会值必须归零（不虚留全额分）
            var noBuild = eval.EvaluateMutuallyExclusiveStyleChoices(view, 1, styles, 12.0, remainingBuildOpportunities: 0, estimatedSingleBuildNetCost: 8.0, defs);
            var coreNoBuild = noBuild.First(x => x.StyleId == "city_style_core_commercial_area");
            Assert(coreNoBuild.RequiresUnavailableBuild && Math.Abs(coreNoBuild.NetOpportunityValue) < 1e-6,
                $"Without build opportunity, incomplete style value must be 0, got {coreNoBuild.NetOpportunityValue}");

            // 有建设机会时，缺 1 格大样式恢复正期望
            var withBuild = eval.EvaluateMutuallyExclusiveStyleChoices(view, 1, styles, 12.0, remainingBuildOpportunities: 1, estimatedSingleBuildNetCost: 8.0, defs);
            var coreWithBuild = withBuild.First(x => x.StyleId == "city_style_core_commercial_area");
            Assert(!coreWithBuild.RequiresUnavailableBuild && coreWithBuild.NetOpportunityValue > 0.0,
                $"With 1 build opportunity, incomplete style should have positive net value, got {coreWithBuild.NetOpportunityValue}");
        }

        private static void TestT11TerminalZeroFutureHarvest()
        {
            var session = CreateStandardSession(202611);
            var policy = (TacticalDecisionService)Program.CreatePolicy("hard", session.MapQuery);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Interactions.Clear();
            view.Round = 8;
            view.MaxRounds = 8;
            view.Phase = GamePhase.Cleanup;
            var self = view.Players.Single(p => p.PlayerId == 1);
            self.ActedMainActionThisTurn = true;
            self.RemainingMainActionsThisTurn = 0;

            var loc = session.MapQuery.Map.Locations.First(l => l.CanDockCity);
            view.Map.ResourceTokens.Add(new ResourceTokenView { LocationId = loc.LocationId, ResourceType = ResourceType.Iron, Amount = 3 });
            var obs = BotObservationBuilder.Build(view, 1);
            var spatial = new SpatialValuationService(session.MapQuery);
            var vp = policy.ResolveProfileForObservation(obs, null);

            var locTarget = new BotCandidate
            {
                CandidateId = "t11-loc",
                RequestKind = "entrance.location",
                TargetId = loc.LocationId
            };
            double harvestVal = spatial.EvaluateCandidateSpatialDelta(obs, locTarget, vp);
            Assert(Math.Abs(harvestVal) < 1e-6, $"R8 Cleanup must not grant future harvest value, got {harvestVal}");

            var routeTarget = new BotCandidate
            {
                CandidateId = "t11-route",
                RequestKind = "effect.route.choose",
                TargetId = session.MapQuery.Map.Routes[0].RouteId
            };
            double routeVal = spatial.EvaluateCandidateSpatialDelta(obs, routeTarget, vp);
            Assert(Math.Abs(routeVal) < 1e-6, $"R8 Cleanup must not grant future route harvest value, got {routeVal}");
        }

        private static void TestT12CacheIsolationAndPersistence()
        {
            var session = CreateStandardSession(202612);
            var viewP1 = session.Session.ProjectFor(GameStateViewer.Player(1));
            viewP1.Round = 4;
            viewP1.Phase = GamePhase.ActionRound1;

            var vpA = new ValueProfileService(ValueProfileFactory.CreateDefault("prof.version.A"));
            var vpB = new ValueProfileService(ValueProfileFactory.CreateDefault("prof.version.B"));
            DynamicMarginalPricingService.ExtractOrGetCachedBoardEnginePlan(
                null, viewP1, 1, 4, session.EffectRegistry, session.ActiveCatalog.ContentDefinitions,
                new EffectSpecValuationAnalyzer(), vpA, null);

            // 跨版本禁止前缀回退复用！
            Assert(DynamicMarginalPricingService.TryLookupCachedBoardEnginePlan(viewP1, 1, vpA, out _), "Same profile version should hit cache");
            Assert(!DynamicMarginalPricingService.TryLookupCachedBoardEnginePlan(viewP1, 1, vpB, out _),
                "Different profile version must NOT hit cache via cross-version prefix fallback");

            // 观察者切换禁止串用缓存
            var viewP2 = session.Session.ProjectFor(GameStateViewer.Player(2));
            viewP2.Round = 4;
            viewP2.Phase = GamePhase.ActionRound1;
            Assert(!DynamicMarginalPricingService.TryLookupCachedBoardEnginePlan(viewP2, 1, vpA, out _),
                "Different observer view must NOT reuse P1 observer cache");

            // 存读档往返验证 ConfigFingerprint 与超前收据裁剪
            var coord = new BotSeatCoordinator(session.MapQuery);
            var pol = BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, session.MapQuery);
            coord.RegisterBotSeat(1, pol, 42, "t12-save");
            coord.Seats[1].OperationIntent.RootEffectId = "r1";
            coord.Seats[1].OperationIntent.StartedRevision = 10;
            coord.Seats[1].OperationIntent.ConfirmedReceipts.Add(new ConfirmedPaymentReceipt { ReceiptId = "ok", RootEffectId = "r1", ConfirmedAtRevision = 12 });
            coord.Seats[1].OperationIntent.ConfirmedReceipts.Add(new ConfirmedPaymentReceipt { ReceiptId = "future", RootEffectId = "r1", ConfirmedAtRevision = 20 });

            string json = BotPersistenceState.Serialize("t12-save", coord);
            var dto = BotPersistenceState.Deserialize(json);
            Assert(!string.IsNullOrEmpty(dto.Seats[0].ConfigFingerprint), "ConfigFingerprint must be persisted");

            var coord2 = new BotSeatCoordinator(session.MapQuery);
            coord2.RegisterBotSeat(1, pol, 42, "t12-save");
            BotPersistenceState.RestoreSeatState(coord2.Seats[1], dto.Seats[0], restoredStateRevision: 15, maxEventSequence: 100);
            Assert(coord2.Seats[1].OperationIntent.ConfirmedReceipts.Count == 1 &&
                   coord2.Seats[1].OperationIntent.ConfirmedReceipts[0].ReceiptId == "ok",
                "Restore must clamp future receipts beyond restoredStateRevision");
        }

        private static void TestT13OrderInvarianceAndFrozenBreakdown()
        {
            var session = CreateStandardSession(202613);
            var hard = BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, session.MapQuery);
            var normal = BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Normal, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, session.MapQuery);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Interactions.Clear();
            view.Round = 4;
            view.Phase = GamePhase.ActionRound1;
            var obs = BotObservationBuilder.Build(view, 1);

            var cands = new List<BotCandidate>
            {
                new BotCandidate { CandidateId = "opt:b", Category = "test", EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { Iron = 1 } } },
                new BotCandidate { CandidateId = "opt:a", Category = "test", EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { Iron = 1 } } },
                new BotCandidate { CandidateId = "opt:c", Category = "test", EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { Originium = 1 } } }
            };
            var reversed = new List<BotCandidate>(cands);
            reversed.Reverse();

            // 1. 困难模式同分按规范字典序确定择优，且不消费随机数
            var rng1 = new SerializableBotRandom(999);
            ulong stateBefore = rng1.State;
            var d1 = hard.SelectDecision(obs, cands, null, null, null, rng1);
            Assert(rng1.State == stateBefore, "Hard mode deterministic tie-break must not consume PRNG state");
            var d2 = hard.SelectDecision(obs, reversed, null, null, null, new SerializableBotRandom(999));
            Assert(d1.SelectedCandidateId == "opt:a" && d2.SelectedCandidateId == "opt:a",
                $"Order invariance failed for Hard: d1={d1.SelectedCandidateId}, d2={d2.SelectedCandidateId}");

            // 2. 冻结校验：Breakdown 必须已冻结、求和精确一致，且禁止选择后再修改
            Assert(d1.Breakdown.IsFrozen, "Selected ScoreBreakdown must be frozen");
            Assert(d1.Breakdown.ValidateIntegrity(out string err), "Breakdown integrity failed: " + err);
            bool threwOnMutate = false;
            try { d1.Breakdown.AddEntry("hack", 1, "hack", 5.0); }
            catch (InvalidOperationException) { threwOnMutate = true; }
            Assert(threwOnMutate, "Frozen ScoreBreakdown must reject post-freeze mutation");

            // 3. 普通模式在同种子 PRNG 下对乱序候选集给出完全一致的结果
            var n1 = normal.SelectDecision(obs, cands, null, null, null, new SerializableBotRandom(12345));
            var n2 = normal.SelectDecision(obs, reversed, null, null, null, new SerializableBotRandom(12345));
            Assert(n1.SelectedCandidateId == n2.SelectedCandidateId && Math.Abs(n1.Breakdown.FinalScore - n2.Breakdown.FinalScore) < 1e-6,
                $"Normal order invariance failed: n1={n1.SelectedCandidateId} vs n2={n2.SelectedCandidateId}");
        }

        private static void TestT14DiyPrimitivesAndUnifiedPhases()
        {
            var session = CreateStandardSession(202614);
            var policy = (TacticalDecisionService)Program.CreatePolicy("hard", session.MapQuery);
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Round = 1;
            view.Phase = GamePhase.Setup;
            view.Interactions.Clear();
            view.Interactions.Add(new InteractionView
            {
                InteractionId = "t14-ent-choose",
                Kind = EntrepreneurFlow.ChooseInteraction,
                AnsweringPlayerId = 1,
                Status = "open",
                MinSelections = 1,
                MaxSelections = 1,
                CandidateIds = new List<string> { "diy.ent.alpha", "diy.ent.beta" }
            });
            var obs = BotObservationBuilder.Build(view, 1);
            var ctx = new StrategicContext
            {
                SeatPlayerId = 1,
                EnterpriseComboScores = new List<EnterpriseComboEvaluation>
                {
                    new EnterpriseComboEvaluation { EntrepreneurDefinitionId = "diy.ent.alpha", ExpectedScore = 42.5 },
                    new EnterpriseComboEvaluation { EntrepreneurDefinitionId = "diy.ent.beta", ExpectedScore = 58.0 }
                }
            };
            var cands = new List<BotCandidate>
            {
                new BotCandidate { CandidateId = "ent:diy.ent.alpha", RequestId = "t14-ent-choose", RequestKind = EntrepreneurFlow.ChooseInteraction, SourceId = "diy.ent.alpha" },
                new BotCandidate { CandidateId = "ent:diy.ent.beta", RequestId = "t14-ent-choose", RequestKind = EntrepreneurFlow.ChooseInteraction, SourceId = "diy.ent.beta" }
            };
            var dec = policy.SelectDecision(obs, cands, ctx, null, null, new Random(1));
            Assert(dec.SelectedCandidateId == "ent:diy.ent.beta", $"Expected diy.ent.beta (58.0), got {dec.SelectedCandidateId}");
            string err = string.Empty;
            Assert(dec.Breakdown.IsFrozen && dec.Breakdown.ValidateIntegrity(out err), "Unified phase breakdown must be frozen & valid: " + err);
            Assert(Math.Abs(dec.Breakdown.FinalScore - 58.0) < 1e-6 && dec.Breakdown.Sources.Contains("phase:T0_entrepreneur_combo"),
                $"Unified T0 phase score expected 58.0 with phase:T0_entrepreneur_combo, got {dec.Breakdown.FinalScore}");
        }
    }
}
