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
using YC.Domain.Facilities;
using YC.Domain.Influence;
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
            RunCase("REG01_concurrent_deferred_revision_and_allocation_no_loop", TestRegConcurrentDeferredAndAllocationNoLoop);
            RunCase("REG02_enterprise_valuation_rhine_rhodes_raythean_and_progression", TestRegEnterpriseValuationAndProgression);
            RunCase("REG03_enterprise_track_dp_budget_ordering_and_dispatch", TestRegEnterpriseTrackDpBudgetOrderingAndDispatch);
            RunCase("REG04_unified_lost_action_and_explore_redpath_cost", TestRegUnifiedLostActionAndExploreRedPathCost);
            RunCase("REG05_stonehoove_company_influence_and_enterprise_matrix", TestRegStonehooveCompanyInfluenceAndMatrix);
            RunCase("REG06_enterprise_route_and_location_spatial_valuation", TestRegEnterpriseRouteAndLocationSpatialValuation);
            RunCase("REG07_city_move_redzone_gateway_and_outer_denial_trainable", TestRegCityMoveRedZoneGatewayAndOuterDenialTrainable);
            RunCase("REG08_entrance_location_priority_enterprise_order_entrepreneur_trainable", TestRegEntranceLocationPriorityTrainable);
            RunCase("REG09_harvest_toll_gold_budget_table", TestRegHarvestTollGoldBudgetTable);
            RunCase("REG10_harvest_toll_amount_and_cache_isolation", TestRegHarvestTollAmountAndCacheIsolation);
            RunCase("REG11_outlet_exclusion_capacity_rebuild_and_exact_id", TestRegOutletExclusionCapacityRebuildAndExactId);
            RunCase("REG12_company_virtual_supply_rollback_and_enterprise_multi_target", TestRegCompanyVirtualSupplyRollbackAndEnterpriseMultiTarget);
            RunCase("REG13_step5_and_section_r_trainable_sensitivity", TestRegStep5AndSectionRTrainableSensitivity);
            RunCase("REG14_unified_main_action_budget_and_composite_alignment", TestRegUnifiedMainActionBudgetAndCompositeAlignment);
            RunCase("REG15_zero_main_action_waiver_and_rhine_lab_department_valuation", TestRegZeroMainActionWaiverAndRhineLabDepartmentValuation);
            RunCase("REG16_large_style_protection_and_endgame_gold_cap", TestRegLargeStyleProtectionAndEndgameGoldCap);
            RunCase("REG17_three_enterprise_hard_style_presets_and_save_roundtrip", TestRegThreeEnterpriseHardStylePresetsAndSaveRoundtrip);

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
            Assert(manifest.Parameters.Count >= 480, $"Manifest should export full trainable parameter definitions (>=480), got {manifest.Parameters.Count}");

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

            // 独立小局面穷举对照：验证枚举结果包含全局合法最优组合，且整次请求的裁剪诊断已统一回填
            var routeBundles = cands.Where(c => c.CandidateId.StartsWith("route_bundle:", StringComparison.Ordinal)).ToList();
            Assert(routeBundles.Count > 0 && routeBundles.Select(c => c.Diagnostic).Distinct(StringComparer.Ordinal).Count() == 1,
                "All emitted route_bundle candidates in one request must share the backfilled global exact/approx diagnostic");
            Assert(routeBundles[0].Diagnostic.StartsWith("route_enum:exact_global(", StringComparison.Ordinal),
                $"Expected small 2-location request to complete exact_global search, got {routeBundles[0].Diagnostic}");

            var bruteSvc = new RouteResourceSelectionService(map);
            var brutePrep = bruteSvc.PrepareQuery(state, routeSession, eligible);
            double bruteBestScore = double.NegativeInfinity;
            var bruteBestKeys = new HashSet<string>(StringComparer.Ordinal);
            var rDecoy = map.FindRoute(startLoc.LocationId, decoyLoc.LocationId);
            var legalTargets = new[] { decoyLoc.LocationId, farLoc.LocationId };
            var routeRecOptions = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                [rBridge.RouteId] = new[] { "player:2", "player:3" },
                [rFar.RouteId] = new[] { "player:2" },
                [rDecoy.RouteId] = new[] { "bank" }
            };
            var bruteSubsets = new List<string[]>
            {
                Array.Empty<string>(),
                new[] { rDecoy.RouteId },
                new[] { rBridge.RouteId, rFar.RouteId }
            };
            foreach (var rSet in bruteSubsets)
            {
                var recLists = new List<List<RouteRecipientChoice>> { new List<RouteRecipientChoice>() };
                foreach (var rid in rSet)
                {
                    var nextLists = new List<List<RouteRecipientChoice>>();
                    foreach (var curList in recLists)
                    {
                        foreach (var recKey in routeRecOptions[rid])
                        {
                            var copy = new List<RouteRecipientChoice>(curList) { new RouteRecipientChoice(rid, recKey) };
                            nextLists.Add(copy);
                        }
                    }
                    recLists = nextLists;
                }
                foreach (var recList in recLists)
                {
                    foreach (var tgt in legalTargets)
                    {
                        var pBrute = bruteSvc.QueryPrepared(brutePrep, new RouteSelectionDraft(routeSession.SessionId, rSet.Length, rSet, new[] { tgt }, recList), false);
                        if (!pBrute.Validation.IsValid || pBrute.Preview == null || !pBrute.Preview.FinalizationValidation.IsValid)
                            continue;
                        if (pBrute.Preview.PrunedRouteIds != null && pBrute.Preview.PrunedRouteIds.Count > 0)
                            continue;
                        string key = $"route_bundle:locs={tgt}|tolls=" + string.Join(";",
                            recList.OrderBy(x => x.RouteId, StringComparer.Ordinal).ThenBy(x => x.ReceiverSubjectKey, StringComparer.Ordinal)
                                .Select(x => x.RouteId + "=" + x.ReceiverSubjectKey));
                        var matchedCand = routeBundles.FirstOrDefault(c => c.CandidateId == key);
                        Assert(matchedCand != null, $"Exhaustive oracle legal plan '{key}' missing from exact_global route bundles");
                        double sc = policy.ScoreCandidate(obs, matchedCand, new StrategicContext { SeatPlayerId = 1, EndgameModeActive = true, DynamicBoardEngines = new DynamicBoardEnginePlan() }, null, null).FinalScore;
                        if (sc > bruteBestScore + 1e-6)
                        {
                            bruteBestScore = sc;
                            bruteBestKeys.Clear();
                            bruteBestKeys.Add(key);
                        }
                        else if (Math.Abs(sc - bruteBestScore) <= 1e-6)
                        {
                            bruteBestKeys.Add(key);
                        }
                    }
                }
            }
            Assert(bruteBestKeys.Contains(decision.SelectedCandidateId),
                $"Solver choice '{decision.SelectedCandidateId}' must belong to exhaustive legal optimum set [{string.Join(", ", bruteBestKeys)}]");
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
            // 幂等正例：重复对账同一步骤只能确认一次，不得翻倍为 6
            intent.ReconcileFromView(view, 1, new[] { reqA2 });
            Assert(intent.TryGetConfirmedPaidForRoot("root-A", out var paidAgain) && paidAgain.GoldVoucher == 3 && intent.ConfirmedReceipts.Count == 1,
                $"Repeated reconcile must confirm pay-A1 only once (3 gold), got {paidAgain?.GoldVoucher}, count={intent.ConfirmedReceipts.Count}");

            // 审核反例 1：共用上层 parent 节点下的两个独立条件式 a/b，无论 a 的付款人是玩家 1 还是玩家 2，均不得抵扣 b 的新费用
            var mapDef = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var map = new MapQueryService(mapDef);
            var policy = new TacticalDecisionService(map);
            foreach (int payer in new[] { 1, 2 })
            {
                var paySpec = ResourceEffectSpecFactory.Pay(payer, ResourceType.GoldVoucher, 3);
                var siblingView = new GameStateView
                {
                    GameId = "t07-sibling-probe",
                    Round = 3,
                    ViewerPlayerId = 1,
                    ViewerRole = GameStateViewerRole.Player,
                    StateRevision = 11,
                    Players = new List<PlayerStateView>
                    {
                        new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { GoldVoucher = 6 } },
                        new PlayerStateView { PlayerId = 2, Resources = new ResourceSet { GoldVoucher = 6 } }
                    },
                    Effects = new List<EffectNodeView>
                    {
                        new EffectNodeView { EffectId = "parent", Status = EffectNodeStatus.Blocked },
                        new EffectNodeView { EffectId = "a", ParentEffectId = "parent", EffectTypeId = EffectTypeIds.Condition, Status = EffectNodeStatus.Completed },
                        new EffectNodeView
                        {
                            EffectId = "paid",
                            ParentEffectId = "a",
                            PlayerId = payer,
                            EffectTypeId = ResourceEffectTypeIds.Pay,
                            NormalizedArguments = paySpec.NormalizedArguments,
                            Status = EffectNodeStatus.Completed
                        },
                        new EffectNodeView { EffectId = "b", ParentEffectId = "parent", EffectTypeId = EffectTypeIds.Condition, Status = EffectNodeStatus.Blocked }
                    }
                };
                var reqNew = new InteractionView { InteractionId = "pay-new", OwnerEffectId = "b", AnsweringPlayerId = 1, Status = "open" };
                var sibObs = new BotObservation { View = siblingView, SeatPlayerId = 1, Round = 3, OpenRequests = new List<InteractionView> { reqNew } };
                var candNew = new BotCandidate
                {
                    CandidateId = "payment_choice:new",
                    RequestId = reqNew.InteractionId,
                    Category = "payment.choice",
                    KnownCost = new AssetDelta { GoldVoucher = 3 },
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "payment_choice",
                        SelfDelta = new AssetDelta { GoldVoucher = -3 }
                    }
                };
                var intentB = new CurrentOperationIntent
                {
                    OperationId = "b",
                    SourceEffectId = "b",
                    StartedRound = 3,
                    RootEffectId = CurrentOperationIntent.ResolveRootEffectId(siblingView, "b")
                };
                intentB.ReconcileFromView(siblingView, 1, sibObs.OpenRequests);
                var control = policy.ScoreCandidate(sibObs, candNew, null, null, null);
                var withIntent = policy.ScoreCandidate(sibObs, candNew, null, null, intentB);
                Assert(intentB.CommittedCost.GoldVoucher == 0,
                    $"Sibling payment (payer={payer}) must NOT be committed into b, got paid={intentB.CommittedCost.GoldVoucher}");
                Assert(Math.Abs(withIntent.FinalScore - control.FinalScore) < 1e-6,
                    $"Sibling payment (payer={payer}) must NOT zero out b's cost: control={control.FinalScore:F3}, withIntent={withIntent.FinalScore:F3}");
            }

            // 同条件式内第二笔独立支付步骤（pay-step2）亦不得被已完成的第一笔（pay-step1）抵扣；同时正例（右式回显已付步骤）仍能防重复扣费
            var stepPaySpec = ResourceEffectSpecFactory.Pay(1, ResourceType.GoldVoucher, 3);
            var twoStepView = new GameStateView
            {
                GameId = "t07-twostep",
                Round = 3,
                ViewerPlayerId = 1,
                ViewerRole = GameStateViewerRole.Player,
                StateRevision = 12,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { GoldVoucher = 6 } } },
                Effects = new List<EffectNodeView>
                {
                    new EffectNodeView { EffectId = "parent", Status = EffectNodeStatus.Blocked },
                    new EffectNodeView { EffectId = "cond-c", ParentEffectId = "parent", EffectTypeId = EffectTypeIds.Condition, Status = EffectNodeStatus.Blocked },
                    new EffectNodeView
                    {
                        EffectId = "pay-c1",
                        ParentEffectId = "cond-c",
                        PlayerId = 1,
                        EffectTypeId = ResourceEffectTypeIds.Pay,
                        NormalizedArguments = stepPaySpec.NormalizedArguments,
                        Status = EffectNodeStatus.Completed
                    },
                    new EffectNodeView
                    {
                        EffectId = "pay-c2",
                        ParentEffectId = "cond-c",
                        PlayerId = 1,
                        EffectTypeId = ResourceEffectTypeIds.Pay,
                        NormalizedArguments = stepPaySpec.NormalizedArguments,
                        Status = EffectNodeStatus.Blocked
                    },
                    new EffectNodeView
                    {
                        EffectId = "pay-failed",
                        ParentEffectId = "cond-c",
                        PlayerId = 1,
                        EffectTypeId = ResourceEffectTypeIds.Pay,
                        NormalizedArguments = stepPaySpec.NormalizedArguments,
                        Status = EffectNodeStatus.Failed
                    }
                }
            };
            var reqC2 = new InteractionView { InteractionId = "req-pay-c2", OwnerEffectId = "pay-c2", AnsweringPlayerId = 1, Status = "open" };
            var twoStepObs = new BotObservation { View = twoStepView, SeatPlayerId = 1, Round = 3, OpenRequests = new List<InteractionView> { reqC2 } };
            var intentC = new CurrentOperationIntent
            {
                OperationId = "cond-c",
                SourceEffectId = "cond-c",
                StartedRound = 3,
                RootEffectId = CurrentOperationIntent.ResolveRootEffectId(twoStepView, "cond-c")
            };
            intentC.ReconcileFromView(twoStepView, 1, twoStepObs.OpenRequests);
            Assert(intentC.ConfirmedReceipts.Count == 1 && intentC.ConfirmedReceipts[0].NodeEffectId == "pay-c1",
                $"Only completed pay-c1 (not failed/blocked) may confirm, got count={intentC.ConfirmedReceipts.Count}");

            var candC2 = new BotCandidate
            {
                CandidateId = "payment_choice:c2",
                RequestId = reqC2.InteractionId,
                Category = "payment.choice",
                KnownCost = new AssetDelta { GoldVoucher = 3 },
                EffectSummary = new CandidateEffectSummary { SourceCategory = "payment_choice", SelfDelta = new AssetDelta { GoldVoucher = -3 } }
            };
            var c2Ctrl = policy.ScoreCandidate(twoStepObs, candC2, null, null, null);
            var c2WithIntent = policy.ScoreCandidate(twoStepObs, candC2, null, null, intentC);
            Assert(Math.Abs(c2WithIntent.FinalScore - c2Ctrl.FinalScore) < 1e-6,
                $"Separate payment step pay-c2 must NOT be discounted by pay-c1: ctrl={c2Ctrl.FinalScore:F3}, got={c2WithIntent.FinalScore:F3}");

            // 正例：同一 cond-c 的后续非支付右式选择（若候选摘要仍回显已完成的左式 3 金费用）应免于重复扣费
            var reqRight = new InteractionView { InteractionId = "req-right-c", OwnerEffectId = "cond-c", AnsweringPlayerId = 1, Status = "open", Kind = "effect.choice" };
            var rightObs = new BotObservation { View = twoStepView, SeatPlayerId = 1, Round = 3, OpenRequests = new List<InteractionView> { reqRight } };
            var candRight = new BotCandidate
            {
                CandidateId = "choice:right_target",
                RequestId = reqRight.InteractionId,
                Category = "effect.choice",
                KnownCost = new AssetDelta { GoldVoucher = 3 },
                EffectSummary = new CandidateEffectSummary { SourceCategory = "effect_choice", SelfDelta = new AssetDelta { GoldVoucher = -3, Score = 1 } }
            };
            var rightCtrl = policy.ScoreCandidate(rightObs, candRight, null, null, null);
            var rightWithIntent = policy.ScoreCandidate(rightObs, candRight, null, null, intentC);
            Assert(rightWithIntent.FinalScore > rightCtrl.FinalScore + 1.0 && rightWithIntent.Sources.Contains("intent:exclude_confirmed_paid_receipt"),
                $"Positive case: right-side follow-up inside same cond-c should exclude already-confirmed pay-c1 cost: ctrl={rightCtrl.FinalScore:F3}, got={rightWithIntent.FinalScore:F3}");

            // M-04 / M-02 / M-03：真实领域 ResourcePaymentPlanService 集成测试（真实余额扣减 + 真实 FinalReceipt/SourceReceipts + 真实 GameStateViewProjector.Project + 真实存读档往返）
            {
                var payTestMap = new GameMapDefinition
                {
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    MinPlayers = 2,
                    MaxPlayers = 4,
                    Regions = new List<MapRegionDefinition> { new MapRegionDefinition { RegionId = "harbor_region" } },
                    Locations = new List<MapLocationDefinition> { new MapLocationDefinition { LocationId = "harbor", RegionId = "harbor_region", CanDockCity = true, InfluenceSlotCount = 2 } }
                };
                var payTestMapQuery = new MapQueryService(StaticMapDefinitions.CreateFourPlayerMap());

                void RunRealPaymentScenario(
                    string scenarioId,
                    ResourcePaymentDemandState demand,
                    ResourceSet selectedAlloc,
                    ResourceSet grossCost,
                    List<(string ruleId, ResourceSet unitCost, int maxUnits, ResourceSet alloc, bool useItemCost)> sourceSpecs,
                    ResourceSet expectedFinalCost,
                    ResourceSet expectedSubAlloc,
                    ResourceSet expectedSubExtraCost,
                    bool expectedUsedSub,
                    bool testLegacySaveRecovery = false,
                    bool testBlockedCommittedWindow = false)
                {
                    var input = new GameState
                    {
                        GameId = "t07-real-" + scenarioId,
                        MapId = payTestMap.MapId,
                        ContentPackHash = "content.t07.real",
                        RuleConfiguration = new GameRuleConfiguration { MapId = payTestMap.MapId, PlayerCount = 2, ContentPackHash = "content.t07.real" },
                        Players = new List<PlayerState>
                        {
                            new PlayerState
                            {
                                PlayerId = 1,
                                Name = "P1",
                                RemainingMainActionsThisTurn = 1,
                                Resources = new ResourceSet { GoldVoucher = 20, Originium = 20, OriginiumShard = 20, Iron = 20, PureOriginium = 20 }
                            },
                            new PlayerState { PlayerId = 2, Name = "P2" }
                        },
                        Round = 3,
                        ActionRound = 1,
                        Phase = GamePhase.ActionRound1,
                        CurrentPlayerId = 1,
                        StartPlayerId = 1
                    };
                    input.RandomRuntime = GameplayRandomRuntime.Create(input.GameId);
                    var recipe = new List<ItemRecipeEntry>
                    {
                        new ItemRecipeEntry { EntryId = "markers", DefinitionId = "component.marker", TypeId = "core.player_marker", Quantity = 6, PerPlayer = true, InitialZoneRole = "supply" }
                    };
                    for (int idx = 0; idx < sourceSpecs.Count; idx++)
                    {
                        recipe.Add(new ItemRecipeEntry { EntryId = "src_" + idx, DefinitionId = "test.t07.source_" + idx, TypeId = "core.basic_character_card", Quantity = 1, PerPlayer = true, InitialZoneRole = "hand" });
                    }
                    var st = new ItemZoneStateFactory().CreateForSetup(input, payTestMap, recipe);
                    st.ContentDefinitions = new GameContentDefinitions();
                    var reg = new EffectRegistry { ContentPackHash = st.ContentPackHash };
                    ItemTransferEffectExecutor.Register(reg);
                    ResourceEffectExecutor.Register(reg);
                    ResourcePaymentSourceService.Register(reg);

                    var handZone = st.ItemZones.Zones.Single(z => z.LocalZoneId == "hand" && z.OwnerPlayerId == 1);
                    var declarations = new List<AbilitySourceDeclaration>();
                    var createdMarkerIds = new Dictionary<int, List<string>>();
                    for (int idx = 0; idx < sourceSpecs.Count; idx++)
                    {
                        var spec = sourceSpecs[idx];
                        string handler = "test.t07.handler_" + idx;
                        var decl = new AbilitySourceDeclaration
                        {
                            DefinitionId = "test.t07.source_" + idx,
                            AbilityId = "test.t07.ability_" + idx,
                            HandlerRef = handler,
                            DeclarationVersion = "1.0.0",
                            Kind = "ruleQuery",
                            AuthorizationPolicy = "controller",
                            EffectiveZones = new List<string> { handZone.TemplateId },
                            QueryKinds = new List<string> { ResourcePaymentSourceService.QueryKind },
                            PresentationRef = "test.t07.source_" + idx
                        };
                        if (spec.useItemCost)
                        {
                            var srcCard = st.ItemZones.Items.Single(it => it.DefinitionId == decl.DefinitionId && it.ControllerSubject.PlayerId == 1);
                            Assert(new ItemZoneStateFactory().TryCreateCardZone(st, srcCard.ItemId, new CardZoneDefinition
                            {
                                LocalZoneId = "markers",
                                ZoneTemplateId = "core.zone.card_cube_storage",
                                AcceptedItemKinds = new List<ItemPhysicalKind> { ItemPhysicalKind.Cube },
                                AcceptedTypeIds = new List<string> { "core.player_marker" },
                                EntryPolicyId = "core.explicit_transfer",
                                ExitPolicyId = "core.explicit_transfer",
                                CapacityPolicy = "unbounded",
                                OrderingKind = ZoneOrderingKind.Unordered,
                                VisibilityPolicyId = "core.public_items",
                                CarrierExitPolicyId = "core.preserve_contents"
                            }, out string markerZoneId, out string zReason), $"CreateCardZone failed: {zReason}");
                            var moveMethod = typeof(ItemZoneStateMigrator).GetMethod("SetPosition", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                            Assert(moveMethod != null, "Expected ItemZoneStateMigrator.SetPosition");
                            var picked = st.ItemZones.Items
                                .Where(it => it.TypeId == "core.player_marker" && it.OwnerSubject.PlayerId == 1 && it.ZoneId != markerZoneId)
                                .OrderBy(it => it.ItemId, StringComparer.Ordinal)
                                .Take(Math.Max(1, spec.maxUnits))
                                .ToList();
                            foreach (var mk in picked) moveMethod.Invoke(null, new object[] { st, mk, markerZoneId });
                            createdMarkerIds[idx] = picked.Select(m => m.ItemId).ToList();
                            decl.AllowedOperations.Add($"carrier.transfer.original_supply:{decl.DefinitionId}:markers:core.player_marker");
                        }
                        declarations.Add(decl);
                        reg.RegisterAbilityHandler(handler, "t07.hash." + idx, _ => Array.Empty<EffectSpec>());
                        var capturedSpec = spec;
                        reg.RegisterAbilityPureHandler(handler, (call, query) =>
                        {
                            var ruleObj = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                            {
                                new NormalizedValueEntry { Name = "allowedResourceTypes", Value = NormalizedValue.CreateArray(new[] { NormalizedValue.CreateString("GoldVoucher"), NormalizedValue.CreateString("Originium"), NormalizedValue.CreateString("OriginiumShard"), NormalizedValue.CreateString("Iron"), NormalizedValue.CreateString("PureOriginium") }) },
                                new NormalizedValueEntry { Name = "maxUnits", Value = NormalizedValue.CreateInteger(capturedSpec.maxUnits) },
                                new NormalizedValueEntry { Name = "purposeKind", Value = NormalizedValue.CreateString("payment") },
                                new NormalizedValueEntry { Name = "quotaGroupId", Value = NormalizedValue.CreateString("q_" + capturedSpec.ruleId) },
                                new NormalizedValueEntry { Name = "quotaLimit", Value = NormalizedValue.CreateInteger(capturedSpec.maxUnits) },
                                new NormalizedValueEntry { Name = "quotaScope", Value = NormalizedValue.CreateString("payment") },
                                new NormalizedValueEntry { Name = "ruleId", Value = NormalizedValue.CreateString(capturedSpec.ruleId) },
                                new NormalizedValueEntry { Name = "unitResourceCost", Value = PaymentResources.Write(capturedSpec.unitCost) }
                            });
                            if (capturedSpec.useItemCost)
                            {
                                ruleObj.Properties.Add(new NormalizedValueEntry
                                {
                                    Name = "itemCost",
                                    Value = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                                    {
                                        new NormalizedValueEntry { Name = "countPerUnit", Value = NormalizedValue.CreateInteger(1) },
                                        new NormalizedValueEntry { Name = "destinationKind", Value = NormalizedValue.CreateString("original_supply") },
                                        new NormalizedValueEntry { Name = "localZoneId", Value = NormalizedValue.CreateString("markers") }
                                    })
                                });
                            }
                            ruleObj.Properties.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
                            return NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                            {
                                new NormalizedValueEntry { Name = "basisDigest", Value = NormalizedValue.CreateString(query.FactsDigest) },
                                new NormalizedValueEntry { Name = "items", Value = NormalizedValue.CreateArray(new[] { ruleObj }) },
                                new NormalizedValueEntry { Name = "queryId", Value = NormalizedValue.CreateString(query.QueryId) }
                            });
                        });
                    }
                    reg.FreezeAbilityCatalog(declarations);
                    st.ContentDefinitions.AbilitySources = declarations;

                    // 构造公开可见的条件根节点 + 支付子节点（Visibility = Public，用于同时验证非付款人可见节点但绝不可见 PaymentReceipt）
                    var rootNode = new EffectNodeRuntimeState
                    {
                        EffectId = "cond-" + scenarioId,
                        EffectTypeId = EffectTypeIds.Condition,
                        PlayerId = 1,
                        Visibility = GameStateVisibilityPolicy.Public,
                        Status = EffectNodeStatus.Blocked
                    };
                    var payNode = new EffectNodeRuntimeState
                    {
                        EffectId = "pay-" + scenarioId,
                        ParentEffectId = rootNode.EffectId,
                        PlayerId = 1,
                        EffectTypeId = ResourceEffectTypeIds.Pay,
                        Visibility = GameStateVisibilityPolicy.Public,
                        Status = EffectNodeStatus.Blocked,
                        DefinitionVersion = ResourceEffectExecutor.PaymentDefinitionVersion,
                        NormalizedArguments = ResourceEffectSpecFactory.Pay(1, grossCost).NormalizedArguments,
                        Payment = new ResourcePaymentRuntimeState
                        {
                            PaymentProtocolVersion = 2,
                            PaymentId = "pay-" + scenarioId,
                            OwnerEffectId = "pay-" + scenarioId,
                            PlayerId = 1,
                            PaymentGeneration = 1,
                            BeforePaymentReady = true,
                            AllowsSubstitution = sourceSpecs.Count > 0,
                            IsCommitRequested = true,
                            Demand = demand,
                            SelectedAllocation = selectedAlloc.Clone(),
                            PaymentCost = grossCost.Clone(),
                            GrossCost = grossCost.Clone()
                        }
                    };
                    rootNode.ChildEffectIds.Add(payNode.EffectId);
                    st.EffectRuntime.EffectNodes.Add(rootNode);
                    st.EffectRuntime.EffectNodes.Add(payNode);

                    if (sourceSpecs.Count > 0)
                    {
                        var queriedRules = ResourcePaymentSourceService.Query(st, reg, payNode, grossCost).ToList();
                        Assert(queriedRules.Count == sourceSpecs.Count, $"[{scenarioId}] Expected {sourceSpecs.Count} payment rules, got {queriedRules.Count}");
                        for (int idx = 0; idx < sourceSpecs.Count; idx++)
                        {
                            var spec = sourceSpecs[idx];
                            var rule = queriedRules.Single(r => r.RuleId == spec.ruleId);
                            int units = PaymentResources.Total(spec.alloc);
                            var selItems = spec.useItemCost ? createdMarkerIds[idx].Take(units).ToList() : new List<string>();
                            payNode.Payment.SourceDrafts.Add(new PaymentSourceDraft
                            {
                                PaymentId = payNode.Payment.PaymentId,
                                PaymentGeneration = payNode.Payment.PaymentGeneration,
                                Status = "valid",
                                Rule = rule,
                                Allocation = spec.alloc.Clone(),
                                SelectedItemIds = selItems,
                                BuildIdentity = ResourcePaymentSourceService.BuildIdentity(st, payNode)
                            });
                        }
                    }

                    // 1) 记录真实扣款前余额，调用真实 ResourcePaymentPlanService.TryBuild + Commit
                    var p1Before = st.FindPlayer(1).Resources.Clone();
                    Assert(ResourcePaymentPlanService.TryBuild(st, reg, payNode, out var plan, out string planReason),
                        $"[{scenarioId}] ResourcePaymentPlanService.TryBuild failed: {planReason}");
                    Assert(PaymentResources.Same(plan.FinalCost, expectedFinalCost),
                        $"[{scenarioId}] Plan FinalCost mismatch: got G={plan.FinalCost.GoldVoucher},O={plan.FinalCost.Originium},I={plan.FinalCost.Iron}");

                    bool hasItemTransfer = sourceSpecs.Any(s => s.useItemCost);
                    if (!hasItemTransfer)
                    {
                        var commitStep = ResourcePaymentPlanService.Commit(new EffectExecutionContext(st, payNode, reg, EffectRuntimeLimits.Default), NormalizedValue.CreateString("paid"));
                        Assert(commitStep.PendingOutcome == EffectPendingOutcome.Completed && payNode.Payment.IsCommitted && payNode.Payment.FinalReceipt != null,
                            $"[{scenarioId}] ResourcePaymentPlanService.Commit failed: outcome={commitStep.PendingOutcome}, reason={commitStep.FailureReason}");
                        payNode.Status = testBlockedCommittedWindow ? EffectNodeStatus.Blocked : EffectNodeStatus.Completed;
                    }
                    else
                    {
                        // 物品替代路径：挂接等待中的响应子节点以保持根条件与父支付节点处于真实 Blocked 状态，
                        // 通过真实 EffectTreeExecutor 走 Commit -> 子节点 ExecuteItemCost -> RecordPayment
                        var commitStep = ResourcePaymentPlanService.Commit(new EffectExecutionContext(st, payNode, reg, EffectRuntimeLimits.Default), NormalizedValue.CreateString("paid"));
                        Assert(commitStep.ChildEffects.Count == 1,
                            $"[{scenarioId}] Expected item-cost child effect from Commit, got children={commitStep.ChildEffects.Count}, reason={commitStep.FailureReason}");
                        payNode.FlowStage = commitStep.FlowStage;
                        var childSpec = commitStep.ChildEffects[0];
                        string childId = ResourcePaymentPlanService.MovementId(payNode, payNode.ChildEffectIds.Count);
                        var moveNode = new EffectNodeRuntimeState
                        {
                            EffectId = childId,
                            ParentEffectId = payNode.EffectId,
                            PlayerId = 1,
                            EffectTypeId = childSpec.EffectTypeId,
                            DefinitionVersion = childSpec.DefinitionVersion,
                            Visibility = childSpec.Visibility,
                            NormalizedArguments = childSpec.NormalizedArguments,
                            Status = EffectNodeStatus.Created
                        };
                        payNode.ChildEffectIds.Add(childId);
                        st.EffectRuntime.EffectNodes.Add(moveNode);

                        // 挂接等待中的响应子节点（通过开放真实交互请求阻塞），使父支付节点在 ExecuteItemCost->RecordPayment 后保持真实 Blocked
                        if (testBlockedCommittedWindow)
                        {
                            reg.Register("test.wait.response", ctx =>
                                ctx.Node.FlowStage == "awaiting_response"
                                    ? EffectStepResult.Completed(NormalizedValue.CreateString("responded"))
                                    : EffectStepResult.Continue("awaiting_response").AddInteraction(new EffectInteractionSpec
                                    {
                                        InteractionTypeId = "test.resp",
                                        AnsweringPlayerId = 1,
                                        MinSelections = 1,
                                        MaxSelections = 1,
                                        CandidateIds = { "ok" }
                                    }));
                            var respWaitNode = new EffectNodeRuntimeState
                            {
                                EffectId = "resp-wait-" + scenarioId,
                                ParentEffectId = payNode.EffectId,
                                PlayerId = 1,
                                EffectTypeId = "test.wait.response",
                                Status = EffectNodeStatus.Created
                            };
                            payNode.ChildEffectIds.Add(respWaitNode.EffectId);
                            st.EffectRuntime.EffectNodes.Add(respWaitNode);
                        }

                        // 暂从 EffectRuntime 移除壳条件根节点并解除父引用，仅由真实 EffectTreeExecutor 驱动 payNode/moveNode 完整执行 ExecuteItemCost -> RecordPayment
                        st.EffectRuntime.EffectNodes.Remove(rootNode);
                        payNode.ParentEffectId = string.Empty;
                        var engine = new EffectTreeExecutor(st, reg);
                        Assert(engine.TryAddBlocker(payNode.EffectId, moveNode.EffectId, "child", "wait_item_cost", out _),
                            $"[{scenarioId}] Failed to add child blocker for moveNode");
                        if (testBlockedCommittedWindow)
                        {
                            string respChildId = "resp-wait-" + scenarioId;
                            Assert(engine.TryAddBlocker(payNode.EffectId, respChildId, "child", "wait_response_child", out _),
                                $"[{scenarioId}] Failed to add child blocker for respWaitNode");
                        }
                        var runRes = engine.RunUntilQuiescent();
                        payNode.ParentEffectId = rootNode.EffectId;
                        st.EffectRuntime.EffectNodes.Insert(0, rootNode);
                        Assert(!runRes.Faulted && payNode.Payment.IsCommitted && payNode.Payment.FinalReceipt != null,
                            $"[{scenarioId}] Item-cost Commit/ExecuteItemCost failed: fault={st.EffectRuntime.LastFaultMessage}");
                        if (testBlockedCommittedWindow)
                        {
                            Assert(payNode.Status == EffectNodeStatus.Blocked,
                                $"[{scenarioId}] Expected payNode to remain Blocked while response child interaction is open, got {payNode.Status}");
                        }
                    }

                    // 2) 核心余额恒等校验：支付前余额 - 支付后余额 == FinalReceipt.FinalCost
                    var p1After = st.FindPlayer(1).Resources;
                    var balanceDiff = new ResourceSet
                    {
                        GoldVoucher = p1Before.GoldVoucher - p1After.GoldVoucher,
                        Originium = p1Before.Originium - p1After.Originium,
                        OriginiumShard = p1Before.OriginiumShard - p1After.OriginiumShard,
                        Iron = p1Before.Iron - p1After.Iron,
                        PureOriginium = p1Before.PureOriginium - p1After.PureOriginium
                    };
                    Assert(PaymentResources.Same(balanceDiff, payNode.Payment.FinalReceipt.FinalCost),
                        $"[{scenarioId}] Balance diff must equal FinalReceipt.FinalCost");
                    Assert(payNode.Payment.FinalReceipt.SourceReceiptIds.Count == sourceSpecs.Count,
                        $"[{scenarioId}] FinalReceipt.SourceReceiptIds count mismatch");

                    // 3) 真实投影：付款人可见 PaymentReceipt；其他玩家可见公开节点但 PaymentReceipt 必须为 null
                    var p1View = GameStateViewProjector.Project(st, GameStateViewer.Player(1));
                    var p2View = GameStateViewProjector.Project(st, GameStateViewer.Player(2));
                    Assert(p2View.Effects.Any(e => e.EffectId == payNode.EffectId),
                        $"[{scenarioId}] Public payment node itself must be visible to P2 so privacy check is non-vacuous");
                    Assert(p2View.Effects.All(e => e.PaymentReceipt == null),
                        $"[{scenarioId}] Non-payer P2 must NEVER receive private PaymentReceipt");

                    // 4) AI 对账 + 重复对账 + M-02（Blocked/Ready->真实回答响应->Completed 跃迁仅确认一次）
                    var openRight = new[] { new InteractionView { InteractionId = "right-" + scenarioId, OwnerEffectId = rootNode.EffectId, Status = "open", AnsweringPlayerId = 1 } };
                    var recIntent = new CurrentOperationIntent { OperationId = rootNode.EffectId, RootEffectId = rootNode.EffectId, StartedRound = 3, StartedRevision = p1View.StateRevision };
                    recIntent.ReconcileFromView(p1View, 1, openRight);
                    recIntent.ReconcileFromView(p1View, 1, openRight);
                    Assert(recIntent.ConfirmedReceipts.Count == 1, $"[{scenarioId}] Expected strictly 1 confirmed receipt, got {recIntent.ConfirmedReceipts.Count}");
                    if (testBlockedCommittedWindow)
                    {
                        // 通过真实 EffectTreeExecutor 回答开放的响应交互，使父支付节点沿正常领域流完成为 Completed，再次对账仍严格只有 1 条收据且金额不变
                        st.EffectRuntime.EffectNodes.Remove(rootNode);
                        payNode.ParentEffectId = string.Empty;
                        var openResp = st.EffectRuntime.InteractionRequests.Single(iq => iq.Status == "open" && iq.InteractionTypeId == "test.resp");
                        var resumeEngine = new EffectTreeExecutor(st, reg);
                        Assert(resumeEngine.TrySubmitInteraction(openResp.GetStableInteractionId(), 1, openResp.StateRevision, NormalizedValue.CreateString("ok"), out string respErr),
                            $"[{scenarioId}] TrySubmitInteraction failed: {respErr}");
                        var resumeRes = resumeEngine.RunUntilQuiescent();
                        payNode.ParentEffectId = rootNode.EffectId;
                        st.EffectRuntime.EffectNodes.Insert(0, rootNode);
                        Assert(!resumeRes.Faulted && payNode.Status == EffectNodeStatus.Completed,
                            $"[{scenarioId}] Expected payNode to complete naturally after response answered, got status={payNode.Status}, fault={st.EffectRuntime.LastFaultMessage}");
                        var p1ViewDone = GameStateViewProjector.Project(st, GameStateViewer.Player(1));
                        p1ViewDone.StateRevision = p1View.StateRevision + 1;
                        recIntent.ReconcileFromView(p1ViewDone, 1, openRight);
                        Assert(recIntent.ConfirmedReceipts.Count == 1, $"[{scenarioId}] Transition non-completed->Completed must not duplicate receipt");
                    }

                    var rec = recIntent.ConfirmedReceipts.Single();
                    Assert(rec.HasConfirmedFinalReceipt && !rec.NeedsOfficialReconcile && rec.ReceiptSchemaVersion == ConfirmedPaymentReceipt.CurrentReceiptSchemaVersion,
                        $"[{scenarioId}] Expected official reconciled v2 receipt");
                    Assert(rec.PaidDelta.GoldVoucher == balanceDiff.GoldVoucher &&
                           rec.PaidDelta.Originium == balanceDiff.Originium &&
                           rec.PaidDelta.OriginiumShard == balanceDiff.OriginiumShard &&
                           rec.PaidDelta.Iron == balanceDiff.Iron &&
                           rec.PaidDelta.PureOriginium == balanceDiff.PureOriginium,
                        $"[{scenarioId}] ConfirmedReceipt.PaidDelta must equal actual balance diff");
                    Assert(recIntent.CommittedCost.GoldVoucher == balanceDiff.GoldVoucher &&
                           recIntent.CommittedCost.Originium == balanceDiff.Originium &&
                           recIntent.CommittedCost.OriginiumShard == balanceDiff.OriginiumShard &&
                           recIntent.CommittedCost.Iron == balanceDiff.Iron &&
                           recIntent.CommittedCost.PureOriginium == balanceDiff.PureOriginium,
                        $"[{scenarioId}] CommittedCost must equal actual balance diff");
                    Assert(rec.SubstitutedDelta.GoldVoucher == expectedSubAlloc.GoldVoucher &&
                           rec.SubstitutedDelta.Originium == expectedSubAlloc.Originium &&
                           rec.SubstitutedDelta.Iron == expectedSubAlloc.Iron,
                        $"[{scenarioId}] SubstitutedDelta mismatch");
                    Assert(rec.SubstituteResourceCostDelta.GoldVoucher == expectedSubExtraCost.GoldVoucher &&
                           rec.SubstituteResourceCostDelta.Originium == expectedSubExtraCost.Originium &&
                           rec.SubstituteResourceCostDelta.Iron == expectedSubExtraCost.Iron,
                        $"[{scenarioId}] SubstituteResourceCostDelta mismatch");
                    Assert(rec.UsedSubstitution == expectedUsedSub, $"[{scenarioId}] UsedSubstitution expected {expectedUsedSub}, got {rec.UsedSubstitution}");
                    if (hasItemTransfer)
                    {
                        var expectedItemIds = new List<string>();
                        for (int sIdx = 0; sIdx < sourceSpecs.Count; sIdx++)
                        {
                            if (!sourceSpecs[sIdx].useItemCost) continue;
                            int u = PaymentResources.Total(sourceSpecs[sIdx].alloc);
                            expectedItemIds.AddRange(createdMarkerIds[sIdx].Take(u));
                        }
                        expectedItemIds.Sort(StringComparer.Ordinal);
                        var actualItemIds = rec.ConsumedItemIds.OrderBy(x => x, StringComparer.Ordinal).ToList();
                        Assert(expectedItemIds.SequenceEqual(actualItemIds),
                            $"[{scenarioId}] ConsumedItemIds exact set mismatch: expected=[{string.Join(",", expectedItemIds)}], got=[{string.Join(",", actualItemIds)}]");
                        var supplyZone = st.ItemZones.Zones.Single(z => z.LocalZoneId == "supply" && z.OwnerPlayerId == 1);
                        var sourcePositionIds = payNode.Payment.SourceReceipts
                            .SelectMany(sr => sr.PositionChanges ?? new List<ItemPositionChange>())
                            .Select(ch => ch.ItemId)
                            .OrderBy(x => x, StringComparer.Ordinal)
                            .ToList();
                        Assert(expectedItemIds.SequenceEqual(sourcePositionIds),
                            $"[{scenarioId}] Formal SourceReceipts.PositionChanges item IDs must match consumed items");
                        foreach (string movedId in expectedItemIds)
                        {
                            var itemState = st.ItemZones.Items.Single(it => it.ItemId == movedId);
                            Assert(itemState.ZoneId == supplyZone.ZoneId,
                                $"[{scenarioId}] Consumed item {movedId} must have moved to P1 supply zone ({supplyZone.ZoneId}), got {itemState.ZoneId}");
                        }
                    }

                    // 5) 真实 BotPersistenceState 序列化往返 + M-03/M5-02 旧版 v1 双计存档安全隔离与自动纠正
                    if (testLegacySaveRecovery)
                    {
                        var coord = new BotSeatCoordinator(payTestMapQuery);
                        coord.RegisterBotSeat(1, BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, payTestMapQuery), 77, st.GameId);
                        coord.Seats[1].OperationIntent = recIntent;
                        string v2Json = BotPersistenceState.Serialize(st.GameId, coord);
                        var v2Dto = BotPersistenceState.Deserialize(v2Json);
                        Assert(v2Dto != null && v2Dto.SchemaVersion == BotMatchPersistenceDto.CurrentSchemaVersion, "Expected v2 persistence schema");
                        var rtV2 = new BotSeatRuntime { PlayerId = 1, Policy = coord.Seats[1].Policy };
                        BotPersistenceState.RestoreSeatState(rtV2, v2Dto.Seats[0], p1View.StateRevision, snapshotSchemaVersion: v2Dto.SchemaVersion);
                        rtV2.OperationIntent.ReconcileFromView(p1View, 1, openRight);
                        Assert(rtV2.OperationIntent.ConfirmedReceipts.Count == 1 && rtV2.OperationIntent.CommittedCost.Iron == balanceDiff.Iron,
                            "v2 save round-trip must preserve exact receipt once");

                        // 模拟 f4ea9062 旧版 v1 存档：PaidDelta.Iron 被双计为 2*expected（如 6 而非 3），且无 ReceiptSchemaVersion
                        var legacyDto = JsonConvert.DeserializeObject<BotMatchPersistenceDto>(v2Json);
                        legacyDto.SchemaVersion = 1;
                        var legacyRec = legacyDto.Seats[0].OperationIntent.ConfirmedReceipts[0];
                        legacyRec.ReceiptSchemaVersion = 0;
                        legacyRec.PaidDelta.Iron += expectedSubExtraCost.Iron;
                        legacyDto.Seats[0].OperationIntent.CommittedCost.Iron = legacyRec.PaidDelta.Iron;
                        string legacyJson = JsonConvert.SerializeObject(legacyDto);

                        var loadedLegacy = BotPersistenceState.Deserialize(legacyJson);
                        var rtLegacy = new BotSeatRuntime { PlayerId = 1, Policy = coord.Seats[1].Policy };
                        BotPersistenceState.RestoreSeatState(rtLegacy, loadedLegacy.Seats[0], p1View.StateRevision, snapshotSchemaVersion: loadedLegacy.SchemaVersion);
                        Assert(rtLegacy.OperationIntent.ConfirmedReceipts[0].NeedsOfficialReconcile,
                            "Legacy v1 restored receipt must be flagged NeedsOfficialReconcile=true");

                        // M5-02 & M6-04：真实设置 SourceEffectId=payNode.EffectId (!= RootEffectId)，在原支付子节点从投影消失且修订号推进时：
                        // 1) 必须保留真实操作根 RootEffectId，不得退化覆盖为已消失的支付子节点 ID 或提前 Clear()；
                        // 2) 未核实旧收据不得进入 CommittedCost、HasConfirmedReceiptForNode 返回 false、不参与费用抵扣且标记缺口；
                        // 3) 同根混合收据（1条已核实 + 1条待核实）必须同时抵扣已核实部分并独立保留缺口标记；
                        // 4) 异根候选绝不误享抵扣也不误打缺口标记。
                        rtLegacy.OperationIntent.SourceEffectId = payNode.EffectId;
                        Assert(rtLegacy.OperationIntent.CommittedCost.IsZero() &&
                               !rtLegacy.OperationIntent.HasConfirmedReceiptForNode(rootNode.EffectId, payNode.EffectId),
                            $"Unreconciled legacy v1 receipt must NOT populate CommittedCost or HasConfirmedReceiptForNode, got Iron={rtLegacy.OperationIntent.CommittedCost.Iron}");
                        var missingPayNodeView = new GameStateView
                        {
                            GameId = p1View.GameId, Round = 3, ViewerPlayerId = 1, ViewerRole = GameStateViewerRole.Player, StateRevision = p1View.StateRevision + 1,
                            Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1 } },
                            Effects = new List<EffectNodeView> { new EffectNodeView { EffectId = rootNode.EffectId, EffectTypeId = EffectTypeIds.Condition, PlayerId = 1, Status = EffectNodeStatus.Blocked } }
                        };
                        rtLegacy.OperationIntent.ReconcileFromView(missingPayNodeView, 1, openRight);
                        Assert(rtLegacy.OperationIntent.IsActive &&
                               rtLegacy.OperationIntent.RootEffectId == rootNode.EffectId &&
                               rtLegacy.OperationIntent.ConfirmedReceipts.Count == 1 &&
                               rtLegacy.OperationIntent.ConfirmedReceipts[0].NeedsOfficialReconcile &&
                               !rtLegacy.OperationIntent.TryGetConfirmedPaidForRoot(rootNode.EffectId, out _),
                            $"Missing payNode + revision advance must preserve real RootEffectId={rootNode.EffectId}, got active={rtLegacy.OperationIntent.IsActive}, root={rtLegacy.OperationIntent.RootEffectId}");
                        var legacyObs = new BotObservation { View = missingPayNodeView, SeatPlayerId = 1, Round = 3, OpenRequests = new List<InteractionView>(openRight) };
                        var legacyCand = new BotCandidate
                        {
                            CandidateId = "choice:right_legacy",
                            RequestId = openRight[0].InteractionId,
                            Category = "effect.choice",
                            KnownCost = new AssetDelta { Iron = 6 },
                            EffectSummary = new CandidateEffectSummary { SourceCategory = "effect_choice", SelfDelta = new AssetDelta { Iron = -6, Score = 1 } }
                        };
                        var tacLegacy = (TacticalDecisionService)coord.Seats[1].Policy;
                        var bdWithoutIntent = tacLegacy.ScoreCandidate(legacyObs, legacyCand, null, null, null);
                        var bdWithUnreconciled = tacLegacy.ScoreCandidate(legacyObs, legacyCand, null, null, rtLegacy.OperationIntent);
                        Assert(Math.Abs(bdWithUnreconciled.FinalScore - bdWithoutIntent.FinalScore) < 1e-6 &&
                               !bdWithUnreconciled.Sources.Contains("intent:exclude_confirmed_paid_receipt") &&
                               bdWithUnreconciled.Sources.Contains("intent:legacy_receipt_unreconciled_gap"),
                            $"Unreconciled v1 receipt must NOT discount candidate cost and must tag gap: noIntent={bdWithoutIntent.FinalScore:F3}, got={bdWithUnreconciled.FinalScore:F3}, src=[{string.Join(",", bdWithUnreconciled.Sources)}]");

                        // M6-04 混合收据：同一根下同时存在 1 条已核实收据（2铁）和 1 条待核实 v1 收据，必须既抵扣已核实部分又保留缺口标记
                        var mixedIntent = JsonConvert.DeserializeObject<CurrentOperationIntent>(JsonConvert.SerializeObject(rtLegacy.OperationIntent));
                        mixedIntent.ConfirmedReceipts.Add(new ConfirmedPaymentReceipt
                        {
                            ReceiptId = "verified-partial-receipt",
                            RootEffectId = rootNode.EffectId,
                            OperationScopeEffectId = rootNode.EffectId,
                            NodeEffectId = "pay-verified-step",
                            PayerPlayerId = 1,
                            PaidDelta = new AssetDelta { Iron = 2 },
                            HasConfirmedFinalReceipt = true,
                            NeedsOfficialReconcile = false,
                            ReceiptSchemaVersion = ConfirmedPaymentReceipt.CurrentReceiptSchemaVersion
                        });
                        var bdMixed = tacLegacy.ScoreCandidate(legacyObs, legacyCand, null, null, mixedIntent);
                        Assert(bdMixed.FinalScore > bdWithoutIntent.FinalScore + 1e-6 &&
                               bdMixed.Sources.Contains("intent:exclude_confirmed_paid_receipt") &&
                               bdMixed.Sources.Contains("intent:legacy_receipt_unreconciled_gap"),
                            $"Mixed receipts on same root must both apply verified discount AND emit legacy gap tag: base={bdWithoutIntent.FinalScore:F3}, mixed={bdMixed.FinalScore:F3}, src=[{string.Join(",", bdMixed.Sources)}]");

                        // M6-04 异根隔离：另一独立根操作下的候选既不可抵扣也不可误打缺口标签
                        var otherRootReq = new InteractionView { InteractionId = "other-root-req", OwnerEffectId = "other-cond-root", Status = "open", AnsweringPlayerId = 1 };
                        var otherRootObs = new BotObservation { View = missingPayNodeView, SeatPlayerId = 1, Round = 3, OpenRequests = new List<InteractionView> { otherRootReq } };
                        var otherRootCand = new BotCandidate
                        {
                            CandidateId = "choice:other_root",
                            RequestId = otherRootReq.InteractionId,
                            Category = "effect.choice",
                            KnownCost = new AssetDelta { Iron = 6 },
                            EffectSummary = new CandidateEffectSummary { SourceCategory = "effect_choice", SelfDelta = new AssetDelta { Iron = -6, Score = 1 } }
                        };
                        var bdOtherRoot = tacLegacy.ScoreCandidate(otherRootObs, otherRootCand, null, null, mixedIntent);
                        Assert(Math.Abs(bdOtherRoot.FinalScore - bdWithoutIntent.FinalScore) < 1e-6 &&
                               !bdOtherRoot.Sources.Contains("intent:exclude_confirmed_paid_receipt") &&
                               !bdOtherRoot.Sources.Contains("intent:legacy_receipt_unreconciled_gap"),
                            $"Different root candidate must get neither discount nor gap tag: src=[{string.Join(",", bdOtherRoot.Sources)}]");

                        // M7-04：无 openRequest（或 openRequest 无归属节点）时，无 RequestId/SourceId 证据的独立动作（如 build_facility）
                        // 与不匹配 RequestId 的候选绝不可误落回 this.RootEffectId 获取实付抵扣或遗留缺口标签
                        var noOpenReqObs = new BotObservation { View = missingPayNodeView, SeatPlayerId = 1, Round = 3, OpenRequests = new List<InteractionView>() };
                        var indepBuildCand = new BotCandidate
                        {
                            CandidateId = "build_facility:indep_iron",
                            Category = "build_facility",
                            SourceId = "fac_card_unrelated_def",
                            KnownCost = new AssetDelta { Iron = 6 },
                            EffectSummary = new CandidateEffectSummary { SourceCategory = "build_facility", SelfDelta = new AssetDelta { Iron = -6, Score = 1 } }
                        };
                        Assert(!mixedIntent.TryGetApplicableConfirmedPaid(missingPayNodeView, 1, indepBuildCand, null, out _) &&
                               !mixedIntent.HasApplicableUnreconciledLegacyReceipts(missingPayNodeView, 1, indepBuildCand, null),
                            "Independent build_facility candidate without openRequest or effect linkage must NOT match CurrentOperationIntent");
                        var bdIndepBase = tacLegacy.ScoreCandidate(noOpenReqObs, indepBuildCand, null, null, null);
                        var bdIndepWithIntent = tacLegacy.ScoreCandidate(noOpenReqObs, indepBuildCand, null, null, mixedIntent);
                        Assert(Math.Abs(bdIndepWithIntent.FinalScore - bdIndepBase.FinalScore) < 1e-6 &&
                               !bdIndepWithIntent.Sources.Contains("intent:exclude_confirmed_paid_receipt") &&
                               !bdIndepWithIntent.Sources.Contains("intent:legacy_receipt_unreconciled_gap"),
                            $"Independent build_facility must get neither discount nor gap tag: base={bdIndepBase.FinalScore:F3}, withIntent={bdIndepWithIntent.FinalScore:F3}, src=[{string.Join(",", bdIndepWithIntent.Sources)}]");

                        var unmatchedReqCand = new BotCandidate
                        {
                            CandidateId = "choice:unmatched_req",
                            RequestId = "req-completely-other",
                            Category = "effect.choice",
                            KnownCost = new AssetDelta { Iron = 6 },
                            EffectSummary = new CandidateEffectSummary { SourceCategory = "effect_choice", SelfDelta = new AssetDelta { Iron = -6, Score = 1 } }
                        };
                        Assert(!mixedIntent.TryGetApplicableConfirmedPaid(missingPayNodeView, 1, unmatchedReqCand, null, out _) &&
                               !mixedIntent.HasApplicableUnreconciledLegacyReceipts(missingPayNodeView, 1, unmatchedReqCand, null),
                            "Candidate with unmatched RequestId and no openRequest must NOT match CurrentOperationIntent");

                        mixedIntent.RequestId = "req-linked-step";
                        var linkedStepCand = new BotCandidate
                        {
                            CandidateId = "choice:linked_step",
                            RequestId = "req-linked-step",
                            Category = "effect.choice",
                            KnownCost = new AssetDelta { Iron = 6 },
                            EffectSummary = new CandidateEffectSummary { SourceCategory = "effect_choice", SelfDelta = new AssetDelta { Iron = -6, Score = 1 } }
                        };
                        Assert(mixedIntent.TryGetApplicableConfirmedPaid(missingPayNodeView, 1, linkedStepCand, null, out var linkedPaid) &&
                               linkedPaid.Iron == 2 &&
                               mixedIntent.HasApplicableUnreconciledLegacyReceipts(missingPayNodeView, 1, linkedStepCand, null),
                            "Candidate explicitly linked by matching RequestId must still resolve verified discount and unreconciled gap");

                        // m7-02：BotSeatCoordinator 诊断字段 ConfirmedSteps 必须过滤 NeedsOfficialReconcile=true 的待核实旧收据
                        var diagSession = CreateStandardSession(202607);
                        int diagSeat = diagSession.Session.State.CurrentPlayerId > 0 ? diagSession.Session.State.CurrentPlayerId : 1;
                        var diagView = diagSession.Session.ProjectFor(GameStateViewer.Player(diagSeat));
                        var coordDiag = new BotSeatCoordinator(diagSession.MapQuery, diagSession.ActiveCatalog.ContentDefinitions, effectRegistry: diagSession.EffectRegistry);
                        coordDiag.RegisterBotSeat(diagSeat, Program.CreatePolicy("hard", diagSession.MapQuery), 79, diagView.GameId);
                        string unreconciledId = rtLegacy.OperationIntent.ConfirmedReceipts[0].ReceiptId;
                        Assert(coordDiag.TryPrepareDecision(diagView, diagSeat, out var diagPrep, out string diagSkip,
                               beforeDecision: (rt, _) =>
                               {
                                   rt.OperationIntent = JsonConvert.DeserializeObject<CurrentOperationIntent>(JsonConvert.SerializeObject(mixedIntent));
                               }),
                            $"Expected diagnostic TryPrepareDecision to succeed on fresh session, skip={diagSkip}");
                        Assert(diagPrep?.Decision?.Diagnostic?.ConfirmedSteps != null &&
                               diagPrep.Decision.Diagnostic.ConfirmedSteps.Contains("verified-partial-receipt") &&
                               !diagPrep.Decision.Diagnostic.ConfirmedSteps.Contains(unreconciledId),
                            $"Diagnostic ConfirmedSteps must include verified receipt and exclude unreconciled legacy receipt: [{string.Join(",", diagPrep?.Decision?.Diagnostic?.ConfirmedSteps ?? new List<string>())}]");

                        // 首次可见正式投影对账后，必须幂等纠正旧存档的双计实付并清除 NeedsOfficialReconcile，且仅留 1 条收据
                        rtLegacy.OperationIntent.ReconcileFromView(p1View, 1, openRight);
                        Assert(rtLegacy.OperationIntent.ConfirmedReceipts.Count == 1 &&
                               !rtLegacy.OperationIntent.ConfirmedReceipts[0].NeedsOfficialReconcile &&
                               rtLegacy.OperationIntent.HasConfirmedReceiptForNode(rootNode.EffectId, payNode.EffectId) &&
                               rtLegacy.OperationIntent.ConfirmedReceipts[0].PaidDelta.Iron == balanceDiff.Iron &&
                               rtLegacy.OperationIntent.CommittedCost.Iron == balanceDiff.Iron,
                            $"Legacy v1 double-counted receipt must be reconciled back to actual Iron={balanceDiff.Iron}, got {rtLegacy.OperationIntent.CommittedCost.Iron}");
                    }
                }

                // 场景 1：固定费无替代（gross=3金 => final=3金）
                RunRealPaymentScenario(
                    "fixed_no_sub",
                    new ResourcePaymentDemandState { ProtocolVersion = 1, Mode = "fixed", FixedCost = new ResourceSet { GoldVoucher = 3 } },
                    new ResourceSet(),
                    new ResourceSet { GoldVoucher = 3 },
                    new List<(string, ResourceSet, int, ResourceSet, bool)>(),
                    new ResourceSet { GoldVoucher = 3 },
                    new ResourceSet(),
                    new ResourceSet(),
                    expectedUsedSub: false);

                // 场景 2：弹性合计费无替代（Mode=total, TotalCount=2, SelectedAllocation=2铁 => Substituted=0, UsedSub=false）
                RunRealPaymentScenario(
                    "flex_total_no_sub",
                    new ResourcePaymentDemandState { ProtocolVersion = 1, Mode = "total", TotalCount = 2, AllowedResourceTypes = new List<ResourceType> { ResourceType.Originium, ResourceType.Iron } },
                    new ResourceSet { Iron = 2 },
                    new ResourceSet { Iron = 2 },
                    new List<(string, ResourceSet, int, ResourceSet, bool)>(),
                    new ResourceSet { Iron = 2 },
                    new ResourceSet(),
                    new ResourceSet(),
                    expectedUsedSub: false);

                // 场景 3：部分替代 + 按单位付额外资源（3金替代1金，单位成本1铁 => final=2金+1铁）
                RunRealPaymentScenario(
                    "partial_sub_unit_cost",
                    new ResourcePaymentDemandState { ProtocolVersion = 1, Mode = "fixed", FixedCost = new ResourceSet { GoldVoucher = 3 } },
                    new ResourceSet(),
                    new ResourceSet { GoldVoucher = 3 },
                    new List<(string, ResourceSet, int, ResourceSet, bool)>
                    {
                        ("sub_iron_1", new ResourceSet { Iron = 1 }, 3, new ResourceSet { GoldVoucher = 1 }, false)
                    },
                    new ResourceSet { GoldVoucher = 2, Iron = 1 },
                    new ResourceSet { GoldVoucher = 1 },
                    new ResourceSet { Iron = 1 },
                    expectedUsedSub: true);

                // 场景 4：全额替代且最终资源实付为 0（3金全部由免费源替代 => final 全 0，区分实付 0 与缺证据）
                RunRealPaymentScenario(
                    "full_sub_zero_final",
                    new ResourcePaymentDemandState { ProtocolVersion = 1, Mode = "fixed", FixedCost = new ResourceSet { GoldVoucher = 3 } },
                    new ResourceSet(),
                    new ResourceSet { GoldVoucher = 3 },
                    new List<(string, ResourceSet, int, ResourceSet, bool)>
                    {
                        ("sub_free_3", new ResourceSet(), 3, new ResourceSet { GoldVoucher = 3 }, false)
                    },
                    new ResourceSet(),
                    new ResourceSet { GoldVoucher = 3 },
                    new ResourceSet(),
                    expectedUsedSub: true);

                // 场景 5：全额替代 + 按单位缩放额外资源（3金全替代，单位成本1铁 => final=3铁，严禁双计成6铁）+ M-03 旧存档双计纠正
                RunRealPaymentScenario(
                    "full_sub_unit_scaled",
                    new ResourcePaymentDemandState { ProtocolVersion = 1, Mode = "fixed", FixedCost = new ResourceSet { GoldVoucher = 3 } },
                    new ResourceSet(),
                    new ResourceSet { GoldVoucher = 3 },
                    new List<(string, ResourceSet, int, ResourceSet, bool)>
                    {
                        ("sub_iron_3", new ResourceSet { Iron = 1 }, 3, new ResourceSet { GoldVoucher = 3 }, false)
                    },
                    new ResourceSet { Iron = 3 },
                    new ResourceSet { GoldVoucher = 3 },
                    new ResourceSet { Iron = 3 },
                    expectedUsedSub: true,
                    testLegacySaveRecovery: true);

                // 场景 6：多来源替代 + 真实物品移动 + M-02 提交后父节点 Blocked 期间立即确认、完成后不重复
                RunRealPaymentScenario(
                    "multi_source_item_blocked",
                    new ResourcePaymentDemandState { ProtocolVersion = 1, Mode = "fixed", FixedCost = new ResourceSet { GoldVoucher = 3 } },
                    new ResourceSet(),
                    new ResourceSet { GoldVoucher = 3 },
                    new List<(string, ResourceSet, int, ResourceSet, bool)>
                    {
                        ("sub_s1", new ResourceSet { Iron = 1 }, 2, new ResourceSet { GoldVoucher = 1 }, false),
                        ("sub_s2_item", new ResourceSet { Originium = 1 }, 2, new ResourceSet { GoldVoucher = 2 }, true)
                    },
                    new ResourceSet { Iron = 1, Originium = 2 },
                    new ResourceSet { GoldVoucher = 3 },
                    new ResourceSet { Iron = 1, Originium = 2 },
                    expectedUsedSub: true,
                    testBlockedCommittedWindow: true);
            }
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
            void EnsureStylesInSupply(GameStateView v, params string[] ids)
            {
                if (v.Decks.PublicCityStyleSupplyIds == null)
                    v.Decks.PublicCityStyleSupplyIds = new List<string>();
                foreach (var sid in ids)
                {
                    if (!v.Decks.PublicCityStyleSupplyIds.Contains(sid))
                        v.Decks.PublicCityStyleSupplyIds.Add(sid);
                }
            }
            EnsureStylesInSupply(view, styles);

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

            // 正式决策路径接入验证：两样式争用同一设施时，EvaluateMutuallyExclusiveStyleChoices 与 ActiveGoals 实际驱动排序且战略分只进一次
            var formalPolicy = (TacticalDecisionService)Program.CreatePolicy("hard", session.MapQuery);
            view.Phase = GamePhase.ActionRound1;
            view.Interactions.Clear();
            var formalObsR5 = BotObservationBuilder.Build(view, 1);
            formalObsR5.PublicDefinitions = defs;
            var sCtx = new StrategicContext
            {
                SeatPlayerId = 1,
                PrimaryStyleDirection = new StyleDirectionPlan { CityStyleId = "city_style_material_relay_station" },
                ActiveGoals = new List<StrategicGoalHypothesis>
                {
                    new StrategicGoalHypothesis
                    {
                        GoalKey = "goal:style:city_style_material_relay_station",
                        Category = "city_style",
                        DefinitionId = "city_style_material_relay_station",
                        FinalTargetCount = 1,
                        CompletedCount = 0,
                        LatestUsefulRound = 8,
                        IsFeasible = true,
                        ExpectedMarginalValue = 20.0
                    },
                    new StrategicGoalHypothesis
                    {
                        GoalKey = "goal:style:city_style_core_commercial_area",
                        Category = "city_style",
                        DefinitionId = "city_style_core_commercial_area",
                        FinalTargetCount = 1,
                        CompletedCount = 0,
                        LatestUsefulRound = 8,
                        IsFeasible = true,
                        ExpectedMarginalValue = 36.0
                    }
                }
            };
            var declSmall = new BotCandidate
            {
                CandidateId = "declare_style:city_style_material_relay_station",
                Category = "declare_city_style",
                CommandKind = GameCommandKind.DeclareCityStyle,
                TargetId = "city_style_material_relay_station",
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "declare_city_style",
                    CityStyleId = "city_style_material_relay_station",
                    SelfDelta = new AssetDelta { Score = 2 }
                }
            };
            var bdR5 = formalPolicy.ScoreCandidate(formalObsR5, declSmall, sCtx, null, null);
            int styleGoalTags = bdR5.Sources.Count(s => s.StartsWith("strategic:active_goal:", StringComparison.Ordinal) || s == "strategic:primary_style");
            Assert(styleGoalTags == 1,
                $"Strategic style goal bonus must enter total score strictly once, got tags=[{string.Join(",", bdR5.Sources)}]");

            // R8 Cleanup（无补建机会）下，不可达未成型高分样式不得产生机会成本罚分
            var viewR8 = session.Session.ProjectFor(GameStateViewer.Player(1));
            viewR8.Round = 8;
            viewR8.MaxRounds = 8;
            viewR8.Phase = GamePhase.Cleanup;
            viewR8.Interactions.Clear();
            viewR8.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
            viewR8.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 0 });
            viewR8.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 1 });
            viewR8.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facYellow, CityBoardSlotIndex = 4 });
            var selfR8 = viewR8.Players.Single(p => p.PlayerId == 1);
            selfR8.ActedMainActionThisTurn = true;
            selfR8.RemainingMainActionsThisTurn = 0;
            var formalObsR8 = BotObservationBuilder.Build(viewR8, 1);
            formalObsR8.PublicDefinitions = defs;
            var bdR8 = formalPolicy.ScoreCandidate(formalObsR8, declSmall, sCtx, null, null);
            Assert(!bdR8.Sources.Any(s => s.StartsWith("style_exclusivity:foregone:city_style_core_commercial_area", StringComparison.Ordinal)),
                $"Unreachable incomplete style at R8 Cleanup must not incur foregone penalty, got [{string.Join(",", bdR8.Sources)}]");

            // 复审反例 1：修正真实布局（蓝0、蓝1、红2、黄4），确保核心商业区(0,1,2)与物资中继站(1,4)均 ImmediateReady 且争用槽位 1 同一实例，
            // 分别测试无编号(hasId=false)与带唯一 ContentInstanceId(hasId=true)——两者均不得双用 fac-1，精确损失 24 与 36，剩余可达集均为空！
            string facRed = defs.Facilities.First(f => string.Equals(f.Color, "red", StringComparison.OrdinalIgnoreCase)).FacilityId;
            foreach (bool hasId in new[] { false, true })
            {
                var shareView = session.Session.ProjectFor(GameStateViewer.Player(1));
                EnsureStylesInSupply(shareView, styles);
                shareView.Round = 8;
                shareView.MaxRounds = 8;
                shareView.Phase = GamePhase.Cleanup;
                shareView.Interactions.Clear();
                var shareSelf = shareView.Players.Single(p => p.PlayerId == 1);
                shareSelf.ActedMainActionThisTurn = true;
                shareSelf.RemainingMainActionsThisTurn = 0;
                shareView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                foreach (int slot in new[] { 0, 1, 2, 4 })
                {
                    string fid = slot <= 1 ? facBlue : (slot == 2 ? facRed : facYellow);
                    shareView.Map.Facilities.Add(new FacilityPlacementView
                    {
                        PlayerId = 1,
                        FacilityCardId = fid,
                        CityBoardSlotIndex = slot,
                        ContentInstanceId = hasId ? $"fac-{slot}" : string.Empty
                    });
                }
                var shareRes = eval.EvaluateMutuallyExclusiveStyleChoices(shareView, 1, styles, 12.0, 0, 8.0, defs);
                var coreShare = shareRes.Single(x => x.StyleId == "city_style_core_commercial_area");
                var relayShare = shareRes.Single(x => x.StyleId == "city_style_material_relay_station");
                Assert(coreShare.ImmediateReady && relayShare.ImmediateReady,
                    $"Both styles must be ImmediateReady on [0:B,1:B,2:R,4:Y] (hasId={hasId}): core={coreShare.ImmediateReady}, relay={relayShare.ImmediateReady}");
                Assert(coreShare.ConsumedSlots.Contains(1) && relayShare.ConsumedSlots.Contains(1),
                    $"Both styles must share slot 1 (hasId={hasId})");
                if (hasId)
                {
                    Assert(coreShare.ConsumedInstanceIds.Contains("fac-1") && relayShare.ConsumedInstanceIds.Contains("fac-1"),
                        "Both styles must record shared instance fac-1 in ConsumedInstanceIds");
                }
                Assert(Math.Abs(coreShare.ForegoneAlternativeValue - 24.0) < 1e-6 && coreShare.RemainingReachableStyleIds.Count == 0,
                    $"Declaring core(3VP) must forfeit relay(24) with 0 remaining (hasId={hasId}), got loss={coreShare.ForegoneAlternativeValue}, rem=[{string.Join(",", coreShare.RemainingReachableStyleIds)}]");
                Assert(Math.Abs(relayShare.ForegoneAlternativeValue - 36.0) < 1e-6 && relayShare.RemainingReachableStyleIds.Count == 0,
                    $"Declaring relay(2VP) must forfeit core(36) with 0 remaining (hasId={hasId}), got loss={relayShare.ForegoneAlternativeValue}, rem=[{string.Join(",", relayShare.RemainingReachableStyleIds)}]");

                // 正式决策 SelectDecision 验证：带唯一实例编号时必须选中高分核心商业区，且低分中继站明细包含明确放弃损失
                var bothReadyObs = BotObservationBuilder.Build(shareView, 1);
                bothReadyObs.PublicDefinitions = defs;
                var declCore = new BotCandidate
                {
                    CandidateId = "declare_style:city_style_core_commercial_area",
                    Category = "declare_city_style",
                    CommandKind = GameCommandKind.DeclareCityStyle,
                    TargetId = "city_style_core_commercial_area",
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "declare_city_style",
                        CityStyleId = "city_style_core_commercial_area",
                        SelfDelta = new AssetDelta { Score = 3 }
                    }
                };
                var formalChoice = formalPolicy.SelectDecision(bothReadyObs, new[] { declSmall, declCore }, sCtx, null, null, new Random(1));
                Assert(formalChoice.SelectedCandidateId == declCore.CandidateId,
                    $"Formal SelectDecision must pick core(3VP) over relay(2VP) sharing fac-1 (hasId={hasId}), got {formalChoice.SelectedCandidateId}");
            }

            // 对照 1：提供独立替代设施（额外在槽位 3 放蓝、槽位 6 放黄），宣告核心商业区(0,1,2)后物资中继站仍可经(3,6)独立宣告，损失必须为 0！
            var altView = session.Session.ProjectFor(GameStateViewer.Player(1));
            EnsureStylesInSupply(altView, styles);
            altView.Round = 8; altView.MaxRounds = 8; altView.Phase = GamePhase.Cleanup;
            altView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
            foreach (var (slot, fid) in new[] { (0, facBlue), (1, facBlue), (2, facRed), (4, facYellow), (3, facBlue), (6, facYellow) })
            {
                altView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = fid, CityBoardSlotIndex = slot, ContentInstanceId = $"alt-fac-{slot}" });
            }
            var altRes = eval.EvaluateMutuallyExclusiveStyleChoices(altView, 1, styles, 12.0, 0, 8.0, defs);
            var coreWithAlt = altRes.Single(x => x.StyleId == "city_style_core_commercial_area");
            Assert(Math.Abs(coreWithAlt.ForegoneAlternativeValue) < 1e-6 &&
                   coreWithAlt.RemainingReachableStyleIds.Contains("city_style_material_relay_station"),
                $"Independent alternative facilities (3,6) must keep relay reachable with 0 foregone loss, got loss={coreWithAlt.ForegoneAlternativeValue}, rem=[{string.Join(",", coreWithAlt.RemainingReachableStyleIds)}]");

            // 对照 1b：合法重复宣告（物资中继站 MaxDeclarationsPerPlayer > 1），两套独立蓝+黄配对(1,4)与(3,6)下宣告一次后自身仍留在可达集合
            var relayWithAlt = altRes.Single(x => x.StyleId == "city_style_material_relay_station");
            Assert(relayWithAlt.ImmediateReady && relayWithAlt.RemainingReachableStyleIds.Contains("city_style_material_relay_station"),
                $"Repeatable style with second disjoint pair must remain reachable after 1st declaration, got rem=[{string.Join(",", relayWithAlt.RemainingReachableStyleIds)}]");

            // M6-05 反向替代选槽一致性：当候选构建器为保护核心商业区 (0,1,2) 而实际选择非重叠槽位 (3,6) 宣告物资中继站时，
            // 互斥估值必须严格使用实际采用的 (3,6) 构造消耗后状态（核心商业区保持 0 机会损失）；而采用冲突槽 (1,4) 时才计入对核心商业区的正损失！
            var explicitDisjoint = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal)
            {
                ["city_style_material_relay_station"] = new[] { 3, 6 }
            };
            var relayDisjointRes = eval.EvaluateMutuallyExclusiveStyleChoices(altView, 1, styles, 12.0, 0, 8.0, defs, allowOverlay: false, explicitMatchedSlotsByStyleId: explicitDisjoint);
            var relayDisjointEval = relayDisjointRes.Single(x => x.StyleId == "city_style_material_relay_station");
            Assert(relayDisjointEval.ImmediateReady &&
                   relayDisjointEval.ConsumedSlots.OrderBy(x => x).SequenceEqual(new[] { 3, 6 }) &&
                   relayDisjointEval.ConsumedInstanceIds.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { "alt-fac-3", "alt-fac-6" }) &&
                   Math.Abs(relayDisjointEval.ForegoneAlternativeValue) < 1e-6 &&
                   relayDisjointEval.RemainingReachableStyleIds.Contains("city_style_core_commercial_area"),
                $"Explicit non-conflicting slots (3,6) must preserve Core Commercial with 0 loss, got slots=[{string.Join(",", relayDisjointEval.ConsumedSlots)}], loss={relayDisjointEval.ForegoneAlternativeValue}");

            var explicitConflicting = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal)
            {
                ["city_style_material_relay_station"] = new[] { 1, 4 }
            };
            var relayConflictRes = eval.EvaluateMutuallyExclusiveStyleChoices(altView, 1, styles, 12.0, 0, 8.0, defs, allowOverlay: false, explicitMatchedSlotsByStyleId: explicitConflicting);
            var relayConflictEval = relayConflictRes.Single(x => x.StyleId == "city_style_material_relay_station");
            Assert(relayConflictEval.ImmediateReady &&
                   relayConflictEval.ConsumedSlots.OrderBy(x => x).SequenceEqual(new[] { 1, 4 }) &&
                   relayConflictEval.ForegoneAlternativeStyleId == "city_style_core_commercial_area" &&
                   relayConflictEval.ForegoneAlternativeValue > 10.0,
                $"Explicit conflicting slots (1,4) must report positive foregone loss on Core Commercial, got foregone={relayConflictEval.ForegoneAlternativeStyleId}:{relayConflictEval.ForegoneAlternativeValue}");

            // m7-03：显式槽位负例——数量不足 [0]、颜色/几何非法 [0,1,4]、重复槽位 [1,1] 必须经官方 MatchSelected 拒绝并标记不可立即宣告，严禁静默回退默认 Match()
            foreach (var invalidSlots in new[] { new[] { 0 }, new[] { 0, 1, 4 } })
            {
                var invMap = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal)
                {
                    ["city_style_core_commercial_area"] = invalidSlots
                };
                var invRes = eval.EvaluateMutuallyExclusiveStyleChoices(altView, 1, styles, 12.0, 0, 8.0, defs, allowOverlay: false, explicitMatchedSlotsByStyleId: invMap);
                var invCore = invRes.Single(x => x.StyleId == "city_style_core_commercial_area");
                Assert(!invCore.ImmediateReady && invCore.RequiresUnavailableBuild,
                    $"Invalid explicit slots [{string.Join(",", invalidSlots)}] for Core Commercial must NOT fall back to default match, got ready={invCore.ImmediateReady}");
            }
            var dupRelayMap = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal)
            {
                ["city_style_material_relay_station"] = new[] { 1, 1 }
            };
            var dupRelayEval = eval.EvaluateMutuallyExclusiveStyleChoices(altView, 1, styles, 12.0, 0, 8.0, defs, allowOverlay: false, explicitMatchedSlotsByStyleId: dupRelayMap)
                .Single(x => x.StyleId == "city_style_material_relay_station");
            Assert(!dupRelayEval.ImmediateReady && dupRelayEval.RequiresUnavailableBuild,
                $"Duplicate explicit slots [1,1] for Material Relay must be rejected by MatchSelected, got ready={dupRelayEval.ImmediateReady}");

            // m7-03 / m8-02：TacticalDecisionService 遇到显式空白/null/含非法 token/有效前缀加非法尾项/重复槽位的 usedCityBoardSlotIndexes
            // 均必须拒绝而不静默回退到默认冲突槽位 (1,4)
            var altObs = BotObservationBuilder.Build(altView, 1);
            altObs.PublicDefinitions = defs;
            foreach (string badCsv in new[] { null, "", "   ", "1,bad", "1,4,bad", "1,1" })
            {
                var malformedSlotCand = new BotCandidate
                {
                    CandidateId = "declare_style:relay_malformed_slots",
                    Category = "declare_city_style",
                    CommandKind = GameCommandKind.DeclareCityStyle,
                    TargetId = "city_style_material_relay_station",
                    Command = new GameCommand
                    {
                        Kind = GameCommandKind.DeclareCityStyle,
                        PlayerId = 1,
                        Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["cityStyleId"] = "city_style_material_relay_station",
                            ["usedCityBoardSlotIndexes"] = badCsv
                        }
                    },
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "declare_city_style",
                        CityStyleId = "city_style_material_relay_station",
                        SelfDelta = new AssetDelta { Score = 2 }
                    }
                };
                var bdMalformedSlots = formalPolicy.ScoreCandidate(altObs, malformedSlotCand, sCtx, null, null);
                Assert(!bdMalformedSlots.Sources.Any(s => s.StartsWith("style_exclusivity:foregone:", StringComparison.Ordinal)),
                    $"Malformed/blank usedCityBoardSlotIndexes='{badCsv ?? "<null>"}' must NOT silently fall back to default conflicting match, got [{string.Join(",", bdMalformedSlots.Sources)}]");
            }

            // 对照 2：叠放换顶——在槽位 1 蓝设施上叠放红设施，底层蓝不再参与匹配：
            // 需(蓝,蓝,红)的核心商业区失去匹配(ImmediateReady=false)，而支持(蓝/红+黄)的物资中继站改用顶层 st-1-top 匹配且损失归 0
            var stackView = session.Session.ProjectFor(GameStateViewer.Player(1));
            EnsureStylesInSupply(stackView, styles);
            stackView.Round = 8; stackView.MaxRounds = 8; stackView.Phase = GamePhase.Cleanup;
            stackView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
            stackView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 0, ContentInstanceId = "st-0" });
            stackView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 1, ContentInstanceId = "st-1-bottom" });
            stackView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facRed, CityBoardSlotIndex = 1, ContentInstanceId = "st-1-top" });
            stackView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facRed, CityBoardSlotIndex = 2, ContentInstanceId = "st-2" });
            stackView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facYellow, CityBoardSlotIndex = 4, ContentInstanceId = "st-4" });
            var stackRes = eval.EvaluateMutuallyExclusiveStyleChoices(stackView, 1, styles, 12.0, 0, 8.0, defs);
            var stackCore = stackRes.Single(x => x.StyleId == "city_style_core_commercial_area");
            var stackRelay = stackRes.Single(x => x.StyleId == "city_style_material_relay_station");
            Assert(!stackCore.ImmediateReady && stackRelay.ImmediateReady &&
                   stackRelay.ConsumedInstanceIds.Contains("st-1-top") && !stackRelay.ConsumedInstanceIds.Contains("st-1-bottom") &&
                   Math.Abs(stackRelay.ForegoneAlternativeValue) < 1e-6,
                $"Overlay red on slot 1 must hide st-1-bottom (core ready={stackCore.ImmediateReady}) and match relay via st-1-top (consumed=[{string.Join(",", stackRelay.ConsumedInstanceIds)}], loss={stackRelay.ForegoneAlternativeValue})");

            // 第三轮反例 4：尚可补建 1 次时（R5 AR1，槽位 0:B、1:B、4:Y），宣告物资中继站消耗槽 1/4 后，
            // 无论无编号还是带唯一 ContentInstanceId，未来补建推演均不得复用 fac-1，核心商业区均不可达、损失严格为 28（3*12-8）！
            foreach (bool hasId in new[] { false, true })
            {
                var build1View = session.Session.ProjectFor(GameStateViewer.Player(1));
                EnsureStylesInSupply(build1View, styles);
                build1View.Round = 5;
                build1View.MaxRounds = 8;
                build1View.Phase = GamePhase.ActionRound1;
                build1View.Interactions.Clear();
                var b1Self = build1View.Players.Single(p => p.PlayerId == 1);
                b1Self.ActedMainActionThisTurn = false;
                b1Self.RemainingMainActionsThisTurn = 1;
                build1View.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                foreach (int slot in new[] { 0, 1, 4 })
                {
                    string fid = slot <= 1 ? facBlue : facYellow;
                    build1View.Map.Facilities.Add(new FacilityPlacementView
                    {
                        PlayerId = 1,
                        FacilityCardId = fid,
                        CityBoardSlotIndex = slot,
                        ContentInstanceId = hasId ? $"fac-{slot}" : string.Empty
                    });
                }
                var b1Relay = eval.EvaluateMutuallyExclusiveStyleChoices(build1View, 1, styles, 12.0, 1, 8.0, defs)
                    .Single(x => x.StyleId == "city_style_material_relay_station");
                Assert(Math.Abs(b1Relay.ForegoneAlternativeValue - 28.0) < 1e-6 &&
                       !b1Relay.RemainingReachableStyleIds.Contains("city_style_core_commercial_area"),
                    $"With 1 remaining build (hasId={hasId}), declaring relay must forfeit core(loss=28) and remove it from remaining, got loss={b1Relay.ForegoneAlternativeValue}, rem=[{string.Join(",", b1Relay.RemainingReachableStyleIds)}]");
            }

            // M-05 / M5-03 / M5-04：实体模式 MarkerArea 计数上限（MaxDeclarationsPerPlayer=2：1 条非空 + 1 条空 MarkerArea => 领域计数=1，仍可宣第 2 次并在此后封顶）+ 供应与最后一枚影响力机会损失
            {
                var cap2Style = new CityStyleDefinition
                {
                    CityStyleId = "test_style_cap2",
                    Score = 2,
                    MaxDeclarationsPerPlayer = 2,
                    DeclarationRequirement = defs.CityStyles.Single(s => s.CityStyleId == "city_style_material_relay_station").DeclarationRequirement
                };
                var capDefs = new GameContentDefinitions
                {
                    Facilities = defs.Facilities.ToList(),
                    CityStyles = defs.CityStyles.Concat(new[] { cap2Style }).ToList()
                };
                var capView = session.Session.ProjectFor(GameStateViewer.Player(1));
                capView.Round = 8; capView.MaxRounds = 8; capView.Phase = GamePhase.Cleanup;
                var capSelf = capView.Players.Single(p => p.PlayerId == 1);
                // 实体模式：1 条有效 MarkerArea 非空 + 1 条空 MarkerArea 历史记录 => 有效宣告次数应为 1（仍可宣第 2 次，宣完后达上限 2）
                capSelf.DeclaredCityStyles.Add(new CityStyleDeclarationView { CityStyleId = "test_style_cap2", MarkerArea = CityStyleMarkerAreas.Declared });
                capSelf.DeclaredCityStyles.Add(new CityStyleDeclarationView { CityStyleId = "test_style_cap2", MarkerArea = string.Empty });
                capView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                foreach (var (slot, fid) in new[] { (1, facBlue), (4, facYellow), (3, facBlue), (6, facYellow) })
                {
                    capView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = fid, CityBoardSlotIndex = slot, ContentInstanceId = $"cap-{slot}" });
                }
                capView.Decks.PublicCityStyleSupplyIds = new List<string> { "test_style_cap2" };
                var capRes = eval.EvaluateMutuallyExclusiveStyleChoices(capView, 1, new[] { "test_style_cap2" }, 12.0, 0, 8.0, capDefs);
                var capEval = capRes.Single(x => x.StyleId == "test_style_cap2");
                Assert(capEval.ImmediateReady && !capEval.RemainingReachableStyleIds.Contains("test_style_cap2"),
                    $"Entity mode (1 active MarkerArea + 1 empty MarkerArea) must allow 2nd declaration and then hit cap=2, got ready={capEval.ImmediateReady}, rem=[{string.Join(",", capEval.RemainingReachableStyleIds)}]");

                // M5-04：仅剩 1 枚影响力，且两样式 A(2VP=24) 与 B(3VP=36) 均在供应且使用互不重叠的独立设施——
                // 消耗最后 1 枚影响力宣告 A 必然放弃 B，损失必须严格为 36（绝不可因提前 continue 漏算为 0）！
                var lastInfView = session.Session.ProjectFor(GameStateViewer.Player(1));
                lastInfView.Round = 8; lastInfView.MaxRounds = 8; lastInfView.Phase = GamePhase.Cleanup;
                lastInfView.Players.Single(p => p.PlayerId == 1).InfluenceSupply = 1;
                lastInfView.Decks.PublicCityStyleSupplyIds = new List<string> { "city_style_core_commercial_area", "city_style_material_relay_station" };
                lastInfView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                // 核心商业区用 [0:B, 1:B, 2:R]，物资中继站用独立 [3:B, 6:Y]——完全无设施冲突，唯一稀缺资源是最后 1 枚影响力
                foreach (var (slot, fid) in new[] { (0, facBlue), (1, facBlue), (2, facRed), (3, facBlue), (6, facYellow) })
                {
                    lastInfView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = fid, CityBoardSlotIndex = slot, ContentInstanceId = $"li-{slot}" });
                }
                var lastInfRes = eval.EvaluateMutuallyExclusiveStyleChoices(lastInfView, 1, styles, 12.0, 0, 8.0, defs);
                var lastInfRelay = lastInfRes.Single(x => x.StyleId == "city_style_material_relay_station");
                var lastInfCore = lastInfRes.Single(x => x.StyleId == "city_style_core_commercial_area");
                Assert(lastInfRelay.ImmediateReady && lastInfCore.ImmediateReady &&
                       lastInfRelay.ForegoneAlternativeStyleId == "city_style_core_commercial_area" &&
                       Math.Abs(lastInfRelay.ForegoneAlternativeValue - 36.0) < 1e-6 &&
                       lastInfRelay.RemainingReachableStyleIds.Count == 0,
                    $"Last influence marker on disjoint A(24) vs B(36) must record foregone loss=36 for core, got id={lastInfRelay.ForegoneAlternativeStyleId}, loss={lastInfRelay.ForegoneAlternativeValue}, rem=[{string.Join(",", lastInfRelay.RemainingReachableStyleIds)}]");
                Assert(lastInfCore.ForegoneAlternativeStyleId == "city_style_material_relay_station" &&
                       Math.Abs(lastInfCore.ForegoneAlternativeValue - 24.0) < 1e-6,
                    $"Last influence marker declaring core(36) must record foregone loss=24 for relay, got loss={lastInfCore.ForegoneAlternativeValue}");

                // 供应仅含中继站、不含核心商业区（玩家影响力充足）：仅隔离测试“未入供应”这一单一负例
                var supView = session.Session.ProjectFor(GameStateViewer.Player(1));
                supView.Round = 5; supView.MaxRounds = 8; supView.Phase = GamePhase.ActionRound1;
                supView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                foreach (var (slot, fid) in new[] { (0, facBlue), (1, facBlue), (4, facYellow), (3, facBlue), (6, facYellow) })
                {
                    supView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = fid, CityBoardSlotIndex = slot, ContentInstanceId = $"sup-{slot}" });
                }
                supView.Decks.PublicCityStyleSupplyIds = new List<string> { "city_style_material_relay_station" };
                var supRes = eval.EvaluateMutuallyExclusiveStyleChoices(supView, 1, styles, 12.0, 2, 8.0, defs);
                var supRelay = supRes.Single(x => x.StyleId == "city_style_material_relay_station");
                var supCore = supRes.Single(x => x.StyleId == "city_style_core_commercial_area");
                Assert(supCore.RequiresUnavailableBuild && Math.Abs(supCore.NetOpportunityValue) < 1e-6,
                    "Style absent from match supply must be unavailable with 0 net opportunity value");
                Assert(supRelay.ImmediateReady && Math.Abs(supRelay.ForegoneAlternativeValue) < 1e-6,
                    $"Absent-supply core must not incur foregone loss on relay, got loss={supRelay.ForegoneAlternativeValue}");
            }

            // M-06 / M5-05 / m5-03 / m-04：非图案同行约束（含 EvaluatePlacement）+ 剩余影响力=0不给立即宣告奖励 + 几何不可达独立负例 + 顶层已宣告不被底层未宣告抵消
            {
                var sameRowStyle = new CityStyleDefinition
                {
                    CityStyleId = "test_same_row_3",
                    Score = 3,
                    MaxDeclarationsPerPlayer = 1,
                    DeclarationRequirement = new CityStyleRequirement
                    {
                        RequiredFacilityCount = 3,
                        RequireSameCityBoardRow = true
                    }
                };
                var impossibleGeoStyle = new CityStyleDefinition
                {
                    CityStyleId = "test_impossible_row_4",
                    Score = 5,
                    MaxDeclarationsPerPlayer = 1,
                    DeclarationRequirement = new CityStyleRequirement
                    {
                        RequiredFacilityCount = BuildFacilityService.CityBoardSlotCountPerRow + 1,
                        RequireSameCityBoardRow = true
                    }
                };
                var geoDefs = new GameContentDefinitions
                {
                    Facilities = defs.Facilities.ToList(),
                    CityStyles = defs.CityStyles.Concat(new[] { sameRowStyle, impossibleGeoStyle }).ToList()
                };
                var rowView = session.Session.ProjectFor(GameStateViewer.Player(1));
                rowView.Decks.PublicCityStyleSupplyIds = new List<string> { "test_same_row_3", "test_impossible_row_4" };
                rowView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                int cols = BuildFacilityService.CityBoardSlotCountPerRow;
                // 3 座设施分散在不同行（第 0、1、2 行首列），绝不能被误判为 Missing=0
                rowView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 0, ContentInstanceId = "r0" });
                rowView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = cols, ContentInstanceId = "r1" });
                rowView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = cols * 2, ContentInstanceId = "r2" });
                var rowPlacement = OneStepCityStyleEvaluator.FindBestPatternPlacement(rowView, 1, sameRowStyle, geoDefs, allowOverlay: false);
                Assert(rowPlacement.HasValidGeometry && rowPlacement.Matched == 1 && rowPlacement.Missing == 2,
                    $"RequireSameCityBoardRow must evaluate per row (expected matched=1, missing=2), got matched={rowPlacement.Matched}, missing={rowPlacement.Missing}");

                // M5-05：建设落子评估在已有两设施分处两行时，于第 0 行补建第 2 座（slot=1）必须识别同行缺口收窄（BestGapReduction=1）
                var rowTwoView = session.Session.ProjectFor(GameStateViewer.Player(1));
                rowTwoView.Decks.PublicCityStyleSupplyIds = new List<string> { "test_same_row_3" };
                rowTwoView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                rowTwoView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 0, ContentInstanceId = "rt0" });
                rowTwoView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = cols, ContentInstanceId = "rt1" });
                var rowPlaceEval = eval.EvaluatePlacement(rowTwoView, 1, facBlue, slotIndex: 1, contentDefs: geoDefs);
                Assert(rowPlaceEval.BestGapReduction == 1,
                    $"EvaluatePlacement with RequireSameCityBoardRow must detect row gap reduction (1->2 => BestGapReduction=1), got {rowPlaceEval.BestGapReduction}");

                // M5-05：玩家剩余影响力为 0 时，落子凑齐图案不得报告 ImmediateDeclarationReady=true
                var zeroInfBuildView = session.Session.ProjectFor(GameStateViewer.Player(1));
                zeroInfBuildView.Decks.PublicCityStyleSupplyIds = new List<string> { "city_style_material_relay_station" };
                zeroInfBuildView.Players.Single(p => p.PlayerId == 1).InfluenceSupply = 0;
                zeroInfBuildView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                zeroInfBuildView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 1, ContentInstanceId = "zi-1" });
                var zeroInfPlaceEval = eval.EvaluatePlacement(zeroInfBuildView, 1, facYellow, slotIndex: 4, contentDefs: defs);
                Assert(!zeroInfPlaceEval.ImmediateDeclarationReady,
                    "EvaluatePlacement must NOT mark ImmediateDeclarationReady=true when InfluenceSupply == 0");

                // m5-03：几何不可达样式（已显式加入供应且玩家影响力充足，仅违反几何约束）即便 allowOverlay=true 且剩余 10 次建设，仍必须不可达且收益为 0
                Assert(rowView.Decks.PublicCityStyleSupplyIds.Contains("test_impossible_row_4") &&
                       rowView.Players.Single(p => p.PlayerId == 1).InfluenceSupply > 0,
                    "Sanity: impossible geometry test must satisfy supply & influence preconditions");
                var geoPlacement = OneStepCityStyleEvaluator.FindBestPatternPlacement(rowView, 1, impossibleGeoStyle, geoDefs, allowOverlay: true);
                Assert(!geoPlacement.HasValidGeometry, "Geometrically impossible style must report HasValidGeometry=false");
                var geoRes = eval.EvaluateMutuallyExclusiveStyleChoices(rowView, 1, new[] { "test_impossible_row_4" }, 12.0, 10, 0.0, geoDefs, allowOverlay: true)
                    .Single();
                Assert(geoRes.RequiresUnavailableBuild && Math.Abs(geoRes.NetOpportunityValue) < 1e-6,
                    $"allowOverlay=true must NOT bypass geometric impossibility, got unavail={geoRes.RequiresUnavailableBuild}, val={geoRes.NetOpportunityValue}");

                // m-04：槽位 1 底层未宣告、顶层已宣告时，槽位 1 必须判为阻塞（底层不得抵消顶层已宣告态）
                var layerView = session.Session.ProjectFor(GameStateViewer.Player(1));
                layerView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
                layerView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 1, ContentInstanceId = "bot-undecl" });
                layerView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facRed, CityBoardSlotIndex = 1, ContentInstanceId = "top-decl" });
                var layerSelf = layerView.Players.Single(p => p.PlayerId == 1);
                layerSelf.DeclaredCityStyles.Add(new CityStyleDeclarationView
                {
                    CityStyleId = "test_prev_style",
                    UsedFacilityIds = new List<string> { "top-decl" }
                });
                var singleSlotStyle = new CityStyleDefinition
                {
                    CityStyleId = "test_slot1_only",
                    Score = 2,
                    MaxDeclarationsPerPlayer = 1,
                    DeclarationRequirement = new CityStyleRequirement
                    {
                        RequiredFacilityCount = 1,
                        RequiredCityBoardSlotIndexes = new List<int> { 1 }
                    }
                };
                var layerPlacement = OneStepCityStyleEvaluator.FindBestPatternPlacement(layerView, 1, singleSlotStyle, geoDefs, allowOverlay: false);
                Assert(layerPlacement.Matched == 0 && layerPlacement.BlockedSlots == 1,
                    $"Declared top-layer facility must block slot 1 even if bottom layer was undeclared, got matched={layerPlacement.Matched}, blocked={layerPlacement.BlockedSlots}");
            }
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
            var pol = (TacticalDecisionService)BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, session.MapQuery);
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

            // 审核反例 2：同版本号下修改任一有效价格（如铁参考价翻倍），指纹、缓存与读档检测必须全部感知
            var sameVerBase = ValueProfileFactory.CreateDefault("prof.same.ver");
            var sameVerCopy = ValueProfileFactory.CreateDefault("prof.same.ver");
            var sameVerMut = ValueProfileFactory.CreateDefault("prof.same.ver");
            sameVerMut.ReferencePrices[AssetValueKind.Iron] *= 2.0;

            string fpBase = BotConfigResolver.ComputeConfigFingerprint(sameVerBase, pol.Options, "infected", pol.Version);
            string fpCopy = BotConfigResolver.ComputeConfigFingerprint(sameVerCopy, pol.Options, "infected", pol.Version);
            string fpMut = BotConfigResolver.ComputeConfigFingerprint(sameVerMut, pol.Options, "infected", pol.Version);
            Assert(fpBase == fpCopy, $"Equivalent configs must share identical fingerprint: {fpBase} vs {fpCopy}");
            Assert(fpBase != fpMut, $"Doubling ReferencePrices[Iron] with same ProfileVersion must change ConfigFingerprint (both={fpBase})");

            var vpSameBase = new ValueProfileService(sameVerBase);
            var vpSameMut = new ValueProfileService(sameVerMut);
            DynamicMarginalPricingService.ExtractOrGetCachedBoardEnginePlan(
                null, viewP1, 1, 4, session.EffectRegistry, session.ActiveCatalog.ContentDefinitions,
                new EffectSpecValuationAnalyzer(), vpSameBase, null);
            Assert(!DynamicMarginalPricingService.TryLookupCachedBoardEnginePlan(viewP1, 1, vpSameMut, out _),
                "Same ProfileVersion with mutated ReferencePrices must NOT hit previous board plan cache");

            // 同版本号不同参数读档时必须识别指纹不一致并标脏战略上下文
            var polMut = new TacticalDecisionService(session.MapQuery, sameVerMut, pol.Options);
            var coordMut = new BotSeatCoordinator(session.MapQuery);
            coordMut.RegisterBotSeat(1, polMut, 42, "t12-save");
            dto.Seats[0].ValueProfileVersion = "prof.same.ver";
            dto.Seats[0].ConfigFingerprint = fpBase;
            dto.Seats[0].StrategicContext = new StrategicContext { SeatPlayerId = 1, LastUpdatedRevision = 10, Dirty = false };
            BotPersistenceState.RestoreSeatState(coordMut.Seats[1], dto.Seats[0], restoredStateRevision: 15, maxEventSequence: 100);
            Assert(coordMut.Seats[1].StrategicContext.Dirty,
                "Restore must mark StrategicContext dirty when saved ConfigFingerprint mismatches active policy even if ProfileVersion matches");

            // 审核反例 3：冷热缓存一致性——修订号 5 以剩余 1 红区预热后，修订号 6 剩余 0 红区不得被热缓存污染为 true
            var warmBoard = new GameStateView
            {
                GameId = "t12-cache-parity-warm",
                ViewerPlayerId = 1,
                Round = 3,
                Phase = GamePhase.ActionRound1,
                StateRevision = 5,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1 } }
            };
            var coldBoard = new GameStateView
            {
                GameId = "t12-cache-parity-cold",
                ViewerPlayerId = 1,
                Round = 3,
                Phase = GamePhase.ActionRound1,
                StateRevision = 6,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1 } }
            };
            // 先热启动修订号 5（UnrevealedRedLocations = 1）
            var prePlan = DynamicMarginalPricingService.ExtractOrGetCachedBoardEnginePlan(
                null, warmBoard, 1, 3, null, null, null, pol.ValueProfile,
                new StrategicContext { CardTracker = new PublicCardTracker { UnrevealedRedLocations = 1 } });
            Assert(prePlan.HasRedZoneShardDemand, "Sanity: remaining=1 at R3 should have red zone shard demand");
            // 推进至修订号 6（UnrevealedRedLocations = 0），冷热结果必须完全一致
            warmBoard.StateRevision = 6;
            var warmAt6 = DynamicMarginalPricingService.ExtractOrGetCachedBoardEnginePlan(
                null, warmBoard, 1, 3, null, null, null, pol.ValueProfile,
                new StrategicContext { CardTracker = new PublicCardTracker { UnrevealedRedLocations = 0 } });
            var coldAt6 = DynamicMarginalPricingService.ExtractOrGetCachedBoardEnginePlan(
                null, coldBoard, 1, 3, null, null, null, pol.ValueProfile,
                new StrategicContext { CardTracker = new PublicCardTracker { UnrevealedRedLocations = 0 } });
            Assert(!coldAt6.HasRedZoneShardDemand && !warmAt6.HasRedZoneShardDemand,
                $"Warm cache must match cold cache when UnrevealedRedLocations drops to 0: warm={warmAt6.HasRedZoneShardDemand}, cold={coldAt6.HasRedZoneShardDemand}");

            // 复审反例 3：仅改变模式覆盖层 EnvironmentProfiles[env].Ar1CharacterHoldThresholdScale（0.1 vs 0.9），
            // 运行时指纹与存档指纹均必须变化，且跨模式参数读档必须标脏并清空派生盘面缓存
            var envProbeView = new GameStateView { GameId = "t12-env-fp", ViewerPlayerId = 1, ViewerRole = GameStateViewerRole.Player, Round = 3, Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1 } } };
            var envProbeObs = new BotObservation { View = envProbeView, SeatPlayerId = 1, Round = 3 };
            string envKey = ValueProfileFactory.ResolveRuleEnvironmentKey(envProbeView);

            var vpEnvA = ValueProfileFactory.CreateDefault();
            vpEnvA.EnvironmentProfiles[envKey].Ar1CharacterHoldThresholdScale = 0.1;
            var polEnvA = new TacticalDecisionService(session.MapQuery, vpEnvA);
            var coordEnvA = new BotSeatCoordinator(session.MapQuery);
            coordEnvA.RegisterBotSeat(1, polEnvA, 42, envProbeView.GameId);
            coordEnvA.Seats[1].StrategicContext = new StrategicContext { SeatPlayerId = 1, LastUpdatedRevision = 5, Dirty = false, DynamicBoardEngines = new DynamicBoardEnginePlan() };
            var dtoEnvA = BotPersistenceState.Deserialize(BotPersistenceState.Serialize(envProbeView.GameId, coordEnvA));

            var vpEnvB = ValueProfileFactory.CreateDefault();
            vpEnvB.EnvironmentProfiles[envKey].Ar1CharacterHoldThresholdScale = 0.9;
            var polEnvB = new TacticalDecisionService(session.MapQuery, vpEnvB);
            var coordEnvB = new BotSeatCoordinator(session.MapQuery);
            coordEnvB.RegisterBotSeat(1, polEnvB, 42, envProbeView.GameId);
            var dtoEnvB = BotPersistenceState.Deserialize(BotPersistenceState.Serialize(envProbeView.GameId, coordEnvB));

            string rtFpA = polEnvA.ComputeEffectiveConfigFingerprint(envProbeObs, null);
            string rtFpB = polEnvB.ComputeEffectiveConfigFingerprint(envProbeObs, null);
            Assert(rtFpA != rtFpB, $"Runtime fingerprint must differ for env ar1=0.1 vs 0.9: {rtFpA} vs {rtFpB}");
            Assert(dtoEnvA.Seats[0].ConfigFingerprint != dtoEnvB.Seats[0].ConfigFingerprint,
                $"Saved persistence ConfigFingerprint must differ for env ar1=0.1 vs 0.9 (both={dtoEnvA.Seats[0].ConfigFingerprint})");

            // 将 0.1 存档恢复到 0.9 策略上：必须识别指纹不一致、标脏战略上下文并清空旧派生盘面缓存
            BotPersistenceState.RestoreSeatState(coordEnvB.Seats[1], dtoEnvA.Seats[0], restoredStateRevision: 5, maxEventSequence: 50);
            Assert(coordEnvB.Seats[1].StrategicContext.Dirty && coordEnvB.Seats[1].StrategicContext.DynamicBoardEngines == null,
                "Restoring save with different EnvironmentProfiles override must mark StrategicContext dirty and clear DynamicBoardEngines");

            // m-03：已合成携带 ActiveEntrepreneurTuning 的配置在完整持久化指纹（envKey=""）中仍须感知其他企业家覆盖层改动，
            // 且自定义 RedZoneOverlay / CampOverlay 改动必变 ConfigFingerprint
            var composedA = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "entrepreneur", "rk_01");
            var composedB = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "entrepreneur", "rk_01");
            Assert(composedA.ActiveEntrepreneurTuning != null && composedA.EntrepreneurProfiles != null && composedA.EntrepreneurProfiles.Count >= 2,
                "Expected composed entrepreneur profile with ActiveEntrepreneurTuning and full EntrepreneurProfiles");
            string otherEntKey = composedB.EntrepreneurProfiles.Keys.First(k => !string.Equals(k, "rk_01", StringComparison.OrdinalIgnoreCase));
            composedB.EntrepreneurProfiles[otherEntKey].AbilityActionFocusBonus += 0.37;
            string fpEntFullA = BotConfigResolver.ComputeConfigFingerprint(composedA, pol.Options, string.Empty, pol.Version);
            string fpEntFullB = BotConfigResolver.ComputeConfigFingerprint(composedB, pol.Options, string.Empty, pol.Version);
            Assert(fpEntFullA != fpEntFullB,
                $"Full persistence fingerprint must detect other entrepreneur overlay change even when ActiveEntrepreneurTuning != null (both={fpEntFullA})");

            var optRzA = new TacticalScoringOptions { RedZoneOverlay = RouteStanceOverlayParams.CreateDefaultRedZone(), CampOverlay = RouteStanceOverlayParams.CreateDefaultCamp() };
            var optRzB = new TacticalScoringOptions { RedZoneOverlay = RouteStanceOverlayParams.CreateDefaultRedZone(), CampOverlay = RouteStanceOverlayParams.CreateDefaultCamp() };
            optRzB.RedZoneOverlay.CityMoveBaseBonus += 0.5;
            var optCpB = new TacticalScoringOptions { RedZoneOverlay = RouteStanceOverlayParams.CreateDefaultRedZone(), CampOverlay = RouteStanceOverlayParams.CreateDefaultCamp() };
            optCpB.CampOverlay.CityStyleGapScale += 0.5;
            string fpOptBase = BotConfigResolver.ComputeConfigFingerprint(sameVerBase, optRzA, string.Empty, pol.Version);
            string fpOptRz = BotConfigResolver.ComputeConfigFingerprint(sameVerBase, optRzB, string.Empty, pol.Version);
            string fpOptCp = BotConfigResolver.ComputeConfigFingerprint(sameVerBase, optCpB, string.Empty, pol.Version);
            Assert(fpOptBase != fpOptRz && fpOptBase != fpOptCp,
                "Mutating RedZoneOverlay or CampOverlay in TacticalScoringOptions must change ConfigFingerprint");

            // N-01 / m5-02：窗口级配置复用（SelectDecision）与逐候选独立 ScoreCandidate 全候选完整分解一致（覆盖多候选剥离、复合特殊行动预评分、同一实例 RedZone/Camp 切换与跨企业家隔离）
            var parityObs = BotObservationBuilder.Build(viewP1, 1);
            parityObs.PublicDefinitions = session.ActiveCatalog.ContentDefinitions;
            parityObs.OpenRequests.Clear();
            var parityCands = new List<BotCandidate>
            {
                new BotCandidate { CandidateId = "p:gain_gold", Category = "effect.choice", EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { GoldVoucher = 3 } } },
                new BotCandidate { CandidateId = "p:gain_iron", Category = "effect.choice", EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { Iron = 2 } } },
                new BotCandidate { CandidateId = "p:gain_vp", Category = "effect.choice", EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { Score = 1 } } },
                new BotCandidate { CandidateId = "p:decline", Category = "effect.choice", EffectSummary = new CandidateEffectSummary { IsDeclineOrEnd = true } }
            };
            foreach (var stance in new[] { StrategicRouteStance.RedZone, StrategicRouteStance.Camp })
            {
                var parityCtx = new StrategicContext { SeatPlayerId = 1, RouteStance = stance };
                var remaining = new List<BotCandidate>(parityCands);
                // 逐轮从候选中剔除上一轮胜出者，验证全部 4 个候选在批量 SelectDecision 下的完整冻结 ScoreBreakdown 均与独立 ScoreCandidate 严格一致
                while (remaining.Count > 0)
                {
                    var batchDec = pol.SelectDecision(parityObs, remaining, parityCtx, null, null, new Random(1));
                    var chosenCand = remaining.Single(c => c.CandidateId == batchDec.SelectedCandidateId);
                    var iso = pol.ScoreCandidate(parityObs, chosenCand, parityCtx, null, null);
                    var b = batchDec.Breakdown;
                    Assert(iso != null && iso.IsFrozen && iso.ValidateIntegrity(out string isoErr) &&
                           b != null && b.IsFrozen && b.ValidateIntegrity(out string bErr) &&
                           Math.Abs(iso.FinalScore - b.FinalScore) < 1e-9 &&
                           Math.Abs(iso.BaseNetValue - b.BaseNetValue) < 1e-9 &&
                           Math.Abs(iso.ConversionDelta - b.ConversionDelta) < 1e-9 &&
                           Math.Abs(iso.LocalSpatialBonus - b.LocalSpatialBonus) < 1e-9 &&
                           Math.Abs(iso.StyleMatchBonus - b.StyleMatchBonus) < 1e-9 &&
                           Math.Abs(iso.StrategicBonus - b.StrategicBonus) < 1e-9 &&
                           Math.Abs(iso.RelationBonus - b.RelationBonus) < 1e-9 &&
                           Math.Abs(iso.ActionOpportunityCost - b.ActionOpportunityCost) < 1e-9 &&
                           Math.Abs(iso.PriorFallbackValue - b.PriorFallbackValue) < 1e-9 &&
                           Math.Abs(iso.CoverageRatio - b.CoverageRatio) < 1e-9 &&
                           iso.Sources.SequenceEqual(b.Sources) &&
                           iso.CoverageGaps.SequenceEqual(b.CoverageGaps) &&
                           iso.Entries.Count == b.Entries.Count &&
                           iso.Entries.Zip(b.Entries, (le, re) =>
                               le.SourcePath == re.SourcePath &&
                               le.Dimension == re.Dimension &&
                               le.SubjectPlayerId == re.SubjectPlayerId &&
                               Math.Abs(le.Value - re.Value) < 1e-9 &&
                               le.IsDirectScore == re.IsDirectScore &&
                               le.Certainty == re.Certainty &&
                               le.ReplacedSource == re.ReplacedSource &&
                               le.CoverageGap == re.CoverageGap &&
                               le.IncludedInTotal == re.IncludedInTotal).All(eq => eq),
                        $"Batch vs isolated full 14-field breakdown / 9-field entry mismatch for {chosenCand.CandidateId} ({stance}): iso={iso?.FinalScore:F6}, batch={b?.FinalScore:F6}");
                    var expectedTop = remaining.OrderByDescending(c => pol.ScoreCandidate(parityObs, c, parityCtx, null, null).FinalScore)
                        .ThenBy(c => c.CandidateId, StringComparer.Ordinal).First();
                    Assert(batchDec.SelectedCandidateId == expectedTop.CandidateId,
                        $"Batch winner ({batchDec.SelectedCandidateId}) must match isolated argmax ({expectedTop.CandidateId}) under {stance}");
                    remaining.Remove(chosenCand);
                }
            }

            // 复合特殊行动 + 基础主行动预评分路径（hasCompositeSpecial=true）：按正式公式精确核验正向补差与冻结一致性
            var compObs = BotObservationBuilder.Build(viewP1, 1);
            compObs.PublicDefinitions = session.ActiveCatalog.ContentDefinitions;
            compObs.OpenRequests.Clear();
            var compCtx = new StrategicContext { SeatPlayerId = 1, RouteStance = StrategicRouteStance.RedZone };
            var compCands = new List<BotCandidate>
            {
                new BotCandidate
                {
                    CandidateId = "m:explore_base",
                    Category = "explore_location",
                    CommandKind = GameCommandKind.ExploreLocation,
                    EffectSummary = new CandidateEffectSummary { ConsumesMainAction = true, SelfDelta = new AssetDelta { Score = 4 } }
                },
                new BotCandidate
                {
                    CandidateId = "s:special_with_explore",
                    Category = "ability_action",
                    CommandKind = GameCommandKind.UseSpecialAction,
                    EffectSummary = new CandidateEffectSummary
                    {
                        ConsumesMainAction = true,
                        SelfDelta = new AssetDelta { Score = 2, MainActionCount = 1 }
                    }
                }
            };
            var compBatch = pol.SelectDecision(compObs, compCands, compCtx, null, null, new Random(1));
            var compBaseIso = pol.ScoreCandidate(compObs, compCands[0], compCtx, null, null);
            var compSpecialNoFloor = pol.ScoreCandidate(compObs, compCands[1], compCtx, null, null);
            double compBestAllowedGross = compBaseIso.FinalScore + compBaseIso.ActionOpportunityCost;
            var compResolvedProfSvc = pol.ResolveProfileForObservation(compObs, compCtx);
            double compMainContrib = compResolvedProfSvc.GetEffectValue("action.main", Math.Max(1, compObs.Round));
            double expectedCompUplift = compBestAllowedGross - compMainContrib;
            Assert(expectedCompUplift > 10.0 &&
                   compBatch.SelectedCandidateId == "s:special_with_explore" &&
                   compBatch.Breakdown != null &&
                   compBatch.Breakdown.IsFrozen &&
                   compBatch.Breakdown.ValidateIntegrity(out string compBatchErr) &&
                   compSpecialNoFloor.ValidateIntegrity(out string compNoFloorErr) &&
                   compBatch.Breakdown.Sources.Contains("composite_special:best_main_floor") &&
                   Math.Abs((compBatch.Breakdown.FinalScore - compSpecialNoFloor.FinalScore) - expectedCompUplift) < 1e-6 &&
                   Math.Abs((compBatch.Breakdown.BaseNetValue - compSpecialNoFloor.BaseNetValue) - expectedCompUplift) < 1e-6,
                $"Composite special pre-scoring uplift must match exact formula ({expectedCompUplift:F6}): sel={compBatch.SelectedCandidateId}, lifted={compBatch.Breakdown?.FinalScore:F6}, noFloor={compSpecialNoFloor.FinalScore:F6}, baseGross={compBestAllowedGross:F6}, src=[{string.Join(",", compBatch.Breakdown?.Sources ?? new List<string>())}]");

            // m6-01 / m7-04 / m7-05 能力缓存单变量控制隔离验证：
            // 1) 同席位/同回合/同修订号 + 同 ProfileVersion 但不同数值权重；
            // 2) 同配置/同回合/同修订号 + 不同席位；
            // 3) 同配置/同席位/同修订号 + 不同回合；
            // 全 7 项 FacilityStructuralFeatures 与 CharacterContainsEnterpriseSpecial 均须冷热及回查逐项一致！
            static void AssertFacilityFeaturesEqual(FacilityStructuralFeatures actual, FacilityStructuralFeatures expected, string label)
            {
                Assert(actual.HasEnterpriseSpecialTrigger == expected.HasEnterpriseSpecialTrigger &&
                       actual.HasFreeCityMove == expected.HasFreeCityMove &&
                       actual.HasExtraBuild == expected.HasExtraBuild &&
                       actual.IsWildcardRetirable == expected.IsWildcardRetirable &&
                       actual.IsBlueprintPreferredColor == expected.IsBlueprintPreferredColor &&
                       actual.HasAdjacencySynergy == expected.HasAdjacencySynergy &&
                       actual.IsResourceProducer == expected.IsResourceProducer,
                    $"{label}: 7-field FacilityStructuralFeatures mismatch");
            }

            var sharedCap = new ContentCapabilityInspector(session.ActiveCatalog.ContentDefinitions, session.EffectRegistry);
            var capProfSameVerA = ValueProfileFactory.CreateDefault("cap-same-ver");
            var capProfSameVerB = ValueProfileFactory.CreateDefault("cap-same-ver");
            capProfSameVerB.ReferencePrices[AssetValueKind.GoldVoucher] = 19.5;
            capProfSameVerB.ReferencePrices[AssetValueKind.Iron] = 27.0;
            capProfSameVerB.EffectReferenceValues["influence.place"].DefaultValue = 35.0;
            var capVpSameVerA = new ValueProfileService(capProfSameVerA);
            var capVpSameVerB = new ValueProfileService(capProfSameVerB);
            var capViewP1R1 = session.Session.ProjectFor(GameStateViewer.Player(1));
            capViewP1R1.GameId = "t12-cap-warm";
            capViewP1R1.Round = 1;
            var capViewP2R1 = session.Session.ProjectFor(GameStateViewer.Player(2));
            capViewP2R1.GameId = "t12-cap-warm";
            capViewP2R1.Round = 1;
            var capViewP1R6 = session.Session.ProjectFor(GameStateViewer.Player(1));
            capViewP1R6.GameId = "t12-cap-warm";
            capViewP1R6.Round = 6;

            var coldViewP1R1_A = session.Session.ProjectFor(GameStateViewer.Player(1));
            coldViewP1R1_A.GameId = "t12-cap-cold-a";
            coldViewP1R1_A.Round = 1;
            var coldViewP1R1_B = session.Session.ProjectFor(GameStateViewer.Player(1));
            coldViewP1R1_B.GameId = "t12-cap-cold-b";
            coldViewP1R1_B.Round = 1;
            var coldViewP2R1 = session.Session.ProjectFor(GameStateViewer.Player(2));
            coldViewP2R1.GameId = "t12-cap-cold-p2";
            coldViewP2R1.Round = 1;
            var coldViewP1R6 = session.Session.ProjectFor(GameStateViewer.Player(1));
            coldViewP1R6.GameId = "t12-cap-cold-r6";
            coldViewP1R6.Round = 6;

            var coldCapA = new ContentCapabilityInspector(session.ActiveCatalog.ContentDefinitions, session.EffectRegistry);
            var coldCapB = new ContentCapabilityInspector(session.ActiveCatalog.ContentDefinitions, session.EffectRegistry);
            string sampleCharId = string.Empty;
            bool cA_E = false, cA_H = false, cA_S = false, cB_E = false, cB_H = false, cB_S = false;
            int cA_G = 0, cB_G = 0;
            double cA_R = 0.0, cB_R = 0.0;
            foreach (var ch in session.ActiveCatalog.ContentDefinitions.Characters)
            {
                if (ch == null || string.IsNullOrEmpty(ch.CardId)) continue;
                coldCapA.InspectCharacterDeckCapabilities(session.Session.State, coldViewP1R1_A, 1, 1, capVpSameVerA, ch.CardId, out bool tA_E, out bool tA_H, out int tA_G, out bool tA_S, out double tA_R);
                coldCapB.InspectCharacterDeckCapabilities(session.Session.State, coldViewP1R1_B, 1, 1, capVpSameVerB, ch.CardId, out bool tB_E, out bool tB_H, out int tB_G, out bool tB_S, out double tB_R);
                if (Math.Abs(tA_R - tB_R) > 1e-6)
                {
                    sampleCharId = ch.CardId;
                    cA_E = tA_E; cA_H = tA_H; cA_G = tA_G; cA_S = tA_S; cA_R = tA_R;
                    cB_E = tB_E; cB_H = tB_H; cB_G = tB_G; cB_S = tB_S; cB_R = tB_R;
                    break;
                }
            }
            Assert(!string.IsNullOrEmpty(sampleCharId),
                "Non-vacuous check: catalog must contain at least one character whose raw capability value responds to numeric weight changes under identical ProfileVersion");
            string sampleFacId = session.ActiveCatalog.ContentDefinitions.Facilities.First().FacilityId;

            // 控制组 1：同席位/同回合/同修订号 + 同 ProfileVersion 不同权重（验证权重指纹隔离，非空验证 rawVal 确有变化）
            sharedCap.InspectCharacterDeckCapabilities(session.Session.State, capViewP1R1, 1, 1, capVpSameVerA, sampleCharId, out bool wA_E, out bool wA_H, out int wA_G, out bool wA_S, out double wA_R);
            sharedCap.InspectCharacterDeckCapabilities(session.Session.State, capViewP1R1, 1, 1, capVpSameVerB, sampleCharId, out bool wB_E, out bool wB_H, out int wB_G, out bool wB_S, out double wB_R);
            sharedCap.InspectCharacterDeckCapabilities(session.Session.State, capViewP1R1, 1, 1, capVpSameVerA, sampleCharId, out bool wA2_E, out bool wA2_H, out int wA2_G, out bool wA2_S, out double wA2_R);
            Assert(Math.Abs(cA_R - cB_R) > 1e-6,
                $"Non-vacuous check: distinct numeric weights under identical ProfileVersion must change raw capability value (cA={cA_R:F4}, cB={cB_R:F4})");
            Assert(wA_E == cA_E && wA_H == cA_H && wA_G == cA_G && wA_S == cA_S && Math.Abs(wA_R - cA_R) < 1e-9 &&
                   wA2_E == cA_E && wA2_H == cA_H && wA2_G == cA_G && wA2_S == cA_S && Math.Abs(wA2_R - cA_R) < 1e-9 &&
                   wB_E == cB_E && wB_H == cB_H && wB_G == cB_G && wB_S == cB_S && Math.Abs(wB_R - cB_R) < 1e-9,
                "Same-ProfileVersion / different-weights cache isolation failed for charDeckCapCache");

            var wfSameA = sharedCap.ClassifyFacility(session.Session.State, capViewP1R1, 1, 1, sampleFacId, capVpSameVerA, out _);
            var wfSameB = sharedCap.ClassifyFacility(session.Session.State, capViewP1R1, 1, 1, sampleFacId, capVpSameVerB, out _);
            var wfSameA2 = sharedCap.ClassifyFacility(session.Session.State, capViewP1R1, 1, 1, sampleFacId, capVpSameVerA, out _);
            AssertFacilityFeaturesEqual(wfSameA, coldCapA.ClassifyFacility(session.Session.State, coldViewP1R1_A, 1, 1, sampleFacId, capVpSameVerA, out _), "same-ver-A");
            AssertFacilityFeaturesEqual(wfSameA2, coldCapA.ClassifyFacility(session.Session.State, coldViewP1R1_A, 1, 1, sampleFacId, capVpSameVerA, out _), "same-ver-A-requery");
            AssertFacilityFeaturesEqual(wfSameB, coldCapB.ClassifyFacility(session.Session.State, coldViewP1R1_B, 1, 1, sampleFacId, capVpSameVerB, out _), "same-ver-B");

            // 控制组 2：同配置/同回合/同修订号 + 不同席位（P1 vs P2）
            sharedCap.InspectCharacterDeckCapabilities(session.Session.State, capViewP2R1, 2, 1, capVpSameVerA, sampleCharId, out bool wP2_E, out bool wP2_H, out int wP2_G, out bool wP2_S, out double wP2_R);
            var coldCapP2 = new ContentCapabilityInspector(session.ActiveCatalog.ContentDefinitions, session.EffectRegistry);
            coldCapP2.InspectCharacterDeckCapabilities(session.Session.State, coldViewP2R1, 2, 1, capVpSameVerA, sampleCharId, out bool cP2_E, out bool cP2_H, out int cP2_G, out bool cP2_S, out double cP2_R);
            Assert(wP2_E == cP2_E && wP2_H == cP2_H && wP2_G == cP2_G && wP2_S == cP2_S && Math.Abs(wP2_R - cP2_R) < 1e-9,
                "Cross-seat single-variable isolation failed for charDeckCapCache");
            var wfP2 = sharedCap.ClassifyFacility(session.Session.State, capViewP2R1, 2, 1, sampleFacId, capVpSameVerA, out _);
            AssertFacilityFeaturesEqual(wfP2, coldCapP2.ClassifyFacility(session.Session.State, coldViewP2R1, 2, 1, sampleFacId, capVpSameVerA, out _), "cross-seat-P2");

            // 控制组 3：同配置/同席位/同修订号 + 不同回合（R1 vs R6）
            sharedCap.InspectCharacterDeckCapabilities(session.Session.State, capViewP1R6, 1, 6, capVpSameVerA, sampleCharId, out bool wR6_E, out bool wR6_H, out int wR6_G, out bool wR6_S, out double wR6_R);
            var coldCapR6 = new ContentCapabilityInspector(session.ActiveCatalog.ContentDefinitions, session.EffectRegistry);
            coldCapR6.InspectCharacterDeckCapabilities(session.Session.State, coldViewP1R6, 1, 6, capVpSameVerA, sampleCharId, out bool cR6_E, out bool cR6_H, out int cR6_G, out bool cR6_S, out double cR6_R);
            Assert(wR6_E == cR6_E && wR6_H == cR6_H && wR6_G == cR6_G && wR6_S == cR6_S && Math.Abs(wR6_R - cR6_R) < 1e-9,
                "Cross-round single-variable isolation failed for charDeckCapCache");
            var wfR6 = sharedCap.ClassifyFacility(session.Session.State, capViewP1R6, 1, 6, sampleFacId, capVpSameVerA, out _);
            AssertFacilityFeaturesEqual(wfR6, coldCapR6.ClassifyFacility(session.Session.State, coldViewP1R6, 1, 6, sampleFacId, capVpSameVerA, out _), "cross-round-R6");

            // CharacterContainsEnterpriseSpecial 跨席位/跨回合冷热及回查一致性
            bool wSpP1R1 = sharedCap.CharacterContainsEnterpriseSpecial(session.Session.State, capViewP1R1, 1, sampleCharId, capVpSameVerA);
            bool wSpP2R1 = sharedCap.CharacterContainsEnterpriseSpecial(session.Session.State, capViewP2R1, 2, sampleCharId, capVpSameVerA);
            bool wSpP1R6 = sharedCap.CharacterContainsEnterpriseSpecial(session.Session.State, capViewP1R6, 1, sampleCharId, capVpSameVerA);
            bool wSpP1R1Again = sharedCap.CharacterContainsEnterpriseSpecial(session.Session.State, capViewP1R1, 1, sampleCharId, capVpSameVerA);
            bool cSpP1R1 = coldCapA.CharacterContainsEnterpriseSpecial(session.Session.State, coldViewP1R1_A, 1, sampleCharId, capVpSameVerA);
            bool cSpP2R1 = coldCapP2.CharacterContainsEnterpriseSpecial(session.Session.State, coldViewP2R1, 2, sampleCharId, capVpSameVerA);
            bool cSpP1R6 = coldCapR6.CharacterContainsEnterpriseSpecial(session.Session.State, coldViewP1R6, 1, sampleCharId, capVpSameVerA);
            Assert(wSpP1R1 == cSpP1R1 && wSpP1R1Again == cSpP1R1 && wSpP2R1 == cSpP2R1 && wSpP1R6 == cSpP1R6,
                "Shared ContentCapabilityInspector charEntSpecialCache must match cold inspector across seats, rounds, and warm re-query");

            // 不同官方企业家（entrepreneur.ability.A01 vs entrepreneur.ability.D09）在同一策略实例上的配置指纹隔离
            var entView = new GameStateView
            {
                GameId = "t12-ent-iso",
                RuleConfiguration = new GameRuleConfiguration { RuleModeId = "entrepreneur" },
                ViewerPlayerId = 1,
                ViewerRole = GameStateViewerRole.Player,
                Round = 3,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1 } }
            };
            string entFp1 = pol.ComputeEffectiveConfigFingerprint(new BotObservation { View = entView, SeatPlayerId = 1, Round = 3 }, new StrategicContext { SeatPlayerId = 1, SelectedEntrepreneurId = "entrepreneur.ability.A01" });
            string entFp2 = pol.ComputeEffectiveConfigFingerprint(new BotObservation { View = entView, SeatPlayerId = 1, Round = 3 }, new StrategicContext { SeatPlayerId = 1, SelectedEntrepreneurId = "entrepreneur.ability.D09" });
            Assert(entFp1 != entFp2, $"Distinct entrepreneurs A01 vs D09 must resolve distinct runtime fingerprints on same policy instance (both={entFp1})");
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

            // 覆盖盖牌、开局选企、行动轮、收尾阶段：全部走统一主评分、输出冻结明细且不含重复战略分
            var phaseChecks = new (GamePhase Phase, string ReqKind, string Cat, string CandId, AssetDelta Delta)[]
            {
                (GamePhase.CharacterCover, "character.cover", "character_cover", "cover:char_1", new AssetDelta { Iron = 2 }),
                (GamePhase.Setup, "setup.enterprise.choose", "enterprise.select", "ent_pick:blacksteel", new AssetDelta { GoldVoucher = 3 }),
                (GamePhase.ActionRound1, "", "build_facility", "build:fac_1", new AssetDelta { Score = 2, GoldVoucher = -2 }),
                (GamePhase.Cleanup, "cleanup.optional", "cleanup", "cleanup:trigger_1", new AssetDelta { PureOriginium = 1 })
            };
            foreach (var pc in phaseChecks)
            {
                var pView = session.Session.ProjectFor(GameStateViewer.Player(1));
                pView.Round = 4;
                pView.Phase = pc.Phase;
                pView.Interactions.Clear();
                if (!string.IsNullOrEmpty(pc.ReqKind))
                {
                    pView.Interactions.Add(new InteractionView
                    {
                        InteractionId = "t14-req-" + pc.Cat,
                        Kind = pc.ReqKind,
                        AnsweringPlayerId = 1,
                        Status = "open",
                        MinSelections = 1,
                        MaxSelections = 1,
                        CandidateIds = new List<string> { pc.CandId, "decline" }
                    });
                }
                var pObs = BotObservationBuilder.Build(pView, 1);
                var pCands = new List<BotCandidate>
                {
                    new BotCandidate
                    {
                        CandidateId = pc.CandId,
                        Category = pc.Cat,
                        RequestId = string.IsNullOrEmpty(pc.ReqKind) ? string.Empty : "t14-req-" + pc.Cat,
                        RequestKind = pc.ReqKind,
                        EffectSummary = new CandidateEffectSummary { SourceCategory = pc.Cat, SelfDelta = pc.Delta }
                    },
                    new BotCandidate
                    {
                        CandidateId = "decline:" + pc.Cat,
                        Category = pc.Cat,
                        RequestId = string.IsNullOrEmpty(pc.ReqKind) ? string.Empty : "t14-req-" + pc.Cat,
                        RequestKind = pc.ReqKind,
                        EffectSummary = new CandidateEffectSummary { SourceCategory = pc.Cat, IsDeclineOrEnd = true }
                    }
                };
                var pDec = policy.SelectDecision(pObs, pCands, ctx, null, null, new Random(7));
                Assert(pDec.SelectedCandidateId == pc.CandId,
                    $"Phase {pc.Phase}/{pc.Cat}: expected positive candidate '{pc.CandId}', got '{pDec.SelectedCandidateId}'");
                string pErr = string.Empty;
                Assert(pDec.Breakdown.IsFrozen && pDec.Breakdown.ValidateIntegrity(out pErr),
                    $"Phase {pc.Phase}/{pc.Cat} breakdown must be frozen & valid: {pErr}");
                Assert(pDec.Breakdown.Entries.Count > 0, $"Phase {pc.Phase}/{pc.Cat} breakdown must record structured entries");
            }
        }

        private static void TestRegConcurrentDeferredAndAllocationNoLoop()
        {
            // 1) Bug 1 回归：并发 DeferredResponse 推进修订号后，仍挂在活跃主链下的未决交互必须同步刷新版本号，脱离主链的孤立节点不得刷新
            var session = CreateStandardSession(20261220);
            var st = session.Session.State;
            var rt = st.EffectRuntime;
            var activeMain = rt.MainNodes.First(m => m.NodeId == rt.ActiveMainNodeId);
            var mainExec = rt.EffectNodes.First(n => n.EffectId == activeMain.ExecutionEffectId);
            int oldRev = rt.StateRevision;

            var attachedNode = new EffectNodeRuntimeState
            {
                EffectId = "reg01-attached-node",
                EffectTypeId = InfluenceEffectTypeIds.RemoveInfluence,
                PlayerId = 1,
                ParentEffectId = mainExec.EffectId,
                Status = EffectNodeStatus.Blocked
            };
            mainExec.ChildEffectIds.Add(attachedNode.EffectId);
            rt.EffectNodes.Add(attachedNode);
            var attachedReq = new InteractionRequest
            {
                RequestId = "reg01-attached-req",
                InteractionId = "reg01-attached-req",
                OwnerEffectId = attachedNode.EffectId,
                InteractionTypeId = "effect.influence.remove.target",
                AnsweringPlayerId = 1,
                Status = "open",
                StateRevision = oldRev,
                CandidateIds = new List<string> { "item_dummy" },
                MinSelections = 1,
                MaxSelections = 1
            };
            rt.InteractionRequests.Add(attachedReq);

            var detachedNode = new EffectNodeRuntimeState
            {
                EffectId = "reg01-detached-node",
                EffectTypeId = InfluenceEffectTypeIds.RemoveInfluence,
                PlayerId = 1,
                ParentEffectId = mainExec.EffectId, // 未挂入 mainExec.ChildEffectIds，模拟孤立脱离节点
                Status = EffectNodeStatus.Blocked
            };
            rt.EffectNodes.Add(detachedNode);
            var detachedReq = new InteractionRequest
            {
                RequestId = "reg01-detached-req",
                InteractionId = "reg01-detached-req",
                OwnerEffectId = detachedNode.EffectId,
                InteractionTypeId = "effect.influence.remove.target",
                AnsweringPlayerId = 1,
                Status = "open",
                StateRevision = oldRev,
                CandidateIds = new List<string> { "item_dummy" },
                MinSelections = 1,
                MaxSelections = 1
            };
            rt.InteractionRequests.Add(detachedReq);

            rt.DeferredResponses.Add(new DeferredResponseState
            {
                DeferredResponseId = "reg01-def-resp",
                ProtocolVersion = 1,
                Kind = "optional_effect",
                AnsweringPlayerId = 1,
                Status = DeferredResponseStatus.EffectCompleted
            });
            rt.StateRevision = oldRev + 5;

            RoundExecutionService.RefreshConcurrentInteractionRevisions(st);
            Assert(attachedReq.StateRevision == oldRev + 5,
                $"Active-mainline open request must refresh to {oldRev + 5} when DeferredResponses exist, got {attachedReq.StateRevision}");
            Assert(detachedReq.StateRevision == oldRev,
                $"Detached request outside parent.ChildEffectIds must stay at {oldRev}, got {detachedReq.StateRevision}");

            // 2) Bug 2 回归：effect.effects.allocate (林策略真实回溯链) 必须通过投影溯源逐项解析真实费用，零持仓时绝不输出无力支付的 confirm 候选
            var allocSession = CreateStandardSession(20261221);
            var ast = allocSession.Session.State;
            var art = ast.EffectRuntime;
            var p1 = ast.FindPlayer(1);
            var linItem = ast.ItemZones?.Items?.FirstOrDefault(i => i != null && i.DefinitionId == "infected.character.lin");
            if (linItem == null)
            {
                string handZone = ast.ItemZones.Zones.First(z => z.OwnerPlayerId == 1 && z.LocalZoneId == "hand").ZoneId;
                linItem = new ItemInstanceState
                {
                    ItemId = "reg01-lin-card",
                    DefinitionId = "infected.character.lin",
                    TypeId = "core.character_card",
                    PhysicalKind = ItemPhysicalKind.Card,
                    ZoneId = handZone,
                    OwnerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 },
                    ControllerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 }
                };
                ast.ItemZones.Items.Add(linItem);
            }
            var linParent = new EffectNodeRuntimeState
            {
                EffectId = "reg01-lin-activation",
                EffectTypeId = CharacterAbilityEffectExecutor.ActivationEffectTypeId,
                PlayerId = 1,
                Status = EffectNodeStatus.Blocked,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "abilityId", NormalizedValue.CreateString("infected.character.lin.strategy"),
                    "cardInstanceId", NormalizedValue.CreateString(linItem.ItemId))
            };
            var allocNode = new EffectNodeRuntimeState
            {
                EffectId = "reg01-lin-alloc",
                EffectTypeId = AllocationEffects.TypeId,
                DefinitionVersion = AllocationEffects.ExecutorVersion,
                ParentEffectId = linParent.EffectId,
                PlayerId = 1,
                Status = EffectNodeStatus.Blocked,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "apiVersion", NormalizedValue.CreateInteger(1),
                    "player", NormalizedValue.CreateInteger(1),
                    "totalExecutions", NormalizedValue.CreateInteger(10),
                    "allowEndAction", NormalizedValue.CreateBoolean(true))
            };
            linParent.ChildEffectIds.Add(allocNode.EffectId);
            art.EffectNodes.Add(linParent);
            art.EffectNodes.Add(allocNode);
            string[] linOpts = new[]
            {
                "sell_originium", "buy_originium",
                "sell_originium_shard", "buy_originium_shard",
                "sell_iron", "buy_iron",
                "sell_pure_originium", "buy_pure_originium"
            };
            art.InteractionRequests.Clear();
            art.InteractionRequests.Add(new InteractionRequest
            {
                RequestId = "reg01-lin-req",
                InteractionId = "reg01-lin-req",
                OwnerEffectId = allocNode.EffectId,
                InteractionTypeId = AllocationEffects.InteractionType,
                AnswerSchema = AllocationEffects.AnswerSchema,
                AnsweringPlayerId = 1,
                Status = "open",
                StateRevision = art.StateRevision,
                CandidateIds = new List<string>(linOpts),
                CandidateSetId = "reg01-cand-set",
                CandidateSetVersion = 1,
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "totalExecutions", NormalizedValue.CreateInteger(10),
                    "allowEndAction", NormalizedValue.CreateBoolean(true),
                    "rowMaximums", NormalizedValue.CreateObject(
                        linOpts.Select(id => new NormalizedValueEntry { Name = id, Value = NormalizedValue.CreateInteger(10) }).ToList()))
            });

            var adapter = new BotCandidateAdapter(allocSession.MapQuery, allocSession.ActiveCatalog.ContentDefinitions, allocSession.ActiveCatalog.TextCatalog, allocSession.EffectRegistry);

            // 2a) 零持仓：不得生成任何 confirm 候选，只能以 end_empty 安全结束
            p1.Resources = new ResourceSet { GoldVoucher = 0, Originium = 0, OriginiumShard = 0, Iron = 0, PureOriginium = 0 };
            var zeroView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            var zeroObs = BotObservationBuilder.Build(zeroView, 1);
            var zeroCands = adapter.EnumerateCandidates(zeroObs);
            Assert(zeroCands.Count == 1 && zeroCands[0].CandidateId == "alloc_seq:end_empty",
                $"Zero-resource Lin allocation must ONLY emit alloc_seq:end_empty, got [{string.Join(",", zeroCands.Select(c => c.CandidateId))}]");

            // 2b) 持有 2 源石 0 金券：林的策略支持“卖 1 源石得 3 金、买 1 源石付 1 金”正循环，能够结构化看懂先卖后买并生成 10 步满额可支付 confirm（且绝不为 0 金起手的 buy_* 发出无力支付的 confirm）
            p1.Resources = new ResourceSet { GoldVoucher = 0, Originium = 2, OriginiumShard = 0, Iron = 0, PureOriginium = 0 };
            var resView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            var resObs = BotObservationBuilder.Build(resView, 1);
            var resCands = adapter.EnumerateCandidates(resObs);
            Assert(resCands.Any(c => c.CandidateId == "alloc_seq:partial_end_sell_originium" && c.EffectSummary.CoverageLevel == ValuationCoverageLevel.Full),
                $"2-Originium Lin allocation must emit Full-coverage sell_originium prefix, got [{string.Join(",", resCands.Select(c => c.CandidateId + ":" + c.EffectSummary?.CoverageLevel))}]");
            var fullTradeCand = resCands.FirstOrDefault(c => c.CandidateId == "alloc_seq:best_affordable_full");
            Assert(fullTradeCand != null &&
                   fullTradeCand.Command.Parameters[AllocationSequenceAnswerJson.Parameter].Contains("\"submitKind\":\"confirm\"") &&
                   fullTradeCand.EffectSummary.CoverageLevel == ValuationCoverageLevel.Full,
                $"2-Originium Lin allocation must emit full 10-step sell->buy arbitrage as submitKind=confirm, got [{string.Join(",", resCands.Select(c => c.CandidateId))}]");
            Assert(resCands.All(c => !(c.CandidateId.StartsWith("alloc_seq:confirm_buy_", StringComparison.Ordinal))),
                $"0-Gold Lin allocation must NOT emit confirm starting with unaffordable buy_*, got [{string.Join(",", resCands.Select(c => c.CandidateId))}]");

            // 2c) 协调器无进展重开断路器（P1-02 真实提交流程 + 独立同额请求隔离）：
            // 先对 allocNode 记录一次已接受的 confirm，随后同节点重开须触发断路并强制选 end_action；而独立的新节点（同样 totalExecutions=10）不得被误伤！
            p1.Resources = new ResourceSet { GoldVoucher = 40, Originium = 0, OriginiumShard = 0, Iron = 0, PureOriginium = 0 };
            var richView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            var coord = new BotSeatCoordinator(allocSession.MapQuery, allocSession.ActiveCatalog.ContentDefinitions, allocSession.ActiveCatalog.TextCatalog, allocSession.EffectRegistry);
            coord.RegisterBotSeat(1, Program.CreatePolicy("hard", allocSession.MapQuery), 99, richView.GameId);
            Assert(coord.TryPrepareDecision(richView, 1, out var firstPrep, out string firstSkip),
                $"Expected initial rich Lin allocation TryPrepareDecision to succeed, skip={firstSkip}");
            Assert(firstPrep.SelectedCandidate.Command.Parameters[AllocationSequenceAnswerJson.Parameter].Contains("\"submitKind\":\"confirm\""),
                $"Initial rich Lin allocation must pick confirm (not end_action), got {firstPrep.SelectedCandidate.CandidateId}");
            // 满额序列绝不得同时以 end_action 形式绕过断路器（直接解析真实 JSON sequence 数组长度）
            Assert(firstPrep.AllCandidates.All(c =>
                    {
                        if (c.Command?.Parameters?.TryGetValue(AllocationSequenceAnswerJson.Parameter, out var j) != true ||
                            string.IsNullOrEmpty(j))
                            return true;
                        using var doc = System.Text.Json.JsonDocument.Parse(j);
                        string sk = doc.RootElement.TryGetProperty("submitKind", out var skEl) ? (skEl.GetString() ?? string.Empty) : string.Empty;
                        int seqLen = doc.RootElement.TryGetProperty("sequence", out var seqEl) && seqEl.ValueKind == System.Text.Json.JsonValueKind.Array
                            ? seqEl.GetArrayLength()
                            : 0;
                        return !(string.Equals(sk, "end_action", StringComparison.Ordinal) && seqLen >= 10);
                    }),
                "Full-length allocation sequence must never be emitted with submitKind=end_action");
            coord.RecordSubmissionOutcome(1, firstPrep, new YC.AI.Execution.BotCommandSubmissionOutcome { Accepted = true });

            // R28-P2-01：同节点候选重排（[A,B] -> [B,A]）及等效进度表示（remainingExecutions=7 vs executedExecutions=3）必须命中同一个断路器键
            var reorderedReq = art.InteractionRequests[0];
            reorderedReq.CandidateIds = linOpts.AsEnumerable().Reverse().ToList();
            var reorderedView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            Assert(coord.TryPrepareDecision(reorderedView, 1, out var guardedPrep, out string guardSkip),
                $"Expected loop-breaker TryPrepareDecision to succeed, skip={guardSkip}");
            Assert(guardedPrep.SelectedCandidate.Command.Parameters[AllocationSequenceAnswerJson.Parameter].Contains("\"submitKind\":\"end_action\""),
                $"Allocation loop breaker must force end_action after prior confirm on same node even when candidates are reordered, got {guardedPrep.SelectedCandidate.CandidateId}");
            Assert(guardedPrep.Decision.Diagnostic.ExcludedCandidates.Any(e => e.Reason == "guard:allocation_no_progress_loop"),
                "Allocation loop breaker must record guard:allocation_no_progress_loop in diagnostic exclusions");

            // 等效进度测试：remainingExecutions=7 记为已提交后，再以 executedExecutions=3（totalExecutions=10）重开必须命中同一键
            var progNode = new EffectNodeRuntimeState
            {
                EffectId = "reg01-lin-alloc-prog",
                ParentEffectId = linParent.EffectId,
                EffectTypeId = AllocationEffects.TypeId,
                PlayerId = 1,
                Status = EffectNodeStatus.Blocked,
                FlowStage = "awaiting_allocation"
            };
            linParent.ChildEffectIds.Add(progNode.EffectId);
            art.EffectNodes.Add(progNode);
            art.InteractionRequests.Clear();
            art.InteractionRequests.Add(new InteractionRequest
            {
                RequestId = "reg01-lin-prog-1",
                InteractionId = "reg01-lin-prog-1",
                OwnerEffectId = progNode.EffectId,
                InteractionTypeId = AllocationEffects.InteractionType,
                AnswerSchema = AllocationEffects.AnswerSchema,
                AnsweringPlayerId = 1,
                Status = "open",
                StateRevision = art.StateRevision,
                CandidateIds = new List<string>(linOpts),
                CandidateSetId = "reg01-prog-set",
                CandidateSetVersion = 1,
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "totalExecutions", NormalizedValue.CreateInteger(10),
                    "remainingExecutions", NormalizedValue.CreateInteger(7),
                    "allowEndAction", NormalizedValue.CreateBoolean(true),
                    "rowMaximums", NormalizedValue.CreateObject(
                        linOpts.Select(id => new NormalizedValueEntry { Name = id, Value = NormalizedValue.CreateInteger(10) }).ToList()))
            });
            var progView1 = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            Assert(coord.TryPrepareDecision(progView1, 1, out var progPrep1, out _), "Expected progView1 decision");
            coord.RecordSubmissionOutcome(1, progPrep1, new YC.AI.Execution.BotCommandSubmissionOutcome { Accepted = true });
            art.InteractionRequests[0].PromptParameters = ItemTransferEffectExecutor.Object(
                "totalExecutions", NormalizedValue.CreateInteger(10),
                "executedExecutions", NormalizedValue.CreateInteger(3),
                "allowEndAction", NormalizedValue.CreateBoolean(true),
                "rowMaximums", NormalizedValue.CreateObject(
                    linOpts.Select(id => new NormalizedValueEntry { Name = id, Value = NormalizedValue.CreateInteger(10) }).ToList()));
            var progView2 = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            Assert(coord.TryPrepareDecision(progView2, 1, out var progPrep2, out _), "Expected progView2 decision");
            Assert(progPrep2.SelectedCandidate.Command.Parameters[AllocationSequenceAnswerJson.Parameter].Contains("\"submitKind\":\"end_action\"") &&
                   progPrep2.Decision.Diagnostic.ExcludedCandidates.Any(e => e.Reason == "guard:allocation_no_progress_loop"),
                "R28-P2-01: Equivalent remainingExecutions=7 and executedExecutions=3 (total=10) must hit the same allocation loop-breaker key");

            // 独立的新分配节点（不同 OwnerEffectId，相同 totalExecutions=10）不得被旧节点计数污染
            var otherAllocNode = new EffectNodeRuntimeState
            {
                EffectId = "reg01-lin-alloc-2",
                ParentEffectId = linParent.EffectId,
                EffectTypeId = AllocationEffects.TypeId,
                PlayerId = 1,
                Status = EffectNodeStatus.Blocked,
                FlowStage = "awaiting_allocation"
            };
            linParent.ChildEffectIds.Add(otherAllocNode.EffectId);
            art.EffectNodes.Add(otherAllocNode);
            art.InteractionRequests.Clear();
            art.InteractionRequests.Add(new InteractionRequest
            {
                RequestId = "reg01-lin-req-2",
                InteractionId = "reg01-lin-req-2",
                OwnerEffectId = otherAllocNode.EffectId,
                InteractionTypeId = AllocationEffects.InteractionType,
                AnswerSchema = AllocationEffects.AnswerSchema,
                AnsweringPlayerId = 1,
                Status = "open",
                StateRevision = art.StateRevision,
                CandidateIds = new List<string>(linOpts),
                CandidateSetId = "reg01-cand-set-2",
                CandidateSetVersion = 1,
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "totalExecutions", NormalizedValue.CreateInteger(10),
                    "allowEndAction", NormalizedValue.CreateBoolean(true),
                    "rowMaximums", NormalizedValue.CreateObject(
                        linOpts.Select(id => new NormalizedValueEntry { Name = id, Value = NormalizedValue.CreateInteger(10) }).ToList()))
            });
            var secondReqView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            Assert(coord.TryPrepareDecision(secondReqView, 1, out var indepPrep, out string indepSkip),
                $"Independent allocation request must succeed, skip={indepSkip}");
            Assert(indepPrep.SelectedCandidate.Command.Parameters[AllocationSequenceAnswerJson.Parameter].Contains("\"submitKind\":\"confirm\""),
                $"Independent allocation request with same totalExecutions=10 must NOT be blocked by prior node, got {indepPrep.SelectedCandidate.CandidateId}");

            // 2d) P1-01：选项 ID 不匹配导致 Uncovered 时，在 allowEnd=true 下绝不得把未知费用当零费用生成 confirm
            var unknownOpts = new List<string> { "unknown_row_c", "unknown_row_d" };
            art.InteractionRequests.Clear();
            art.InteractionRequests.Add(new InteractionRequest
            {
                RequestId = "reg01-unknown-alloc",
                InteractionId = "reg01-unknown-alloc",
                OwnerEffectId = otherAllocNode.EffectId,
                InteractionTypeId = AllocationEffects.InteractionType,
                AnswerSchema = AllocationEffects.AnswerSchema,
                AnsweringPlayerId = 1,
                Status = "open",
                StateRevision = art.StateRevision,
                CandidateIds = unknownOpts,
                CandidateSetId = "reg01-unknown-set",
                CandidateSetVersion = 1,
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "totalExecutions", NormalizedValue.CreateInteger(2),
                    "allowEndAction", NormalizedValue.CreateBoolean(true),
                    "rowMaximums", NormalizedValue.CreateObject(
                        unknownOpts.Select(id => new NormalizedValueEntry { Name = id, Value = NormalizedValue.CreateInteger(2) }).ToList()))
            });
            var unkView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            var unkCands = adapter.EnumerateCandidates(BotObservationBuilder.Build(unkView, 1));
            Assert(unkCands.Count == 1 && unkCands[0].CandidateId == "alloc_seq:end_empty",
                $"Uncovered allocation rows with allowEnd=true must ONLY emit end_empty (never confirm), got [{string.Join(",", unkCands.Select(c => c.CandidateId))}]");

            // 2e) R28-P1-01：实时节点部分解析失败（A 有效、B 分组为空）、重复 ID、以及单未知候选禁止回退整体摘要
            var specAnReg01 = new EffectSpecValuationAnalyzer(allocSession.MapQuery);
            var partialNode = new EffectNodeRuntimeState
            {
                EffectId = "reg01-partial-alloc",
                ParentEffectId = linParent.EffectId,
                EffectTypeId = AllocationEffects.TypeId,
                PlayerId = 1,
                Status = EffectNodeStatus.Blocked,
                FlowStage = "awaiting_allocation",
                NormalizedArguments = ItemTransferEffectExecutor.Object("totalExecutions", NormalizedValue.CreateInteger(1)),
                AllocationOptions = new List<AllocationOptionV1>
                {
                    new AllocationOptionV1 { Id = "opt_a", MaxExecutions = 1 },
                    new AllocationOptionV1 { Id = "opt_b", MaxExecutions = 1 }
                },
                NestedGroupSizes = new List<int> { 1, 0 },
                NestedEffects = new List<EffectSpecRuntimeState>
                {
                    new EffectSpecRuntimeState { EffectTypeId = ResourceEffectTypeIds.Gain, NormalizedArguments = ItemTransferEffectExecutor.Object("resourceType", NormalizedValue.CreateString("gold_voucher"), "amount", NormalizedValue.CreateInteger(5)) }
                }
            };
            art.EffectNodes.Add(partialNode);
            art.InteractionRequests.Clear();
            art.InteractionRequests.Add(new InteractionRequest
            {
                RequestId = "reg01-partial-req",
                InteractionId = "reg01-partial-req",
                OwnerEffectId = partialNode.EffectId,
                InteractionTypeId = AllocationEffects.InteractionType,
                AnswerSchema = AllocationEffects.AnswerSchema,
                AnsweringPlayerId = 1,
                Status = "open",
                StateRevision = art.StateRevision,
                CandidateIds = new List<string> { "opt_a", "opt_b" },
                CandidateSetId = "reg01-partial-set",
                CandidateSetVersion = 1,
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "totalExecutions", NormalizedValue.CreateInteger(1),
                    "allowEndAction", NormalizedValue.CreateBoolean(true),
                    "rowMaximums", NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                    {
                        new NormalizedValueEntry { Name = "opt_a", Value = NormalizedValue.CreateInteger(1) },
                        new NormalizedValueEntry { Name = "opt_b", Value = NormalizedValue.CreateInteger(1) }
                    }))
            });
            var partialView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            var partialReqView = partialView.Interactions[0];
            bool partialResolved = specAnReg01.TryResolveAllocationOptionSpecs(allocSession.EffectRegistry, ast, partialView, partialReqView, 1, out var partialDict);
            Assert(!partialResolved && (partialDict == null || partialDict.Count == 0),
                $"R28-P1-01: Partial failure (empty group B) must fail atomically with empty dict, got ok={partialResolved}, count={partialDict?.Count ?? 0}");
            var partialCands = adapter.EnumerateCandidates(BotObservationBuilder.Build(partialView, 1));
            Assert(partialCands.Count == 1 && partialCands[0].CandidateId == "alloc_seq:end_empty",
                $"R28-P1-01: Partial allocation parse failure with allowEnd=true must ONLY emit end_empty, got [{string.Join(",", partialCands.Select(c => c.CandidateId))}]");

            // 单未知候选 + 有效整体节点：allowEnd=true 时绝不得拿整体节点 Full 摘要赋给未知候选
            var validSingleLiveNode = new EffectNodeRuntimeState
            {
                EffectId = "reg01-single-mismatch",
                ParentEffectId = linParent.EffectId,
                EffectTypeId = AllocationEffects.TypeId,
                PlayerId = 1,
                Status = EffectNodeStatus.Blocked,
                FlowStage = "awaiting_allocation",
                NormalizedArguments = ItemTransferEffectExecutor.Object("totalExecutions", NormalizedValue.CreateInteger(1)),
                AllocationOptions = new List<AllocationOptionV1> { new AllocationOptionV1 { Id = "real_opt", MaxExecutions = 1 } },
                NestedGroupSizes = new List<int> { 1 },
                NestedEffects = new List<EffectSpecRuntimeState>
                {
                    new EffectSpecRuntimeState { EffectTypeId = ResourceEffectTypeIds.Gain, NormalizedArguments = ItemTransferEffectExecutor.Object("resourceType", NormalizedValue.CreateString("gold_voucher"), "amount", NormalizedValue.CreateInteger(5)) }
                }
            };
            art.EffectNodes.Add(validSingleLiveNode);
            art.InteractionRequests[0].OwnerEffectId = validSingleLiveNode.EffectId;
            art.InteractionRequests[0].CandidateIds = new List<string> { "unknown_only_opt" };
            art.InteractionRequests[0].PromptParameters = ItemTransferEffectExecutor.Object(
                "totalExecutions", NormalizedValue.CreateInteger(1),
                "allowEndAction", NormalizedValue.CreateBoolean(true),
                "rowMaximums", NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry { Name = "unknown_only_opt", Value = NormalizedValue.CreateInteger(1) }
                }));
            var singleMisView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            var singleMisCands = adapter.EnumerateCandidates(BotObservationBuilder.Build(singleMisView, 1));
            Assert(singleMisCands.Count == 1 && singleMisCands[0].CandidateId == "alloc_seq:end_empty",
                $"R28-P1-01: Single unknown candidate with valid live node must NOT fallback to allocOverall Full summary, got [{string.Join(",", singleMisCands.Select(c => c.CandidateId))}]");

            // 2f) R28-P1-02：嵌套 Condition 先付 5 金再返 5 金 +2 分在 0 金时必须识别前置峰值成本 -5，不得放行 confirm；同时校验分数支付 CanAffordDelta
            p1.Resources = new ResourceSet { GoldVoucher = 0, Originium = 0, OriginiumShard = 0, Iron = 0, PureOriginium = 0 };
            var nestedCondSpec = new EffectSpec
            {
                EffectTypeId = EffectTypeIds.Condition,
                NormalizedArguments = ItemTransferEffectExecutor.Object("optional", NormalizedValue.CreateBoolean(true)),
                NestedEffectGroups = new List<List<EffectSpec>>
                {
                    new List<EffectSpec>
                    {
                        new EffectSpec { EffectTypeId = ResourceEffectTypeIds.Pay, NormalizedArguments = ItemTransferEffectExecutor.Object("resourceType", NormalizedValue.CreateString("gold_voucher"), "amount", NormalizedValue.CreateInteger(5)) }
                    },
                    new List<EffectSpec>
                    {
                        new EffectSpec { EffectTypeId = ResourceEffectTypeIds.Gain, NormalizedArguments = ItemTransferEffectExecutor.Object("resourceType", NormalizedValue.CreateString("gold_voucher"), "amount", NormalizedValue.CreateInteger(5)) },
                        new EffectSpec { EffectTypeId = ResourceEffectTypeIds.GainScore, NormalizedArguments = ItemTransferEffectExecutor.Object("amount", NormalizedValue.CreateInteger(2)) }
                    }
                }
            };
            var nestedPayRefundNode = new EffectNodeRuntimeState
            {
                EffectId = "reg01-nested-cond-alloc",
                ParentEffectId = linParent.EffectId,
                EffectTypeId = AllocationEffects.TypeId,
                PlayerId = 1,
                Status = EffectNodeStatus.Blocked,
                FlowStage = "awaiting_allocation",
                NormalizedArguments = ItemTransferEffectExecutor.Object("totalExecutions", NormalizedValue.CreateInteger(1)),
                AllocationOptions = new List<AllocationOptionV1> { new AllocationOptionV1 { Id = "pay5_refund5_score", MaxExecutions = 1 } },
                NestedGroupSizes = new List<int> { 1 },
                NestedEffects = new List<EffectSpecRuntimeState>
                {
                    new EffectSpecRuntimeState
                    {
                        EffectTypeId = EffectTypeIds.Condition,
                        NormalizedArguments = ItemTransferEffectExecutor.Object("optional", NormalizedValue.CreateBoolean(true)),
                        NestedGroupSizes = new List<int> { 1, 2 },
                        NestedEffects = new List<EffectSpecRuntimeState>
                        {
                            new EffectSpecRuntimeState { EffectTypeId = ResourceEffectTypeIds.Pay, NormalizedArguments = ItemTransferEffectExecutor.Object("resourceType", NormalizedValue.CreateString("gold_voucher"), "amount", NormalizedValue.CreateInteger(5)) },
                            new EffectSpecRuntimeState { EffectTypeId = ResourceEffectTypeIds.Gain, NormalizedArguments = ItemTransferEffectExecutor.Object("resourceType", NormalizedValue.CreateString("gold_voucher"), "amount", NormalizedValue.CreateInteger(5)) },
                            new EffectSpecRuntimeState { EffectTypeId = ResourceEffectTypeIds.GainScore, NormalizedArguments = ItemTransferEffectExecutor.Object("amount", NormalizedValue.CreateInteger(2)) }
                        }
                    }
                }
            };
            var nestedUpfront = specAnReg01.ComputeRecursiveUpfrontCost(
                new[] { nestedCondSpec },
                allocSession.Session.ProjectFor(GameStateViewer.Player(1)),
                1, 2, new ValueProfileService(ValueProfileFactory.CreateDefault()),
                isCleanupContext: false,
                effectRegistry: allocSession.EffectRegistry,
                previewState: ast,
                overflowActionValue: 10.0);
            Assert(nestedUpfront.GoldVoucher <= -5,
                $"R28-P1-02: ComputeRecursiveUpfrontCost must capture nested Condition pay-5-refund-5 upfront peak (GoldVoucher<=-5), got {nestedUpfront.GoldVoucher}");
            art.EffectNodes.Add(nestedPayRefundNode);
            art.InteractionRequests[0].OwnerEffectId = nestedPayRefundNode.EffectId;
            art.InteractionRequests[0].CandidateIds = new List<string> { "pay5_refund5_score" };
            art.InteractionRequests[0].PromptParameters = ItemTransferEffectExecutor.Object(
                "totalExecutions", NormalizedValue.CreateInteger(1),
                "allowEndAction", NormalizedValue.CreateBoolean(true),
                "rowMaximums", NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry { Name = "pay5_refund5_score", Value = NormalizedValue.CreateInteger(1) }
                }));
            var nestedView = allocSession.Session.ProjectFor(GameStateViewer.Player(1));
            var nestedCands = adapter.EnumerateCandidates(BotObservationBuilder.Build(nestedView, 1));
            Assert(nestedCands.Count == 1 && nestedCands[0].CandidateId == "alloc_seq:end_empty",
                $"R28-P1-02: 0-Gold player must NOT confirm nested Condition(pay 5 gold -> refund 5 gold + 2 score), got [{string.Join(",", nestedCands.Select(c => c.CandidateId))}]");
            Assert(!EffectSpecValuationAnalyzer.CanAffordDelta(p1.Resources, new AssetDelta { Score = -2 }, currentScore: 1) &&
                   EffectSpecValuationAnalyzer.CanAffordDelta(p1.Resources, new AssetDelta { Score = -2 }, currentScore: 2),
                "R28-P1-02: CanAffordDelta must enforce negative Score payment against currentScore");
        }

        private static void TestRegEnterpriseValuationAndProgression()
        {
            var session = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = Path.GetFullPath("Assets/StreamingAssets/Content/core"),
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise" },
                PlayerCount = 4,
                GameId = "reg02-enterprise-val",
                ExplicitSeed = 20261221
            });
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            view.Round = 2;
            var previewState = GameStateViewProjector.ToClientState(view);
            if (previewState.EffectRuntime == null) previewState.EffectRuntime = new EffectRuntimeState();

            var profile = ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: true);
            var vp = new ValueProfileService(profile);
            var entVal = new EnterpriseAndFacilityValuationService(session.EffectRegistry);

            // 1) 莱茵生命在未绑定科室板（如开局选企阶段）时，L2~L5 与 T1 ContentCapabilityInspector 均不得归零
            for (int lv = 2; lv <= 5; lv++)
            {
                double v = entVal.EstimateEnterpriseLevelValue(previewState, view, 1, string.Empty, "enterprise.rhine_lab", lv, vp, out _, out _, 10.0);
                Assert(v > 0.0, $"Rhine Lab draft/unbound L{lv} must be > 0, got {v:F3}");
            }
            double rhineRaw = entVal.EvaluateEnterpriseUpgradeRawProgressionValue(previewState, view, 1, string.Empty, "enterprise.rhine_lab", 0, 0.0, vp, 10.0);
            Assert(rhineRaw > 14.0, $"Rhine Lab RawProg(lv=0) must be > 14, got {rhineRaw:F3}");
            var capInsp = new ContentCapabilityInspector(session.ActiveCatalog.ContentDefinitions, session.EffectRegistry, new EffectSpecValuationAnalyzer(session.MapQuery), entVal);
            double rhineT1 = capInsp.ScoreEnterpriseT1OpeningValue(previewState, view, 1, string.Empty, "enterprise.rhine_lab", vp, 12.0, null, out var rhineFeat, 10.0);
            Assert(rhineFeat.UpperTrackScore > 15.0 && rhineT1 > 20.0,
                $"Rhine Lab T1 Draft must see department rewards (UpperTrack>15, T1>20), got Upper={rhineFeat.UpperTrackScore:F3}, T1={rhineT1:F3}");

            // 2) 罗德岛 L4 在弃牌区为空时：前瞻估值（ignoreCurrentAffordability=true）须回退 PreviewValuation (>8)，但实战执行（false）仍应返回 false
            double rhodesL4 = entVal.EstimateEnterpriseLevelValue(previewState, view, 1, string.Empty, "enterprise.rhodes_island", 4, vp, out _, out _, 10.0);
            Assert(rhodesL4 > 8.0, $"Rhodes Island L4 lookahead value must be > 8 even with empty discard, got {rhodesL4:F3}");
            bool rhodesLive = entVal.TryPreviewEnterpriseAbilitySummary(
                previewState, view, 1, 2, string.Empty, "enterprise.rhodes_island.level_4.special", vp,
                out _, ignoreCurrentAffordability: false, overflowActionValue: 10.0);
            Assert(!rhodesLive, "Rhodes Island L4 live preview (ignoreCurrentAffordability=false) must stay false when discard is empty");

            // 3) 雷神工业 L3/L5 前瞻估值须落在合理边际区间（不早退到 3.43，也不过估盖过约翰老妈）
            double rayL3 = entVal.EstimateEnterpriseLevelValue(previewState, view, 1, string.Empty, "enterprise.raythean", 3, vp, out _, out _, 10.0);
            double rayL5 = entVal.EstimateEnterpriseLevelValue(previewState, view, 1, string.Empty, "enterprise.raythean", 5, vp, out _, out _, 10.0);
            Assert(rayL3 > 4.5 && rayL3 < 14.0, $"Raythean L3 lookahead must be in (4.5, 14), got {rayL3:F3}");
            Assert(rayL5 > 15.0 && rayL5 < 24.0, $"Raythean L5 lookahead must be in (15, 24), got {rayL5:F3}");

            // 4) 富森银行 L2 为空级：curLv=1 时应吃到 nextLvEmpty 前瞻加成
            double fussenWithBoost = entVal.EvaluateEnterpriseUpgradeRawProgressionValue(previewState, view, 1, string.Empty, "enterprise.fussen_bank", 1, 0.0, vp, 10.0);
            var noBoostProfile = ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: true);
            noBoostProfile.FormulaTuning.EnterpriseEmptyLv1LookaheadBoost = 0.0;
            double fussenNoBoost = entVal.EvaluateEnterpriseUpgradeRawProgressionValue(previewState, view, 1, string.Empty, "enterprise.fussen_bank", 1, 0.0, new ValueProfileService(noBoostProfile), 10.0);
            Assert(fussenWithBoost > fussenNoBoost + 3.0,
                $"Fussen Bank curLv=1 (L2 empty) must receive nextLvEmpty boost: with={fussenWithBoost:F3}, without={fussenNoBoost:F3}");

            // 5) 已有高特效（如海德 L4=37.5）时，互补企业（如黑钢 L3->L4）仍保留可观推进估值
            double bsComp = entVal.EvaluateEnterpriseUpgradeRawProgressionValue(previewState, view, 1, string.Empty, "enterprise.blacksteel", 3, 37.5, vp, 10.0);
            Assert(bsComp > 8.0, $"Complementary enterprise (Blacksteel curLv=3 with curBestSpecial=37.5) must retain > 8.0 progression, got {bsComp:F3}");

            // 6) 约翰老妈 L4（付 25 金换 3 分）在前瞻/开局选企时须按解锁后中后期曲线估值，即使在 R1 极端高金价下也不得被当轮裁空归零（P1-08）
            double mamaL4 = entVal.EstimateEnterpriseLevelValue(previewState, view, 1, string.Empty, "enterprise.mama_johns", 4, vp, out _, out _, 10.0);
            double mamaT1 = capInsp.ScoreEnterpriseT1OpeningValue(previewState, view, 1, string.Empty, "enterprise.mama_johns", vp, 12.0, null, out var mamaFeat, 10.0);
            Assert(mamaL4 > 15.0 && mamaT1 > 22.0,
                $"Mama John's L4 & T1 Draft must value late gold->VP outlet (L4>15, T1>22), got L4={mamaL4:F3}, T1={mamaT1:F3}, Upper={mamaFeat.UpperTrackScore:F3}");

            var extremeGoldProf = ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: true);
            extremeGoldProf.RoundConversionCurves[AssetValueKind.GoldVoucher] = new[] { 1.80, 1.80, 1.80, 0.20, 0.0, -0.20, -0.50, -0.80 };
            var extremeGoldVp = new ValueProfileService(extremeGoldProf);
            view.Round = 1;
            double mamaL4ExtremeR1 = entVal.EstimateEnterpriseLevelValue(previewState, view, 1, string.Empty, "enterprise.mama_johns", 4, extremeGoldVp, out _, out _, 10.0);
            double mamaT1ExtremeR1 = capInsp.ScoreEnterpriseT1OpeningValue(previewState, view, 1, string.Empty, "enterprise.mama_johns", extremeGoldVp, 12.0, null, out var mamaExtremeFeat, 10.0);
            Assert(mamaL4ExtremeR1 > 12.0 && mamaT1ExtremeR1 > 18.0 && mamaExtremeFeat.UpperTrackScore > 12.0,
                $"R28-P1-05: Both EnterpriseValuation & ContentCapabilityInspector must recover late-round Mama John's L4 value under extreme R1 gold curve: L4={mamaL4ExtremeR1:F3}, T1={mamaT1ExtremeR1:F3}, Upper={mamaExtremeFeat.UpperTrackScore:F3}");
        }

        private static void TestRegEnterpriseTrackDpBudgetOrderingAndDispatch()
        {
            var session = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = Path.GetFullPath("Assets/StreamingAssets/Content/core"),
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise" },
                PlayerCount = 4,
                GameId = "reg03-track-dp",
                ExplicitSeed = 20261221
            });
            var view = session.Session.ProjectFor(GameStateViewer.Player(1));
            var profile = ValueProfileFactory.CreateFixedReferenceBaseline();
            var vp = new ValueProfileService(profile);
            var specAnalyzer = new EffectSpecValuationAnalyzer(session.MapQuery);
            var entVal = new EnterpriseAndFacilityValuationService(session.EffectRegistry, specAnalyzer);
            var capInsp = new ContentCapabilityInspector(session.ActiveCatalog.ContentDefinitions, session.EffectRegistry, specAnalyzer, entVal);

            // 1) 尾盘 R8 紧预算 (B=1)：L4->L5 立即直分不得打折，严格按 富森(+3分) > 海德(+2分) > 雷神(+1分) > 罗德岛(特派) 排序
            view.Round = 8;
            var previewR8 = GameStateViewProjector.ToClientState(view);
            if (previewR8.EffectRuntime == null) previewR8.EffectRuntime = new EffectRuntimeState();
            var statesR8 = new List<EnterpriseSeatState>
            {
                new EnterpriseSeatState("ent-fb", "enterprise.fussen_bank", 4),
                new EnterpriseSeatState("ent-hb", "enterprise.hyde_brothers", 4),
                new EnterpriseSeatState("ent-rt", "enterprise.raythean", 3),
                new EnterpriseSeatState("ent-ri", "enterprise.rhodes_island", 4)
            };
            var planR8 = entVal.BuildUpgradeTrackPlan(previewR8, view, 1, statesR8, vp, 10.0);
            double sFb = entVal.EvaluateUpgradeTargetScoreWithPlan(planR8, "ent-fb", 1.0, vp);
            double sHb = entVal.EvaluateUpgradeTargetScoreWithPlan(planR8, "ent-hb", 1.0, vp);
            double sRt = entVal.EvaluateUpgradeTargetScoreWithPlan(planR8, "ent-rt", 1.0, vp);
            double sRi = entVal.EvaluateUpgradeTargetScoreWithPlan(planR8, "ent-ri", 1.0, vp);
            Assert(sFb > sHb && sHb > sRt && sRt > sRi,
                $"R8 B=1 strict VP order failed: fb={sFb:F2}, hb={sHb:F2}, rt={sRt:F2}, ri={sRi:F2}");

            double baseRef = vp.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, 8, isExchange: false).TotalValue;
            double deltaKeep1 = entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(
                previewR8, view, 1, statesR8, vp, 1, 10.0, false, estimatedRemainingUpgrades: 1.0, isExtraAcquisition: false);
            Assert(baseRef + deltaKeep1 >= 34.0,
                $"R8 B=1 upgrade at Fussen L4->L5 (+3 VP=36) must not be discounted by 30%: total={baseRef + deltaKeep1:F2}");

            // 2) 前期 R2 宽预算 (B=8)：两者都能放进预算时，优先解锁海德 L4 强特效，而非急于提走雷神 L1->L2 (+1 立即分)
            view.Round = 2;
            var previewR2 = GameStateViewProjector.ToClientState(view);
            if (previewR2.EffectRuntime == null) previewR2.EffectRuntime = new EffectRuntimeState();
            var statesR2 = new List<EnterpriseSeatState>
            {
                new EnterpriseSeatState("ent-hb2", "enterprise.hyde_brothers", 3),
                new EnterpriseSeatState("ent-rt2", "enterprise.raythean", 1)
            };
            var planR2 = entVal.BuildUpgradeTrackPlan(previewR2, view, 1, statesR2, vp, 10.0);
            double sHbEarly = entVal.EvaluateUpgradeTargetScoreWithPlan(planR2, "ent-hb2", 8.0, vp);
            double sRtEarly = entVal.EvaluateUpgradeTargetScoreWithPlan(planR2, "ent-rt2", 8.0, vp);
            Assert(sHbEarly > sRtEarly,
                $"R2 ample budget (B=8) should prioritize unlocking Hyde L4 special over cashing Raythean L2 +1VP early: hb={sHbEarly:F2}, rt={sRtEarly:F2}");

            // 3) 干员特派额外升级估值（checkCurrentAffordability=false）：缺预算时凯尔希估值远高于企业全满/过饱和局面
            var viewDispatch = session.Session.ProjectFor(GameStateViewer.Player(1));
            viewDispatch.Round = 4;
            void SetPlayerEnterpriseTrackLevels(GameStateView v, (string DefId, int Lv)[] entries)
            {
                v.ItemZones.Zones.RemoveAll(z => z?.Zone != null && z.Zone.TemplateId == "core.zone.board_marker_track" && z.Zone.OwnerPlayerId == 1);
                for (int idx = 0; idx < entries.Length; idx++)
                {
                    string eid = "reg03-ent-" + idx;
                    string zid = "reg03-track-" + idx;
                    v.ItemZones.Items.Add(new ItemInstanceState { ItemId = eid, DefinitionId = entries[idx].DefId, ZoneId = "enterprise_display" });
                    v.ItemZones.Zones.Add(new ZoneStateView
                    {
                        Zone = new ZoneInstanceState
                        {
                            ZoneId = zid,
                            ParentKind = ZoneParentKind.Item,
                            ParentId = eid,
                            TemplateId = "core.zone.board_marker_track",
                            LocalZoneId = "cooperation_1",
                            OwnerPlayerId = 1
                        }
                    });
                    v.ItemZones.Items.Add(new ItemInstanceState
                    {
                        ItemId = "reg03-mk-" + idx,
                        DefinitionId = "core.marker",
                        ZoneId = zid,
                        SlotId = "level_" + entries[idx].Lv
                    });
                }
            }

            SetPlayerEnterpriseTrackLevels(viewDispatch, new[]
            {
                ("enterprise.fussen_bank", 4),
                ("enterprise.hyde_brothers", 4),
                ("enterprise.mama_johns", 4),
                ("enterprise.raythean", 3)
            });
            var prevDispStarved = GameStateViewProjector.ToClientState(viewDispatch);
            if (prevDispStarved.EffectRuntime == null) prevDispStarved.EffectRuntime = new EffectRuntimeState();
            var ctxStarved = new StrategicContext { EnterpriseFocus = new EnterpriseFocusPlan { EstimatedRemainingUpgrades = 1.0 } };
            double kaltsitStarved = capInsp.EstimateCharacterDefinitionValue(
                prevDispStarved, viewDispatch, 1, "operator.kaltsit", vp, ctxStarved, checkCurrentAffordability: false, isExtraUpgradeAcquisition: true);

            var viewSaturated = session.Session.ProjectFor(GameStateViewer.Player(1));
            viewSaturated.Round = 4;
            SetPlayerEnterpriseTrackLevels(viewSaturated, new[]
            {
                ("enterprise.fussen_bank", 5),
                ("enterprise.hyde_brothers", 5),
                ("enterprise.mama_johns", 5),
                ("enterprise.raythean", 5)
            });
            var prevDispSat = GameStateViewProjector.ToClientState(viewSaturated);
            if (prevDispSat.EffectRuntime == null) prevDispSat.EffectRuntime = new EffectRuntimeState();
            var ctxSat = new StrategicContext { EnterpriseFocus = new EnterpriseFocusPlan { EstimatedRemainingUpgrades = 8.0 } };
            double kaltsitSaturated = capInsp.EstimateCharacterDefinitionValue(
                prevDispSat, viewSaturated, 1, "operator.kaltsit", vp, ctxSat, checkCurrentAffordability: false, isExtraUpgradeAcquisition: true);

            Assert(kaltsitStarved > kaltsitSaturated + 35.0,
                $"Operator Dispatch Kal'tsit value must reflect DP extra upgrade margin: starved={kaltsitStarved:F2}, saturated={kaltsitSaturated:F2}");

            // 3b) P1-07 退回已有升级源 vs 获取新增升级源必须分离：Cap=1, B=1 时新增边际 DP(2)-DP(1)=0，丢失已有来源边际 DP(1)-DP(0)>20
            var viewCap1 = session.Session.ProjectFor(GameStateViewer.Player(1));
            viewCap1.Round = 8;
            SetPlayerEnterpriseTrackLevels(viewCap1, new[]
            {
                ("enterprise.fussen_bank", 4),
                ("enterprise.hyde_brothers", 5),
                ("enterprise.mama_johns", 5),
                ("enterprise.raythean", 5)
            });
            var prevCap1 = GameStateViewProjector.ToClientState(viewCap1);
            if (prevCap1.EffectRuntime == null) prevCap1.EffectRuntime = new EffectRuntimeState();
            var statesCap1 = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(viewCap1, 1);
            double extraCap1B1 = entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevCap1, viewCap1, 1, statesCap1, vp, 1, 10.0, false, estimatedRemainingUpgrades: 1.0, isExtraAcquisition: true);
            double keepCap1B1 = entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevCap1, viewCap1, 1, statesCap1, vp, 1, 10.0, false, estimatedRemainingUpgrades: 1.0, isExtraAcquisition: false);
            Assert(keepCap1B1 > extraCap1B1 + 20.0,
                $"P1-07: Losing existing upgrade source at Cap=1,B=1 must exceed extra acquisition margin by >20: keep={keepCap1B1:F2}, extra={extraCap1B1:F2}");

            // 3c) P1-06 & R28-P1-04：全满 3 步升级完整冲销 + Cap=1 部分溢出在高倍率下限幅不得吞掉溢出冲销
            var statesAllFull = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(viewSaturated, 1);
            double baseRefR4 = vp.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, 4, isExchange: false).TotalValue;
            double full3Delta = entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevDispSat, viewSaturated, 1, statesAllFull, vp, 3, 10.0, false, 4.0, false);
            Assert(Math.Abs(full3Delta + 3.0 * baseRefR4) < 1e-4,
                $"P1-06: 3 upgrades on all-full enterprises must cancel full -3*baseRef ({-3.0 * baseRefR4:F2}), got {full3Delta:F2}");

            var highDispProf = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: true);
            highDispProf.FormulaTuning.EnterpriseExtraDispatchScale = 1.80;
            var highDispVp = new ValueProfileService(highDispProf);
            double baseRefCap1 = highDispVp.EvaluateDelta(new AssetDelta { EnterpriseUpgradeCount = 1 }, 8, isExchange: false).TotalValue;
            double totK1 = baseRefCap1 * 1 + entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevCap1, viewCap1, 1, statesCap1, highDispVp, 1, 10.0, false, 0.0, isExtraAcquisition: true);
            double totK2 = baseRefCap1 * 2 + entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevCap1, viewCap1, 1, statesCap1, highDispVp, 2, 10.0, false, 0.0, isExtraAcquisition: true);
            double totK3 = baseRefCap1 * 3 + entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevCap1, viewCap1, 1, statesCap1, highDispVp, 3, 10.0, false, 0.0, isExtraAcquisition: true);
            double totK5 = baseRefCap1 * 5 + entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevCap1, viewCap1, 1, statesCap1, highDispVp, 5, 10.0, false, 0.0, isExtraAcquisition: true);
            Assert(Math.Abs(totK2 - totK1) < 1e-4 && Math.Abs(totK3 - totK1) < 1e-4 && Math.Abs(totK5 - totK1) < 1e-4,
                $"R28-P1-04: Overflow upgrades beyond Cap=1 must add 0 net total value even at EnterpriseExtraDispatchScale=1.80: k1={totK1:F2}, k2={totK2:F2}, k3={totK3:F2}, k5={totK5:F2}");

            // 3c2) R28-P2-03：未来已有来源退回/保留（isImmediateExecution=false）在预算不足（B=0.5 < k=2）时不得将预算抬升到 k
            double immB05K2 = entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevDispStarved, viewDispatch, 1, EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(viewDispatch, 1), vp, 2, 10.0, false, estimatedRemainingUpgrades: 0.5, isExtraAcquisition: false, isImmediateExecution: true);
            double futB05K2 = entVal.EvaluateBestEnterpriseUpgradeProgressionDelta(prevDispStarved, viewDispatch, 1, EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(viewDispatch, 1), vp, 2, 10.0, false, estimatedRemainingUpgrades: 0.5, isExtraAcquisition: false, isImmediateExecution: false);
            Assert(immB05K2 > futB05K2 + 8.0,
                $"R28-P2-03: Future keep/return (isImmediateExecution=false) at B=0.5,k=2 must NOT inflate bHigh to k: imm={immB05K2:F2}, fut={futB05K2:F2}");

            // 3d) P1-05 & R28-P1-03：统一目标玩家（含 targetPlayer 整数与稳定引用）、降级/0级、以及行上限 0 在潜力统计器与实际估值器中完全一致
            var testSpecs = new List<EffectSpec>
            {
                new EffectSpec { EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise, NormalizedArguments = ItemTransferEffectExecutor.Object("targetPlayerId", NormalizedValue.CreateInteger(2), "levels", NormalizedValue.CreateInteger(2)) },
                new EffectSpec { EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise, NormalizedArguments = ItemTransferEffectExecutor.Object("targetPlayer", NormalizedValue.CreateInteger(2), "levels", NormalizedValue.CreateInteger(2)) },
                new EffectSpec { EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise, NormalizedArguments = ItemTransferEffectExecutor.Object("targetPlayer", NormalizedValue.CreateStableReference("player", "2"), "levels", NormalizedValue.CreateInteger(2)) },
                new EffectSpec { EffectTypeId = YC.Domain.Enterprises.EnterpriseEffectExecutor.ChangeLevelTypeId, NormalizedArguments = ItemTransferEffectExecutor.Object("levelDelta", NormalizedValue.CreateInteger(-1)) },
                new EffectSpec { EffectTypeId = YC.Domain.Enterprises.EnterpriseEffectExecutor.ChangeLevelTypeId, NormalizedArguments = ItemTransferEffectExecutor.Object("levelDelta", NormalizedValue.CreateInteger(0)) }
            };
            Assert(ContentCapabilityInspector.CountEnterpriseUpgradesInSpecs(testSpecs, out _, selfPlayerId: 1) == 0,
                "R28-P1-03: Opponent targetPlayer/targetPlayerId/StableRef, downgrade, and zero-delta must contribute 0 self upgrades in CountEnterpriseUpgradesInSpecs");
            var analyzedZeroUpg = specAnalyzer.AnalyzeSpecs(testSpecs, viewDispatch, 1, 4, vp);
            Assert(analyzedZeroUpg.SelfDelta.EnterpriseUpgradeCount == 0,
                $"R28-P1-03: EffectSpecValuationAnalyzer must also count 0 self upgrades for opponent/downgrade/zero specs, got {analyzedZeroUpg.SelfDelta.EnterpriseUpgradeCount}");
            var allocSpecZeroCap = new EffectSpec
            {
                EffectTypeId = AllocationEffects.TypeId,
                NormalizedArguments = ItemTransferEffectExecutor.Object("totalExecutions", NormalizedValue.CreateInteger(3)),
                AllocationOptions = new List<AllocationOptionV1> { new AllocationOptionV1 { Id = "disabled_row", MaxExecutions = 0 } },
                NestedEffectGroups = new List<List<EffectSpec>>
                {
                    new List<EffectSpec> { new EffectSpec { EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise, NormalizedArguments = ItemTransferEffectExecutor.Object("levels", NormalizedValue.CreateInteger(2)) } }
                }
            };
            Assert(ContentCapabilityInspector.CountEnterpriseUpgradesInSpecs(new[] { allocSpecZeroCap }, out _, selfPlayerId: 1) == 0,
                "R28-P1-03: Allocation row with MaxExecutions=0 must yield 0 upgrades in CountEnterpriseUpgradesInSpecs (matching EffectSpecValuationAnalyzer)");
            Assert(specAnalyzer.AnalyzeSpecs(new[] { allocSpecZeroCap }, viewDispatch, 1, 4, vp).SelfDelta.EnterpriseUpgradeCount == 0,
                "R28-P1-03: Allocation row with MaxExecutions=0 must yield 0 upgrades in EffectSpecValuationAnalyzer");
            var allocSpec1 = new EffectSpec
            {
                EffectTypeId = AllocationEffects.TypeId,
                NormalizedArguments = ItemTransferEffectExecutor.Object("totalExecutions", NormalizedValue.CreateInteger(1)),
                AllocationOptions = new List<AllocationOptionV1> { new AllocationOptionV1 { Id = "r1", MaxExecutions = 1 }, new AllocationOptionV1 { Id = "r2", MaxExecutions = 1 } },
                NestedEffectGroups = new List<List<EffectSpec>>
                {
                    new List<EffectSpec> { new EffectSpec { EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise, NormalizedArguments = ItemTransferEffectExecutor.Object("levels", NormalizedValue.CreateInteger(1)) } },
                    new List<EffectSpec> { new EffectSpec { EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise, NormalizedArguments = ItemTransferEffectExecutor.Object("levels", NormalizedValue.CreateInteger(2)) } }
                }
            };
            Assert(ContentCapabilityInspector.CountEnterpriseUpgradesInSpecs(new[] { allocSpec1 }, out _, selfPlayerId: 1) == 2,
                "P1-05: Allocation(totalExec=1, rows=1/2) must yield max 2 (not 3)");
            var allocSpec3 = new EffectSpec
            {
                EffectTypeId = AllocationEffects.TypeId,
                NormalizedArguments = ItemTransferEffectExecutor.Object("totalExecutions", NormalizedValue.CreateInteger(3)),
                AllocationOptions = new List<AllocationOptionV1> { new AllocationOptionV1 { Id = "r1", MaxExecutions = 3 } },
                NestedEffectGroups = new List<List<EffectSpec>>
                {
                    new List<EffectSpec> { new EffectSpec { EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise, NormalizedArguments = ItemTransferEffectExecutor.Object("levels", NormalizedValue.CreateInteger(1)) } }
                }
            };
            Assert(ContentCapabilityInspector.CountEnterpriseUpgradesInSpecs(new[] { allocSpec3 }, out _, selfPlayerId: 1) == 3,
                "P1-05: Allocation(totalExec=3, single row=1) must yield 3 (not 1)");

            // 4) 预算预估器 + P1-04 时序一致性：旧上下文里残留不同旧预算时，同一观察算出的溢出动价与亏动价必须完全一致
            var stratSvc = new StrategicContextService(
                session.MapQuery, vp, session.ActiveCatalog.TextCatalog, session.EffectRegistry, session.ActiveCatalog.ContentDefinitions);
            viewDispatch.Phase = GamePhase.CharacterCover;
            viewDispatch.StateRevision = 100;
            viewDispatch.Interactions.Clear();
            viewDispatch.Interactions.Add(new InteractionView { InteractionId = "reg03-cov", Kind = "character.cover.card", AnsweringPlayerId = 1, Status = "open" });
            var obsBase = BotObservationBuilder.Build(viewDispatch, 1);
            var scBase = stratSvc.UpdateIfNeeded(new StrategicContext { Dirty = true, EnterpriseFocus = new EnterpriseFocusPlan { EstimatedRemainingUpgrades = 0.5 } }, obsBase, vp);
            var scStaleHigh = stratSvc.UpdateIfNeeded(new StrategicContext { Dirty = true, EnterpriseFocus = new EnterpriseFocusPlan { EstimatedRemainingUpgrades = 9.0 } }, obsBase, vp);
            Assert(Math.Abs(scBase.OverflowAction.MarginalActionValue - scStaleHigh.OverflowAction.MarginalActionValue) < 1e-6 &&
                   Math.Abs(scBase.OverflowAction.LostActionValue - scStaleHigh.OverflowAction.LostActionValue) < 1e-6,
                $"P1-04: Overflow/LostActionValue must be invariant to stale prior EstimatedRemainingUpgrades: a={scBase.OverflowAction.MarginalActionValue:F2}, b={scStaleHigh.OverflowAction.MarginalActionValue:F2}");
            double bBeforeStyle = scBase.EnterpriseFocus.EstimatedRemainingUpgrades;

            var p1View = viewDispatch.Players.First(p => p.PlayerId == 1);
            p1View.DeclaredCityStyles.Add(new CityStyleDeclarationView
            {
                CityStyleId = "city_style_large_enterprise_park",
                MarkerArea = "uses",
                RemainingSpecialActionUses = 2
            });
            viewDispatch.StateRevision = 101;
            var obsWithStyle = BotObservationBuilder.Build(viewDispatch, 1);
            var scWithStyle = stratSvc.UpdateIfNeeded(new StrategicContext { Dirty = true }, obsWithStyle, vp);
            double bAfterStyle = scWithStyle.EnterpriseFocus.EstimatedRemainingUpgrades;
            Assert(bAfterStyle >= bBeforeStyle + 3.0,
                $"Declaring Large Enterprise Park (2 uses x +2) must boost EstimatedRemainingUpgrades by >=3.0: before={bBeforeStyle:F2}, after={bAfterStyle:F2}");
        }

        private static void TestRegUnifiedLostActionAndExploreRedPathCost()
        {
            var mapQuery = new MapQueryService(StaticMapDefinitions.CreateFourPlayerMap());
            var redProf = ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: false);
            var campProf = ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: true);
            campProf.RedZoneApproachPotential = 0.0;
            var redVp = new ValueProfileService(redProf);
            var campVp = new ValueProfileService(campProf);
            var spatial = new SpatialValuationService(mapQuery);

            // 1) 补动/亏动同源闭环：OverflowActionPlan 与 EvaluateSummaryCore 对正负 ExtraActionCount 统一计价
            var plan = new OverflowActionPlan { MarginalActionValue = 14.0, LostActionValue = 15.12 };
            Assert(Math.Abs(plan.EvaluateActionDelta(+1) - 14.0) < 1e-6, "EvaluateActionDelta(+1) mismatch");
            Assert(Math.Abs(plan.EvaluateActionDelta(-1) + 15.12) < 1e-6, "EvaluateActionDelta(-1) mismatch");

            var dummyView = new GameStateView
            {
                Round = 2,
                Phase = GamePhase.ActionRound1,
                MaxRounds = 8,
                RuleConfiguration = new GameRuleConfiguration { EnabledExpansionIds = new List<string> { "core", "enterprise" } },
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "C-02", InfluenceSupply = 8, Resources = new ResourceSet { OriginiumShard = 3, GoldVoucher = 6 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "A-01", InfluenceSupply = 8 }
                }
            };
            dummyView.Map.ResourceTokens.Clear();
            dummyView.Map.Influences.Clear();
            var plusSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta(), ExtraActionCount = 1 };
            var minusSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta(), ExtraActionCount = -1 };
            var plusCore = EffectSpecValuationAnalyzer.EvaluateSummaryCore(plusSummary, redVp, dummyView, 1, 2, overflowActionValue: 14.0, lostActionValue: 15.12);
            var minusCore = EffectSpecValuationAnalyzer.EvaluateSummaryCore(minusSummary, redVp, dummyView, 1, 2, overflowActionValue: 14.0, lostActionValue: 15.12);
            Assert(Math.Abs(plusCore.ExtraBudgetValue - 14.0) < 1e-6 && plusCore.ExtraBudgetSourceTag == "extra_action:overflow_plan",
                $"Positive ExtraActionCount mismatch: val={plusCore.ExtraBudgetValue:F2}, tag={plusCore.ExtraBudgetSourceTag}");
            Assert(Math.Abs(minusCore.ExtraBudgetValue + 15.12) < 1e-6 && minusCore.ExtraBudgetSourceTag == "lost_action:marginal_plan",
                $"Negative ExtraActionCount mismatch: val={minusCore.ExtraBudgetValue:F2}, tag={minusCore.ExtraBudgetSourceTag}");

            // 2) R2 在 C-02(dRed=2)：探索唯一前进咽喉 C-03(dRed=1) 触发亏动（>=1动），必须显著低于探索侧翼同色黄格 B-03(dRed=2)，且随 LostActionValue 增大而进一步降低
            var obsR2 = new BotObservation
            {
                View = dummyView,
                SeatPlayerId = 1,
                Round = 2,
                MaxRounds = 8,
                Self = dummyView.Players[0]
            };
            var scRedLow = new StrategicContext
            {
                RouteStance = StrategicRouteStance.RedZone,
                OverflowAction = new OverflowActionPlan { MarginalActionValue = 10.0, LostActionValue = 10.8 }
            };
            var scRedHigh = new StrategicContext
            {
                RouteStance = StrategicRouteStance.RedZone,
                OverflowAction = new OverflowActionPlan { MarginalActionValue = 18.0, LostActionValue = 19.44 }
            };
            var candExpC03 = new BotCandidate { Category = "explore_location", TargetId = "C-03" };
            var candExpB03 = new BotCandidate { Category = "explore_location", TargetId = "B-03" };

            double expC03Low = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpC03, redVp, scRedLow);
            double expC03High = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpC03, redVp, scRedHigh);
            double expB03 = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpB03, redVp, scRedLow);
            Assert(expB03 > expC03Low + 10.0,
                $"Off-path Yellow B-03 must beat choke-point Red-path C-03 by >10: B-03={expB03:F2}, C-03(lowLost)={expC03Low:F2}");
            Assert(expC03High < expC03Low - 2.5 && expC03High > 0.0,
                $"Higher LostActionValue must deepen choke-point explore penalty and saturate at selfTrampleLoss (leaving early-harvest surplus > 0): low={expC03Low:F2}, high={expC03High:F2}");

            // 3) 并行最短路 vs 另一分支被对手占据：B-03 有 E-01 与 D-03 两条干净最短路；当对手占领 D-03 后 E-01 变为唯一咽喉，惩罚必须大幅上升
            dummyView.Players[0].CityLocationId = "B-03";
            var candExpE01 = new BotCandidate { Category = "explore.route_select", TargetId = "E-01" };
            double expE01Parallel = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpE01, redVp, scRedLow);
            dummyView.Players[1].CityLocationId = "D-03";
            double expE01Choked = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpE01, redVp, scRedLow);
            Assert(expE01Parallel > expE01Choked + 8.0,
                $"Blocking parallel shortest path D-03 must turn E-01 into full lost-action choke: parallel={expE01Parallel:F2}, choked={expE01Choked:F2}");

            // 4) 零误伤边界：Camp 路线、R4+ 红区已开放、或已在红区边 C-03 时不得施加进红区路径亏动惩罚
            dummyView.Players[0].CityLocationId = "C-02";
            dummyView.Players[1].CityLocationId = "A-01";
            var scCamp = new StrategicContext
            {
                RouteStance = StrategicRouteStance.Camp,
                OverflowAction = new OverflowActionPlan { MarginalActionValue = 18.0, LostActionValue = 19.44 }
            };
            double expC03CampRedVp = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpC03, redVp, scCamp);
            double expC03CampVp = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpC03, campVp, scRedHigh);
            Assert(expC03CampRedVp > expC03Low + 10.0,
                $"Camp RouteStance must incur zero RedZone explore path loss: camp={expC03CampRedVp:F2}, red={expC03Low:F2}");
            Assert(expC03CampVp > 10.0,
                $"Camp profile (low RedZoneApproachPotential) must not over-penalize explore: val={expC03CampVp:F2}");

            dummyView.Round = 4;
            obsR2.Round = 4;
            double expC03R4Low = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpC03, redVp, scRedLow);
            double expC03R4High = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpC03, redVp, scRedHigh);
            Assert(Math.Abs(expC03R4Low - expC03R4High) < 1e-6,
                $"Round 4 must have zero R1-3 RedZone path action loss: low={expC03R4Low:F2}, high={expC03R4High:F2}");

            // 4b) 真实 dCity <= 1 边界：己方已在红区边 C-03 时探索邻格 G-03，不得触发进红区路径亏动惩罚
            dummyView.Round = 2;
            obsR2.Round = 2;
            dummyView.Players[0].CityLocationId = "C-03";
            var candExpG03 = new BotCandidate { Category = "explore_location", TargetId = "G-03" };
            double expG03BorderLow = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpG03, redVp, scRedLow);
            double expG03BorderHigh = spatial.EvaluateCandidateSpatialDelta(obsR2, candExpG03, redVp, scRedHigh);
            Assert(Math.Abs(expG03BorderLow - expG03BorderHigh) < 1e-6,
                $"dCity<=1 (already at RedZone border C-03) must have zero path action loss: low={expG03BorderLow:F2}, high={expG03BorderHigh:F2}");

            // 5) P1-09 & P1-10：空战略上下文跨入口一致、显式 0 保留为 0、IncludesWholeActionBudget 与独立负 ExtraActionCount 合并绝不吞掉亏动
            double expectedDefaultLost = Math.Min(redProf.FormulaTuning.LostActionValueCap, 10.0 * Math.Max(0.85, Math.Min(1.50, redProf.FormulaTuning.LostActionValueMultiplier)));
            Assert(Math.Abs(EffectSpecValuationAnalyzer.ResolveMarginalActionValue(null, redVp) - 10.0) < 1e-6 &&
                   Math.Abs(EffectSpecValuationAnalyzer.ResolveLostActionValue(null, redVp) - expectedDefaultLost) < 1e-6,
                $"P1-09: Null strategicContext must resolve unified default 10.0 / {expectedDefaultLost:F4}");
            var scZero = new StrategicContext { OverflowAction = new OverflowActionPlan { MarginalActionValue = 0.0, LostActionValue = 0.0 } };
            Assert(Math.Abs(EffectSpecValuationAnalyzer.ResolveMarginalActionValue(scZero, redVp)) < 1e-6 &&
                   Math.Abs(EffectSpecValuationAnalyzer.ResolveLostActionValue(scZero, redVp)) < 1e-6,
                "P1-09: Explicit zero OverflowActionPlan must stay 0.0");
            // R28-P2-04：独立显式零亏动（Marginal=10, Lost=0）在 ResolveLostActionValue 与 EvaluateActionDelta(-1) 均保持 0.0
            var scExplicitZeroLost = new StrategicContext { OverflowAction = new OverflowActionPlan { MarginalActionValue = 10.0, LostActionValue = 0.0 } };
            Assert(Math.Abs(EffectSpecValuationAnalyzer.ResolveLostActionValue(scExplicitZeroLost, redVp)) < 1e-6 &&
                   Math.Abs(scExplicitZeroLost.OverflowAction.EvaluateActionDelta(-1)) < 1e-6 &&
                   Math.Abs(scExplicitZeroLost.OverflowAction.EvaluateActionDelta(+1) - 10.0) < 1e-6,
                "R28-P2-04: Explicit LostActionValue=0.0 with MarginalActionValue=10.0 must stay 0.0 everywhere");

            // R28-P2-05：2 次移城 + 1 次探索不得在双跳分支直接早退而跳过探索估值
            dummyView.Players[0].CityLocationId = "C-02";
            dummyView.Players[1].CityLocationId = "A-01";
            dummyView.Decks.EventDeckGreenCount = 6;
            dummyView.Decks.EventDeckYellowCount = 6;
            dummyView.Decks.EventDeckRedCount = 6;
            var candTwoMovesOnly = new BotCandidate
            {
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta(), UnboundCityMoveCount = 2, UnboundExploreCount = 0 }
            };
            var candTwoMovesPlusExp = new BotCandidate
            {
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta(), UnboundCityMoveCount = 2, UnboundExploreCount = 1 }
            };
            double spTwoMovesOnly = spatial.EvaluateCandidateSpatialDelta(obsR2, candTwoMovesOnly, redVp, scRedLow);
            double spTwoMovesExp = spatial.EvaluateCandidateSpatialDelta(obsR2, candTwoMovesPlusExp, redVp, scRedLow);
            Assert(Math.Abs(spTwoMovesExp - spTwoMovesOnly) > 0.5,
                $"R28-P2-05: UnboundCityMoveCount=2 + UnboundExploreCount=1 must NOT short-circuit explore valuation: moveOnly={spTwoMovesOnly:F2}, movePlusExp={spTwoMovesExp:F2}");

            var tacSvc = new TacticalDecisionService(mapQuery, redProf, new TacticalScoringOptions { EnableLocalSpatialEval = false, EnableStrategicBonus = false, EnableRelationBonus = false });
            var negCand = new BotCandidate
            {
                CandidateId = "reg04:neg_action",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta(), ExtraActionCount = -1, CoverageLevel = ValuationCoverageLevel.Full }
            };
            var bdNullCtx = tacSvc.ScoreCandidate(obsR2, negCand, null, null, null);
            Assert(Math.Abs(bdNullCtx.BaseNetValue + expectedDefaultLost) < 1e-4,
                $"P1-09: TacticalDecisionService with null strategicContext must match unified -{expectedDefaultLost:F4} lost-action value, got {bdNullCtx.BaseNetValue:F3}");

            var wholePlusLost = new CandidateEffectSummary
            {
                IncludesWholeActionBudget = true,
                SelfDelta = new AssetDelta { MainActionCount = 1 },
                ExtraActionCount = -1
            };
            var wholeOnly = new CandidateEffectSummary
            {
                IncludesWholeActionBudget = true,
                SelfDelta = new AssetDelta { MainActionCount = 1 },
                ExtraActionCount = 0
            };
            var cWholeLost = EffectSpecValuationAnalyzer.EvaluateSummaryCore(wholePlusLost, redVp, dummyView, 1, 2, overflowActionValue: 14.0, lostActionValue: 15.12);
            var cWholeOnly = EffectSpecValuationAnalyzer.EvaluateSummaryCore(wholeOnly, redVp, dummyView, 1, 2, overflowActionValue: 14.0, lostActionValue: 15.12);
            Assert(Math.Abs((cWholeLost.TotalValue - cWholeOnly.TotalValue) + 15.12) < 1e-4,
                $"P1-10: IncludesWholeActionBudget must NOT swallow independent ExtraActionCount=-1: diff={cWholeLost.TotalValue - cWholeOnly.TotalValue:F2}");

            // 6) P1-11 & R28-P2-06 DIY 菱形图（含独立对照格 D）：S -> T -> R1 与 S -> A -> R2；对照测试将 P2 放至独立格 D（不再占 S）
            var diyMap = new GameMapDefinition
            {
                MapId = "reg04-diy-diamond",
                MinPlayers = 2,
                MaxPlayers = 2,
                Locations = new List<MapLocationDefinition>
                {
                    new MapLocationDefinition { LocationId = "S", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Green, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "T", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Yellow, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "A", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Yellow, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "D", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Green, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "R1", RegionId = "reg2", CanDockCity = true, IsRedZone = true, EventColor = EventColor.Red, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "R2", RegionId = "reg2", CanDockCity = true, IsRedZone = true, EventColor = EventColor.Red, InfluenceSlotCount = 2 }
                },
                Routes = new List<MapRouteDefinition>
                {
                    new MapRouteDefinition { RouteId = "e1", FromLocationId = "S", ToLocationId = "T", CoveredLocationIds = new List<string> { "S", "T" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "e2", FromLocationId = "T", ToLocationId = "R1", CoveredLocationIds = new List<string> { "T", "R1" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "e3", FromLocationId = "S", ToLocationId = "A", CoveredLocationIds = new List<string> { "S", "A" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "e4", FromLocationId = "A", ToLocationId = "R2", CoveredLocationIds = new List<string> { "A", "R2" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "e5", FromLocationId = "S", ToLocationId = "D", CoveredLocationIds = new List<string> { "S", "D" }, BaseCost = 2 }
                },
                Regions = new List<MapRegionDefinition>
                {
                    new MapRegionDefinition { RegionId = "reg1", ScoreValue = 3, LocationIds = new List<string> { "S", "T", "A", "D" } },
                    new MapRegionDefinition { RegionId = "reg2", ScoreValue = 4, LocationIds = new List<string> { "R1", "R2" } }
                }
            };
            var diySpatial = new SpatialValuationService(new MapQueryService(diyMap));
            var diyView = new GameStateView
            {
                GameId = "reg04-diy-game",
                StateRevision = 1,
                Round = 2,
                Phase = GamePhase.ActionRound1,
                MaxRounds = 8,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "S", InfluenceSupply = 8, Resources = new ResourceSet { OriginiumShard = 3 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "R2", InfluenceSupply = 8 }
                }
            };
            var diyObs = new BotObservation { View = diyView, SeatPlayerId = 1, Round = 2, MaxRounds = 8, Self = diyView.Players[0] };
            var candExpT = new BotCandidate { Category = "explore_location", TargetId = "T" };
            var scTinyLost = new StrategicContext { RouteStance = StrategicRouteStance.RedZone, OverflowAction = new OverflowActionPlan { MarginalActionValue = 2.0, LostActionValue = 2.0 } };
            double expTUnreachable = diySpatial.EvaluateCandidateSpatialDelta(diyObs, candExpT, redVp, scTinyLost);
            diyView.StateRevision = 2;
            diyView.Players[1].CityLocationId = "R1";
            var candExpA = new BotCandidate { Category = "explore_location", TargetId = "A" };
            double expAUnreachable = diySpatial.EvaluateCandidateSpatialDelta(diyObs, candExpA, redVp, scTinyLost);
            diyView.StateRevision = 3;
            diyView.Players[1].CityLocationId = "D"; // 独立停靠格：不污染起点 S，两条进红区路均畅通
            double expTBothOpen = diySpatial.EvaluateCandidateSpatialDelta(diyObs, candExpT, redVp, scTinyLost);
            Assert(expTBothOpen > expTUnreachable + 12.0 && expTUnreachable < 4.0 && expAUnreachable < 4.0,
                $"P1-11: Occupied red-zone endpoint R2 must sever parallel path and apply full selfTrampleLoss when T is excluded: bothOpen={expTBothOpen:F2}, T_unreach={expTUnreachable:F2}, A_unreach={expAUnreachable:F2}");

            // 7) R28-P1-06 不等长动态封锁图：S -> T -> R1(被占), S -> A -> B -> R2(可用)
            // 静态距离 d(S)=2, d(A)=2（旧代码因 dTarget>=dCity 提前返回 0）；动态封锁 R1 后 d_dyn(S)=3, d_dyn(A)=2，A 成为唯一必经格！
            var asymMap = new GameMapDefinition
            {
                MapId = "reg04-diy-asymmetric",
                MinPlayers = 2,
                MaxPlayers = 2,
                Locations = new List<MapLocationDefinition>
                {
                    new MapLocationDefinition { LocationId = "S", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Green, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "T", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Yellow, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "A", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Yellow, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "B", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Yellow, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "D", RegionId = "reg1", CanDockCity = true, IsRedZone = false, EventColor = EventColor.Green, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "R1", RegionId = "reg2", CanDockCity = true, IsRedZone = true, EventColor = EventColor.Red, InfluenceSlotCount = 2 },
                    new MapLocationDefinition { LocationId = "R2", RegionId = "reg2", CanDockCity = true, IsRedZone = true, EventColor = EventColor.Red, InfluenceSlotCount = 2 }
                },
                Routes = new List<MapRouteDefinition>
                {
                    new MapRouteDefinition { RouteId = "a1", FromLocationId = "S", ToLocationId = "T", CoveredLocationIds = new List<string> { "S", "T" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "a2", FromLocationId = "T", ToLocationId = "R1", CoveredLocationIds = new List<string> { "T", "R1" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "a3", FromLocationId = "S", ToLocationId = "A", CoveredLocationIds = new List<string> { "S", "A" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "a4", FromLocationId = "A", ToLocationId = "B", CoveredLocationIds = new List<string> { "A", "B" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "a5", FromLocationId = "B", ToLocationId = "R2", CoveredLocationIds = new List<string> { "B", "R2" }, BaseCost = 2 },
                    new MapRouteDefinition { RouteId = "a6", FromLocationId = "S", ToLocationId = "D", CoveredLocationIds = new List<string> { "S", "D" }, BaseCost = 2 }
                },
                Regions = new List<MapRegionDefinition>
                {
                    new MapRegionDefinition { RegionId = "reg1", ScoreValue = 3, LocationIds = new List<string> { "S", "T", "A", "B", "D" } },
                    new MapRegionDefinition { RegionId = "reg2", ScoreValue = 4, LocationIds = new List<string> { "R1", "R2" } }
                }
            };
            var asymSpatial = new SpatialValuationService(new MapQueryService(asymMap));
            var asymView = new GameStateView
            {
                GameId = "reg04-asym-game",
                StateRevision = 1,
                Round = 2,
                Phase = GamePhase.ActionRound1,
                MaxRounds = 8,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "S", InfluenceSupply = 8, Resources = new ResourceSet { OriginiumShard = 3 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "R1", InfluenceSupply = 8 }
                }
            };
            var asymObs = new BotObservation { View = asymView, SeatPlayerId = 1, Round = 2, MaxRounds = 8, Self = asymView.Players[0] };
            double asymABlocked = asymSpatial.EvaluateCandidateSpatialDelta(asymObs, candExpA, redVp, scTinyLost);
            asymView.StateRevision = 2;
            asymView.Players[1].CityLocationId = "D"; // R1 释放 -> 最短路变回 S->T->R1 (d=2)，A 不在最短路上
            double asymAOffPath = asymSpatial.EvaluateCandidateSpatialDelta(asymObs, candExpA, redVp, scTinyLost);
            Assert(asymAOffPath > asymABlocked + 12.0 && asymABlocked < 4.0,
                $"R28-P1-06: Dynamic block of shorter route R1 must detect A (static d=2 == d(S)) as sole dynamic choke and apply full selfTrampleLoss: offPath={asymAOffPath:F2}, dynBlocked={asymABlocked:F2}");
        }

        private static void TestRegStonehooveCompanyInfluenceAndMatrix()
        {
            var mapQuery = new MapQueryService(StaticMapDefinitions.CreateFourPlayerMap());
            var infProf = ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "infected", string.Empty, useRouteOverlay: true, useCampOverlay: false);
            var vp = new ValueProfileService(infProf);
            var spatial = new SpatialValuationService(mapQuery);
            var analyzer = new EffectSpecValuationAnalyzer(mapQuery);

            var regionA = mapQuery.GetRegionForLocation("A-01");
            var routeInA = mapQuery.Map.Routes.First(r => string.Equals(r.RegionId, regionA.RegionId, StringComparison.Ordinal));
            string routeSlotA = InfluenceService.GetRouteSlotId(routeInA.RouteId, 0);
            string locSlotMine = InfluenceService.GetLocationSlotId("A-02", 0);
            string locSlotOther = InfluenceService.GetLocationSlotId("A-03", 0);

            var companyOwner = new RuleSubjectReference { SubjectType = "company", PlayerId = -1, InstanceId = CompanyInfluenceRules.CompanyId };
            var player2Owner = new RuleSubjectReference { SubjectType = "player", PlayerId = 2, InstanceId = "2" };

            GameStateView BuildView(int round, bool selfContract, bool oppContract, int remainingContracts, int companySupplyCount, int selfStonehooveLv)
            {
                var v = new GameStateView
                {
                    GameId = "reg05-stonehoove",
                    StateRevision = round * 100 + (selfContract ? 10 : 0) + (oppContract ? 5 : 0) + remainingContracts + companySupplyCount,
                    Round = round,
                    MaxRounds = 8,
                    Phase = GamePhase.ActionRound1,
                    RuleConfiguration = new GameRuleConfiguration { EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" } },
                    Players = new List<PlayerStateView>
                    {
                        new PlayerStateView { PlayerId = 1, CityLocationId = "C-01", InfluenceSupply = 8, Resources = new ResourceSet { GoldVoucher = 6 } },
                        new PlayerStateView { PlayerId = 2, CityLocationId = "D-01", InfluenceSupply = 8, Resources = new ResourceSet { GoldVoucher = 6 } }
                    }
                };
                v.Map.ResourceTokens.Add(new ResourceTokenView { LocationId = "A-02", ResourceType = ResourceType.PureOriginium, Amount = 1 });
                v.Map.ResourceTokens.Add(new ResourceTokenView { LocationId = "A-03", ResourceType = ResourceType.Originium, Amount = 1 });

                // 奖励池与玩家奖励区
                v.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "z_contracts", TemplateId = "core.zone.reward_pool", LocalZoneId = "contracts" } });
                v.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "z_comp_supply", TemplateId = "core.zone.reward_pool", LocalZoneId = "company_markers" } });
                v.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "z_p1_rew", TemplateId = "core.zone.player_rewards", OwnerPlayerId = 1 } });
                v.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "z_p2_rew", TemplateId = "core.zone.player_rewards", OwnerPlayerId = 2 } });

                for (int i = 0; i < remainingContracts; i++)
                    v.ItemZones.Items.Add(new ItemInstanceState { ItemId = $"ct_pool_{i}", DefinitionId = CompanyInfluenceRules.ContractDefinitionId, TypeId = ItemTypeRegistry.ContractTokenTypeId, ZoneId = "z_contracts" });
                for (int i = 0; i < companySupplyCount; i++)
                    v.ItemZones.Items.Add(new ItemInstanceState { ItemId = $"cm_pool_{i}", DefinitionId = "infected.component.company_marker", TypeId = "infected.company_marker", ZoneId = "z_comp_supply" });
                if (selfContract)
                {
                    v.ItemZones.Items.Add(new ItemInstanceState { ItemId = "ct_p1", DefinitionId = CompanyInfluenceRules.ContractDefinitionId, TypeId = ItemTypeRegistry.ContractTokenTypeId, ZoneId = "z_p1_rew" });
                    v.CompanyControl.Add(new CompanyControlView { RegionId = regionA.RegionId, PlayerId = 1, CompanyMarkerCount = 0, Contribution = 0 });
                }
                if (oppContract)
                {
                    v.ItemZones.Items.Add(new ItemInstanceState { ItemId = "ct_p2", DefinitionId = CompanyInfluenceRules.ContractDefinitionId, TypeId = ItemTypeRegistry.ContractTokenTypeId, ZoneId = "z_p2_rew" });
                    v.CompanyControl.Add(new CompanyControlView { RegionId = regionA.RegionId, PlayerId = 2, CompanyMarkerCount = 0, Contribution = 0 });
                }

                // 岩蹄企业板与 P1 等级标记
                v.ItemZones.Items.Add(new ItemInstanceState { ItemId = "ent_stonehoove", DefinitionId = "infected.enterprise.stonehoove_security", TypeId = "core.board_card", ZoneId = "z_ent_board" });
                if (selfStonehooveLv >= 0)
                {
                    v.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "z_sh_p1", ParentKind = ZoneParentKind.Item, ParentId = "ent_stonehoove", TemplateId = "core.zone.board_marker_track", LocalZoneId = "cooperation_1", OwnerPlayerId = 1 } });
                    v.ItemZones.Items.Add(new ItemInstanceState { ItemId = "mk_sh_p1", ZoneId = "z_sh_p1", SlotId = "level_" + selfStonehooveLv });
                }

                // 模拟公司放置 EffectNode 与 Interaction
                var placeArgs = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry
                    {
                        Name = "ownerSubject",
                        Value = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "subjectType", Value = NormalizedValue.CreateString("company") },
                            new NormalizedValueEntry { Name = "instanceId", Value = NormalizedValue.CreateString(CompanyInfluenceRules.CompanyId) }
                        })
                    },
                    new NormalizedValueEntry
                    {
                        Name = "influenceSource",
                        Value = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "kind", Value = NormalizedValue.CreateString("company_supply") }
                        })
                    }
                });
                v.Effects.Add(new EffectNodeView { EffectId = "eff_comp_place", EffectTypeId = InfluenceEffectTypeIds.PlaceInfluence, PlayerId = 1, NormalizedArguments = placeArgs });
                return v;
            }

            // 1) 前期无人持约：岩蹄标记放航道收益不存在（<= 0），显著低于放已翻开至纯源石矿点
            var vEarly = BuildView(round: 2, selfContract: false, oppContract: false, remainingContracts: 2, companySupplyCount: 8, selfStonehooveLv: 2);
            var obsEarly = new BotObservation
            {
                View = vEarly, SeatPlayerId = 1, Round = 2, MaxRounds = 8, Self = vEarly.Players[0],
                OpenRequests = new List<InteractionView> { new InteractionView { InteractionId = "req_place", Kind = "effect.influence.place.target", OwnerEffectId = "eff_comp_place", AnsweringPlayerId = 1 } }
            };
            double earlyRoute = spatial.EvaluateCandidateSpatialDelta(obsEarly, new BotCandidate { RequestId = "req_place", RequestKind = "effect.influence.place.target", TargetId = routeSlotA }, vp);
            double earlyMine = spatial.EvaluateCandidateSpatialDelta(obsEarly, new BotCandidate { RequestId = "req_place", RequestKind = "effect.influence.place.target", TargetId = locSlotMine }, vp);
            Assert(earlyRoute <= 0.0 && earlyMine > earlyRoute + 1.0,
                $"Early Rockhoof route placement must have no positive value and lose to mine: route={earlyRoute:F2}, mine={earlyMine:F2}");

            // 2) 后期 P1 持约且 A 区已有 1 枚岩蹄标记、P1 与 P2 各有 1 子（1v1 胶着）：放航道凑满偶数对（1->2 计为 +1 区控，反超至 2v1 独赢）必须产生明确正区控收益
            var vLateContract = BuildView(round: 7, selfContract: true, oppContract: false, remainingContracts: 1, companySupplyCount: 5, selfStonehooveLv: 5);
            var player1Owner = new RuleSubjectReference { SubjectType = "player", PlayerId = 1, InstanceId = "1" };
            vLateContract.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_comp_1", PlayerId = -1, LocationId = "A-03", SlotId = locSlotOther, OwnerSubject = companyOwner });
            vLateContract.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_p1_1", PlayerId = 1, LocationId = "A-01", SlotId = InfluenceService.GetLocationSlotId("A-01", 0), OwnerSubject = player1Owner });
            vLateContract.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_p2_1", PlayerId = 2, LocationId = "A-03", SlotId = InfluenceService.GetLocationSlotId("A-03", 1), OwnerSubject = player2Owner });
            var obsLate = new BotObservation
            {
                View = vLateContract, SeatPlayerId = 1, Round = 7, MaxRounds = 8, Self = vLateContract.Players[0],
                OpenRequests = new List<InteractionView> { new InteractionView { InteractionId = "req_place", Kind = "effect.influence.place.target", OwnerEffectId = "eff_comp_place", AnsweringPlayerId = 1 } }
            };
            double lateRoutePair = spatial.EvaluateCandidateSpatialDelta(obsLate, new BotCandidate { RequestId = "req_place", RequestKind = "effect.influence.place.target", TargetId = routeSlotA }, vp);
            Assert(lateRoutePair > 3.0,
                $"Late Rockhoof route placement completing an even pair for contract holder must have positive region-control value: val={lateRoutePair:F2}");

            // 3) 移动岩蹄标记：P1 持约时，从普通矿 A-03 移往未采至纯矿 A-02 必须为正（绝不能因 PlayerId=-1 反转成把好矿移去差矿）
            double moveGood = spatial.EvaluateCandidateSpatialDelta(obsLate, new BotCandidate { RequestKind = "character.ability.choice.move", TargetId = $"move|inf_comp_1|{locSlotMine}" }, vp);
            Assert(moveGood > 2.0,
                $"Moving Rockhoof marker to higher-value PureOriginium mine for self contract holder must be positive: val={moveGood:F2}");

            // 4) 移除岩蹄标记：无人持约 <= 0 且低于拆 P2 真子；P1 持约自拆岩蹄标记为负；P2 持约拆 P2 岩蹄标记为正
            var vUnownedRem = BuildView(round: 4, selfContract: false, oppContract: false, remainingContracts: 2, companySupplyCount: 7, selfStonehooveLv: 0);
            vUnownedRem.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_comp_u", PlayerId = -1, LocationId = "A-02", SlotId = locSlotMine, OwnerSubject = companyOwner });
            vUnownedRem.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_p2_u", PlayerId = 2, LocationId = "A-02", SlotId = InfluenceService.GetLocationSlotId("A-02", 1), OwnerSubject = player2Owner });
            var obsUnownedRem = new BotObservation { View = vUnownedRem, SeatPlayerId = 1, Round = 4, MaxRounds = 8, Self = vUnownedRem.Players[0] };
            double remUnownedComp = spatial.EvaluateCandidateSpatialDelta(obsUnownedRem, new BotCandidate { RequestKind = "effect.influence.remove.target", TargetId = "inf_comp_u" }, vp);
            double remRealOpp = spatial.EvaluateCandidateSpatialDelta(obsUnownedRem, new BotCandidate { RequestKind = "effect.influence.remove.target", TargetId = "inf_p2_u" }, vp);
            Assert(remUnownedComp <= 0.0 && remRealOpp > remUnownedComp + 4.0,
                $"Removing unowned Rockhoof marker must be <=0 and strictly below real opponent cube: comp={remUnownedComp:F2}, opp={remRealOpp:F2}");

            var vSelfContractRem = BuildView(round: 6, selfContract: true, oppContract: false, remainingContracts: 1, companySupplyCount: 6, selfStonehooveLv: 5);
            vSelfContractRem.CompanyControl[0].CompanyMarkerCount = 2;
            vSelfContractRem.CompanyControl[0].Contribution = 1;
            vSelfContractRem.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_comp_s1", PlayerId = -1, LocationId = "A-02", SlotId = locSlotMine, OwnerSubject = companyOwner });
            vSelfContractRem.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_comp_s2", PlayerId = -1, LocationId = "A-03", SlotId = locSlotOther, OwnerSubject = companyOwner });
            var obsSelfRem = new BotObservation { View = vSelfContractRem, SeatPlayerId = 1, Round = 6, MaxRounds = 8, Self = vSelfContractRem.Players[0] };
            double remOwnContractComp = spatial.EvaluateCandidateSpatialDelta(obsSelfRem, new BotCandidate { RequestKind = "effect.influence.remove.target", TargetId = "inf_comp_s1" }, vp);
            Assert(remOwnContractComp < -3.0,
                $"Removing Rockhoof marker when self holds contract must be strongly negative: val={remOwnContractComp:F2}");

            var vOppContractRem = BuildView(round: 6, selfContract: false, oppContract: true, remainingContracts: 0, companySupplyCount: 6, selfStonehooveLv: 0);
            vOppContractRem.CompanyControl[0].CompanyMarkerCount = 2;
            vOppContractRem.CompanyControl[0].Contribution = 1;
            vOppContractRem.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_p1_o", PlayerId = 1, LocationId = "A-01", SlotId = InfluenceService.GetLocationSlotId("A-01", 0), OwnerSubject = player1Owner });
            vOppContractRem.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_comp_o1", PlayerId = -1, LocationId = "A-02", SlotId = locSlotMine, OwnerSubject = companyOwner });
            vOppContractRem.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "inf_comp_o2", PlayerId = -1, LocationId = "A-03", SlotId = locSlotOther, OwnerSubject = companyOwner });
            var obsOppRem = new BotObservation { View = vOppContractRem, SeatPlayerId = 1, Round = 6, MaxRounds = 8, Self = vOppContractRem.Players[0] };
            double remOppContractComp = spatial.EvaluateCandidateSpatialDelta(obsOppRem, new BotCandidate { RequestKind = "effect.influence.remove.target", TargetId = "inf_comp_o1" }, vp);
            Assert(remOppContractComp > 5.0,
                $"Removing Rockhoof marker when opponent holds contract must be strongly positive: val={remOppContractComp:F2}");

            // 5) 岩蹄 5 级合约估值：合约池空时归 0；场上已有 6 枚岩蹄标记时必须显著高于 0 枚（无人共玩）
            var contractSpec = new EffectSpec
            {
                EffectTypeId = RewardAcquisitionFlow.TypeId,
                NormalizedArguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry { Name = "poolRole", Value = NormalizedValue.CreateString("contracts") }
                })
            };
            var vPoolEmpty = BuildView(round: 6, selfContract: false, oppContract: true, remainingContracts: 0, companySupplyCount: 4, selfStonehooveLv: 4);
            var sumEmpty = analyzer.AnalyzeSpecs(new[] { contractSpec }, vPoolEmpty, 1, 6, vp, ignoreCurrentAffordability: true);
            Assert(Math.Abs(sumEmpty.MechanismScoreBonus) < 1e-6,
                $"Empty contracts pool must evaluate L5 contract bonus to 0.0, got {sumEmpty.MechanismScoreBonus:F2}");

            var vZeroMarkers = BuildView(round: 6, selfContract: false, oppContract: false, remainingContracts: 2, companySupplyCount: 8, selfStonehooveLv: 4);
            var vSixMarkers = BuildView(round: 6, selfContract: false, oppContract: false, remainingContracts: 2, companySupplyCount: 2, selfStonehooveLv: 4);
            for (int k = 0; k < 6; k++)
                vSixMarkers.Map.Influences.Add(new InfluencePlacementView { InfluenceId = $"cm_{k}", PlayerId = -1, LocationId = "A-02", SlotId = $"location:A-02:{k}", OwnerSubject = companyOwner });
            var sumZero = analyzer.AnalyzeSpecs(new[] { contractSpec }, vZeroMarkers, 1, 6, vp, ignoreCurrentAffordability: true);
            var sumSix = analyzer.AnalyzeSpecs(new[] { contractSpec }, vSixMarkers, 1, 6, vp, ignoreCurrentAffordability: true);
            Assert(sumSix.MechanismScoreBonus > sumZero.MechanismScoreBonus * 1.8,
                $"L5 contract value with 6 on-board Rockhoof markers must greatly exceed 0 markers in R6: six={sumSix.MechanismScoreBonus:F2}, zero={sumZero.MechanismScoreBonus:F2}");

            // 6) 岩蹄 L1/L4 公司移动 EffectSpec 不污染 SelfDelta.MoveInfluenceCount，且场上 0 枚时实时可移为 0
            var compMoveSpec = new EffectSpec
            {
                EffectTypeId = InfluenceEffectTypeIds.MoveInfluence,
                NormalizedArguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry { Name = "subjectFilter", Value = NormalizedValue.CreateString("any") },
                    new NormalizedValueEntry { Name = "promptKey", Value = NormalizedValue.CreateString("infected.company.move") },
                    new NormalizedValueEntry { Name = "count", Value = NormalizedValue.CreateInteger(2) },
                    new NormalizedValueEntry
                    {
                        Name = "excludedSubjectKeys",
                        Value = NormalizedValue.CreateArray(new List<NormalizedValue>
                        {
                            NormalizedValue.CreateString("player:1"),
                            NormalizedValue.CreateString("player:2")
                        })
                    }
                })
            };
            var sumMove0 = analyzer.AnalyzeSpecs(new[] { compMoveSpec }, vZeroMarkers, 1, 6, vp, ignoreCurrentAffordability: false);
            var sumMove6 = analyzer.AnalyzeSpecs(new[] { compMoveSpec }, vSixMarkers, 1, 6, vp, ignoreCurrentAffordability: false);
            Assert(sumMove0.SelfDelta.MoveInfluenceCount == 0 && sumMove0.CompanyMoveInfluenceCount == 0,
                $"Company move with 0 on-board markers must yield 0 usable company moves and 0 self moves: self={sumMove0.SelfDelta.MoveInfluenceCount}, comp={sumMove0.CompanyMoveInfluenceCount}");
            Assert(sumMove6.SelfDelta.MoveInfluenceCount == 0 && sumMove6.CompanyMoveInfluenceCount == 2,
                $"Company move with 6 on-board markers must populate CompanyMoveInfluenceCount=2 without polluting SelfDelta.MoveInfluenceCount: self={sumMove6.SelfDelta.MoveInfluenceCount}, comp={sumMove6.CompanyMoveInfluenceCount}");

            // 7) 岩蹄 L2 放置 2 枚公司标记：公共供应池耗尽时不虚算；合约已被对手拿光时放公司标记不为正（防资敌）
            var compPlaceSpec = new EffectSpec
            {
                EffectTypeId = InfluenceEffectTypeIds.PlaceInfluence,
                NormalizedArguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry
                    {
                        Name = "ownerSubject",
                        Value = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "subjectType", Value = NormalizedValue.CreateString("company") },
                            new NormalizedValueEntry { Name = "instanceId", Value = NormalizedValue.CreateString(CompanyInfluenceRules.CompanyId) }
                        })
                    }
                })
            };
            var vSupplyEmpty = BuildView(round: 6, selfContract: true, oppContract: false, remainingContracts: 1, companySupplyCount: 0, selfStonehooveLv: 5);
            var sumSupplyEmpty = analyzer.AnalyzeSpecs(new[] { compPlaceSpec, compPlaceSpec }, vSupplyEmpty, 1, 6, vp, ignoreCurrentAffordability: false);
            Assert(sumSupplyEmpty.CompanyPlaceInfluenceCount == 0 && Math.Abs(sumSupplyEmpty.MechanismScoreBonus) < 1e-6,
                $"Company placement with empty company_markers pool must yield 0 placements and 0 bonus: cnt={sumSupplyEmpty.CompanyPlaceInfluenceCount}, bonus={sumSupplyEmpty.MechanismScoreBonus:F2}");

            var sumFeedOpp = analyzer.AnalyzeSpecs(new[] { compPlaceSpec, compPlaceSpec }, vPoolEmpty, 1, 6, vp, ignoreCurrentAffordability: false);
            Assert(sumFeedOpp.MechanismScoreBonus < 0.0,
                $"Placing company markers when contracts are gone and only opponent holds contract must be negative (avoid feeding opponent): bonus={sumFeedOpp.MechanismScoreBonus:F2}");

            // 8) 新增 34 维岩蹄可训练参数与感染者扩 200 维条件策略层完整注册进 ParameterManifest，且调节参数实时生效
            var manifest = BotConfigResolver.ExportParameterManifest(ValueProfileFactory.CreateDefault());
            int compParamCount = manifest.Parameters.Count(p => p.Key.StartsWith("ft_comp_", StringComparison.Ordinal));
            Assert(compParamCount == 34, $"Expected 34 trainable ft_comp_* manifest parameters, got {compParamCount}");
            int infCondCount = manifest.Parameters.Count(p =>
                p.ApplicableModes != null && p.ApplicableModes.Contains("infected") &&
                (p.Key.StartsWith("eo_", StringComparison.Ordinal) ||
                 p.Key.StartsWith("epair_", StringComparison.Ordinal) ||
                 p.Key.StartsWith("so_", StringComparison.Ordinal)));
            Assert(infCondCount == 250, $"Expected 250 infected conditional strategy overlay dims (10x10 + C(10,2)=45 + 15x7), got {infCondCount}");
            var tunedProf = ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "infected", string.Empty, useRouteOverlay: true, useCampOverlay: false);
            tunedProf.FormulaTuning = infProf.FormulaTuning.Clone();
            tunedProf.FormulaTuning.CompanyEarlyRoutePenalty = 2.50;
            tunedProf.FormulaTuning.CompanyContractMarkerScaleCap = 2.60;
            tunedProf.FormulaTuning.CompanyContractMarkerScaleSlope = 0.35;
            var tunedVp = new ValueProfileService(tunedProf);
            double earlyRouteTuned = spatial.EvaluateCandidateSpatialDelta(obsEarly, new BotCandidate { RequestId = "req_place", RequestKind = "effect.influence.place.target", TargetId = routeSlotA }, tunedVp);
            var sumSixTuned = analyzer.AnalyzeSpecs(new[] { contractSpec }, vSixMarkers, 1, 6, tunedVp, ignoreCurrentAffordability: true);
            Assert(Math.Abs(earlyRouteTuned + 2.50) < 1e-6,
                $"CompanyEarlyRoutePenalty=2.50 must take effect on early route placement, got {earlyRouteTuned:F4}");
            Assert(sumSixTuned.MechanismScoreBonus > sumSix.MechanismScoreBonus + 2.0,
                $"Higher CompanyContractMarkerScaleSlope/Cap must boost L5 contract value: base={sumSix.MechanismScoreBonus:F2}, tuned={sumSixTuned.MechanismScoreBonus:F2}");
        }

        private static void TestRegEnterpriseRouteAndLocationSpatialValuation()
        {
            var map = new MapQueryService(StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId));
            var spatial = new SpatialValuationService(map);
            var factory = ValueProfileFactory.CreateDefault();
            var entCampProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: true);
            var entRedProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: false);
            var vpCamp = new ValueProfileService(entCampProf);
            var vpRed = new ValueProfileService(entRedProf);

            GameStateView BuildScreenshotRound1View(bool includeBlueR2)
            {
                var influences = new List<InfluencePlacementView>
                {
                    new InfluencePlacementView { InfluenceId = "b_b01", PlayerId = 1, LocationId = "B-01", SlotId = InfluenceService.GetLocationSlotId("B-01", 0) },
                    new InfluencePlacementView { InfluenceId = "y_a02", PlayerId = 3, LocationId = "A-02", SlotId = InfluenceService.GetLocationSlotId("A-02", 0) },
                    new InfluencePlacementView { InfluenceId = "g_b02", PlayerId = 4, LocationId = "B-02", SlotId = InfluenceService.GetLocationSlotId("B-02", 0) }
                };
                if (includeBlueR2)
                {
                    influences.Add(new InfluencePlacementView { InfluenceId = "b_r2", PlayerId = 1, RouteId = "R2", SlotId = InfluenceService.GetRouteSlotId("R2", 0) });
                }
                return new GameStateView
                {
                    GameId = "reg06-enterprise-r1",
                    StateRevision = includeBlueR2 ? 2 : 1,
                    ViewerRole = GameStateViewerRole.Player,
                    ViewerPlayerId = 1,
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    Round = 1,
                    MaxRounds = 8,
                    Phase = GamePhase.ActionRound2,
                    Players = new List<PlayerStateView>
                    {
                        new PlayerStateView { PlayerId = 1, CityLocationId = "G-01", InfluenceSupply = includeBlueR2 ? 22 : 23, Resources = new ResourceSet { Originium = 5, OriginiumShard = 4, Iron = 1, GoldVoucher = 10 } },
                        new PlayerStateView { PlayerId = 2, CityLocationId = "A-01", InfluenceSupply = 24, Resources = new ResourceSet { Originium = 8, OriginiumShard = 5, GoldVoucher = 4 } },
                        new PlayerStateView { PlayerId = 3, CityLocationId = "A-03", InfluenceSupply = 24, Resources = new ResourceSet { Originium = 7, Iron = 1, GoldVoucher = 18 } },
                        new PlayerStateView { PlayerId = 4, CityLocationId = "B-03", InfluenceSupply = 24, Resources = new ResourceSet { Originium = 5, OriginiumShard = 3, GoldVoucher = 10 } }
                    },
                    Map = new PublicMapStateView
                    {
                        Influences = influences,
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
            }

            foreach (var vp in new[] { vpCamp, vpRed })
            {
                // 1) 第 1 枚落子：立省己方 B-01 碎片矿路费的 R2 必须显著优于无即时收益的 R1（红前进路）与死航道 E1
                var v1 = BuildScreenshotRound1View(includeBlueR2: false);
                var obs1 = new BotObservation { View = v1, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = v1.Players[0] };
                double sR2 = spatial.EvaluateCandidateSpatialDelta(obs1, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetRouteSlotId("R2", 0) }, vp);
                double sR1 = spatial.EvaluateCandidateSpatialDelta(obs1, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetRouteSlotId("R1", 0) }, vp);
                double sE1 = spatial.EvaluateCandidateSpatialDelta(obs1, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetRouteSlotId("E1", 0) }, vp);
                Assert(sR2 > sR1 + 3.0 && sR2 > sE1 + 5.0,
                    $"Own active toll-saving route R2 must clearly beat speculative R1 and dead E1: R2={sR2:F2}, R1={sR1:F2}, E1={sE1:F2}");

                // 2) 第 2 枚落子（R2 已占后）：立收绿方 B-03<->B-02 路费的 C2、立收黄方 A-03<->A-02 路费的 A2 及前进路 R1 均须优于死航道 E1；且 R2 第 2 槽不得重复拿双份航道分
                var v2 = BuildScreenshotRound1View(includeBlueR2: true);
                var obs2 = new BotObservation { View = v2, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = v2.Players[0] };
                double sC2 = spatial.EvaluateCandidateSpatialDelta(obs2, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetRouteSlotId("C2", 0) }, vp);
                double sA2 = spatial.EvaluateCandidateSpatialDelta(obs2, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetRouteSlotId("A2", 0) }, vp);
                double sR1Second = spatial.EvaluateCandidateSpatialDelta(obs2, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetRouteSlotId("R1", 0) }, vp);
                double sE1Second = spatial.EvaluateCandidateSpatialDelta(obs2, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetRouteSlotId("E1", 0) }, vp);
                double sR2Dup = spatial.EvaluateCandidateSpatialDelta(obs2, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetRouteSlotId("R2", 1) }, vp);
                Assert(sC2 > sE1Second + 3.0 && sA2 > sE1Second && sR1Second > sE1Second,
                    $"Active toll routes C2/A2 and forward route R1 must beat closed dead route E1: C2={sC2:F2}, A2={sA2:F2}, R1={sR1Second:F2}, E1={sE1Second:F2}");
                Assert(sR2Dup < sR1Second - 3.0 && sR2Dup < sC2 - 5.0,
                    $"Duplicate own cube on already-owned route R2 must not get double route traffic: R2Dup={sR2Dup:F2}, R1={sR1Second:F2}, C2={sC2:F2}");
            }

            // 3) 资源点路费效率与对手前进路碾压折价：近距免路费矿 > 远距高路费同矿；同条件安全矿 > 紧邻对手红区前进路的易碾矿
            var vLoc = new GameStateView
            {
                GameId = "reg06-loc-toll-trample",
                StateRevision = 1,
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 2,
                MaxRounds = 8,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "B-02", InfluenceSupply = 20, Resources = new ResourceSet { GoldVoucher = 10 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "A-01", InfluenceSupply = 20, Resources = new ResourceSet { GoldVoucher = 10 } }
                },
                Map = new PublicMapStateView
                {
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "own_b2", PlayerId = 1, RouteId = "B2", SlotId = InfluenceService.GetRouteSlotId("B2", 0) }
                    },
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = "C-01", ResourceType = ResourceType.Originium, Amount = 1 },
                        new ResourceTokenView { LocationId = "G-03", ResourceType = ResourceType.Originium, Amount = 1 },
                        new ResourceTokenView { LocationId = "D-01", ResourceType = ResourceType.Iron, Amount = 1 },
                        new ResourceTokenView { LocationId = "B-01", ResourceType = ResourceType.Iron, Amount = 1 }
                    }
                }
            };
            var obsLoc = new BotObservation { View = vLoc, SeatPlayerId = 1, Round = 2, MaxRounds = 8, Self = vLoc.Players[0] };
            var vpDefault = new ValueProfileService(factory);
            // C-01（空 C 区 3 分，经己方 B2 免路费 0 金券）vs G-03（同为空 G 区 3 分，需多跳高路费）
            double sFreeNear = spatial.EvaluateCandidateSpatialDelta(obsLoc, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetLocationSlotId("C-01", 0) }, vpDefault);
            double sFarToll = spatial.EvaluateCandidateSpatialDelta(obsLoc, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetLocationSlotId("G-03", 0) }, vpDefault);
            Assert(sFreeNear > sFarToll + 1.0,
                $"Zero-toll adjacent Originium mine C-01 must beat far multi-toll G-03 in symmetric empty 3-VP regions: near={sFreeNear:F2}, far={sFarToll:F2}");

            // D-01 紧邻红方 A-01 且向红区推进（高碾压风险）vs B-01 同样 1 铁且远离红区推进线，同为空 3 分区且距 G-01 同为 1 跳，D-01 应受碾压折价
            vLoc.Players[0].CityLocationId = "G-01";
            vLoc.Map.Influences.Clear();
            vLoc.StateRevision++;
            var obsTrample = new BotObservation { View = vLoc, SeatPlayerId = 1, Round = 2, MaxRounds = 8, Self = vLoc.Players[0] };
            double sSafeB01 = spatial.EvaluateCandidateSpatialDelta(obsTrample, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetLocationSlotId("B-01", 0) }, vpDefault);
            double sTrampledD01 = spatial.EvaluateCandidateSpatialDelta(obsTrample, new BotCandidate { RequestKind = "effect.influence.place.target", TargetId = InfluenceService.GetLocationSlotId("D-01", 0) }, vpDefault);
            Assert(sSafeB01 > sTrampledD01 + 0.5,
                $"Safe 1-hop Iron mine B-01 must beat 1-hop Iron mine D-01 sitting directly on opponent A-01's red-zone advance path: safe={sSafeB01:F2}, trampled={sTrampledD01:F2}");
        }

        private static void TestRegCityMoveRedZoneGatewayAndOuterDenialTrainable()
        {
            var mapDef = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var map = new MapQueryService(mapDef);
            var spatial = new SpatialValuationService(map);
            var factory = ValueProfileFactory.CreateDefault();

            // 1) 6 项新增可训练参数全部注册进 ParameterManifest
            var manifest = BotConfigResolver.ExportParameterManifest(factory);
            string[] expectedKeys =
            {
                "ft_sh_deny_low_s", "ft_sh_deny_toll_w", "ft_sh_deny_toll_f",
                "ft_rz_retreat_r", "ft_rz_gw_base", "ft_rz_gw_first"
            };
            foreach (string key in expectedKeys)
            {
                Assert(manifest.Parameters.Any(p => p.Key == key), $"Missing trainable manifest key: {key}");
            }

            var entRedProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: false);
            var vp = new ValueProfileService(entRedProf);

            // 2) auto-1 R3 复现：黄(P2)站在红区门户 D-03 (dist=1)，当前 R3 顺位 [4,2,3,1] -> P2 预计 R4 首动，倒车去 B-03 必须受强惩罚且强于末动者
            GameStateView BuildGatewayView(int startPid) => new GameStateView
            {
                GameId = "reg07-gateway",
                StateRevision = startPid,
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 2,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 3,
                MaxRounds = 8,
                StartPlayerId = startPid,
                LaunchPlayerOrder = new List<int> { 3, 1, 4, 2 },
                CurrentRoundPlayerOrder = startPid == 4 ? new List<int> { 4, 2, 3, 1 } : new List<int> { 2, 3, 1, 4 },
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "E-01", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10, OriginiumShard = 3 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "D-03", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10, OriginiumShard = 3 } },
                    new PlayerStateView { PlayerId = 3, CityLocationId = "G-02", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10, OriginiumShard = 3 } },
                    new PlayerStateView { PlayerId = 4, CityLocationId = "D-02", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10, OriginiumShard = 3 } }
                },
                Map = new PublicMapStateView
                {
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "p1_b03", PlayerId = 1, LocationId = "B-03", SlotId = InfluenceService.GetLocationSlotId("B-03", 0) },
                        new InfluencePlacementView { InfluenceId = "p1_b02", PlayerId = 1, LocationId = "B-02", SlotId = InfluenceService.GetLocationSlotId("B-02", 0) },
                        new InfluencePlacementView { InfluenceId = "p4_d01", PlayerId = 4, LocationId = "D-01", SlotId = InfluenceService.GetLocationSlotId("D-01", 0) },
                        new InfluencePlacementView { InfluenceId = "p4_d1", PlayerId = 4, RouteId = "D1", SlotId = InfluenceService.GetRouteSlotId("D1", 0) },
                        new InfluencePlacementView { InfluenceId = "p4_r7", PlayerId = 4, RouteId = "R7", SlotId = InfluenceService.GetRouteSlotId("R7", 0) }
                    },
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = "D-03", ResourceType = ResourceType.OriginiumShard, Amount = 1 },
                        new ResourceTokenView { LocationId = "B-03", ResourceType = ResourceType.OriginiumShard, Amount = 1 },
                        new ResourceTokenView { LocationId = "D-01", ResourceType = ResourceType.OriginiumShard, Amount = 1 },
                        new ResourceTokenView { LocationId = "A-03", ResourceType = ResourceType.Iron, Amount = 1 }
                    }
                }
            };

            var moveB03 = new BotCandidate { Category = "move_city", CommandKind = GameCommandKind.MoveCity, TargetId = "B-03" };
            var vFirstNext = BuildGatewayView(startPid: 4); // P2 在 R3 第2位 -> 预计 R4 首动 (orderFactor=1.0)
            var vLastNext = BuildGatewayView(startPid: 2);  // P2 在 R3 首动 -> 预计 R4 末动 (orderFactor=0.0)
            var obsFirst = new BotObservation { View = vFirstNext, SeatPlayerId = 2, Round = 3, MaxRounds = 8, Self = vFirstNext.Players[1] };
            var obsLast = new BotObservation { View = vLastNext, SeatPlayerId = 2, Round = 3, MaxRounds = 8, Self = vLastNext.Players[1] };

            double scoreRetreatFirst = spatial.EvaluateCandidateSpatialDelta(obsFirst, moveB03, vp);
            double scoreRetreatLast = spatial.EvaluateCandidateSpatialDelta(obsLast, moveB03, vp);
            Assert(scoreRetreatFirst < 0.0, $"R3 projected first-mover leaving red-zone gateway D-03->B-03 must have negative spatial delta, got {scoreRetreatFirst:F2}");
            Assert(scoreRetreatFirst < scoreRetreatLast - 5.0,
                $"Leaving D-03 gateway must be penalized more strongly for projected R4 first-mover than last-mover: first={scoreRetreatFirst:F2}, last={scoreRetreatLast:F2}");

            // 验证新参数可训练实时生效：将退步与门户惩罚归零、外圈低矿衰减置 1.0 且路费权重归零后，估值应显著回升回旧口径
            var legacyProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: false);
            legacyProf.FormulaTuning = legacyProf.FormulaTuning.Clone();
            legacyProf.FormulaTuning.RedApproachRetreatPenaltyRatio = 0.0;
            legacyProf.FormulaTuning.RedGatewayLeaveBasePenalty = 0.0;
            legacyProf.FormulaTuning.RedGatewayLeaveFirstOrderBonus = 0.0;
            legacyProf.FormulaTuning.StrongholdOppDenialLowMineScale = 1.0;
            legacyProf.FormulaTuning.StrongholdOppDenialTollWeight = 0.0;
            double scoreLegacy = spatial.EvaluateCandidateSpatialDelta(obsFirst, moveB03, new ValueProfileService(legacyProf));
            Assert(scoreLegacy > scoreRetreatFirst + 25.0,
                $"Zeroing retreat/gateway penalties and restoring full outer denial should recover legacy score: legacy={scoreLegacy:F2}, new={scoreRetreatFirst:F2}");

            // 3) auto-2 R3 复现：黄(P2)在 A-02 (dist=3)，进红区方向 B-03 (dist=2) 必须明显优于倒车碾绿 B-01 (dist=4)
            var vAuto2 = new GameStateView
            {
                GameId = "reg07-auto2-r3",
                StateRevision = 1,
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 2,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 3,
                MaxRounds = 8,
                StartPlayerId = 2,
                LaunchPlayerOrder = new List<int> { 1, 3, 2, 4 },
                CurrentRoundPlayerOrder = new List<int> { 2, 4, 1, 3 },
                Phase = GamePhase.ActionRound2,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "G-03", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "A-02", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10 } },
                    new PlayerStateView { PlayerId = 3, CityLocationId = "D-02", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10 } },
                    new PlayerStateView { PlayerId = 4, CityLocationId = "C-03", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10 } }
                },
                Map = new PublicMapStateView
                {
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "p1_b01", PlayerId = 1, LocationId = "B-01", SlotId = InfluenceService.GetLocationSlotId("B-01", 0) },
                        new InfluencePlacementView { InfluenceId = "p1_b02", PlayerId = 1, LocationId = "B-02", SlotId = InfluenceService.GetLocationSlotId("B-02", 0) },
                        new InfluencePlacementView { InfluenceId = "p2_b1", PlayerId = 2, RouteId = "B1", SlotId = InfluenceService.GetRouteSlotId("B1", 0) },
                        new InfluencePlacementView { InfluenceId = "p2_a1", PlayerId = 2, RouteId = "A1", SlotId = InfluenceService.GetRouteSlotId("A1", 0) },
                        new InfluencePlacementView { InfluenceId = "p2_a2", PlayerId = 2, RouteId = "A2", SlotId = InfluenceService.GetRouteSlotId("A2", 0) }
                    },
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = "A-02", ResourceType = ResourceType.OriginiumShard, Amount = 1 },
                        new ResourceTokenView { LocationId = "B-01", ResourceType = ResourceType.Originium, Amount = 1 },
                        new ResourceTokenView { LocationId = "B-02", ResourceType = ResourceType.Originium, Amount = 1 },
                        new ResourceTokenView { LocationId = "B-03", ResourceType = ResourceType.Iron, Amount = 1 }
                    }
                }
            };
            var obsAuto2 = new BotObservation { View = vAuto2, SeatPlayerId = 2, Round = 3, MaxRounds = 8, Self = vAuto2.Players[1] };
            double sToB03 = spatial.EvaluateCandidateSpatialDelta(obsAuto2, new BotCandidate { Category = "move_city", CommandKind = GameCommandKind.MoveCity, TargetId = "B-03" }, vp);
            double sToB01 = spatial.EvaluateCandidateSpatialDelta(obsAuto2, new BotCandidate { Category = "move_city", CommandKind = GameCommandKind.MoveCity, TargetId = "B-01" }, vp);
            double sToB02 = spatial.EvaluateCandidateSpatialDelta(obsAuto2, new BotCandidate { Category = "move_city", CommandKind = GameCommandKind.MoveCity, TargetId = "B-02" }, vp);
            Assert(sToB03 > sToB01 + 5.0 && sToB03 > sToB02 + 2.0,
                $"RedZone-advancing B-03 must clearly beat retreating B-01 and sideways outer-mine B-02: B03={sToB03:F2}, B02={sToB02:F2}, B01={sToB01:F2}");

            // 4) 路费折算与高/低矿分档：高价值至纯矿不被 StrongholdOppDenialLowMineScale 衰减；高路费对手比免路费对手断供分更低
            var vToll = new GameStateView
            {
                GameId = "reg07-toll-tier",
                StateRevision = 1,
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 2,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 4,
                MaxRounds = 8,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "G-04", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "D-02", InfluenceSupply = 18, Resources = new ResourceSet { GoldVoucher = 10 } }
                },
                Map = new PublicMapStateView
                {
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "p1_f02", PlayerId = 1, LocationId = "F-02", SlotId = InfluenceService.GetLocationSlotId("F-02", 0) }
                    },
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = "D-02", ResourceType = ResourceType.Originium, Amount = 1 },
                        new ResourceTokenView { LocationId = "F-02", ResourceType = ResourceType.PureOriginium, Amount = 1 }
                    }
                }
            };
            var obsPureFar = new BotObservation { View = vToll, SeatPlayerId = 2, Round = 4, MaxRounds = 8, Self = vToll.Players[1] };
            var moveF02 = new BotCandidate { Category = "move_city", CommandKind = GameCommandKind.MoveCity, TargetId = "F-02" };
            var lowScaleZeroProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: false);
            lowScaleZeroProf.FormulaTuning = lowScaleZeroProf.FormulaTuning.Clone();
            lowScaleZeroProf.FormulaTuning.StrongholdOppDenialLowMineScale = 0.0;
            double sPureDefault = spatial.EvaluateCandidateSpatialDelta(obsPureFar, moveF02, vp);
            double sPureLowZero = spatial.EvaluateCandidateSpatialDelta(obsPureFar, moveF02, new ValueProfileService(lowScaleZeroProf));
            Assert(Math.Abs(sPureDefault - sPureLowZero) < 1e-6,
                $"High-value PureOriginium mine F-02 must NOT be attenuated by StrongholdOppDenialLowMineScale: default={sPureDefault:F2}, lowZero={sPureLowZero:F2}");

            // 让 F3+F2 为公有道路（不改变 F 区双方控制计数，仅将对手到 F-02 的最小路费从 6 金券降为 0 金券），碾掉其 F-02 的断供收益必须严格高于需付高路费时
            var vTollFree = new GameStateView
            {
                GameId = "reg07-toll-tier-free",
                StateRevision = 2,
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 2,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 4,
                MaxRounds = 8,
                Phase = GamePhase.ActionRound1,
                Players = vToll.Players,
                Map = new PublicMapStateView
                {
                    RoadRouteIds = new List<string> { "F3", "F2" },
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "p1_f02", PlayerId = 1, LocationId = "F-02", SlotId = InfluenceService.GetLocationSlotId("F-02", 0) }
                    },
                    ResourceTokens = vToll.Map.ResourceTokens
                }
            };
            var obsPureFree = new BotObservation { View = vTollFree, SeatPlayerId = 2, Round = 4, MaxRounds = 8, Self = vTollFree.Players[1] };
            double sPureFreeOpp = spatial.EvaluateCandidateSpatialDelta(obsPureFree, moveF02, vp);
            Assert(sPureFreeOpp > sPureDefault + 0.5,
                $"Denying a zero-toll opponent mine must score higher than denying a toll-gated opponent mine: free={sPureFreeOpp:F2}, tollGated={sPureDefault:F2}");

            // 同理校验 StrongholdOppDenialTollWeight=0 恢复不扣路费口径
            var zeroTollProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: false);
            zeroTollProf.FormulaTuning = zeroTollProf.FormulaTuning.Clone();
            zeroTollProf.FormulaTuning.StrongholdOppDenialTollWeight = 0.0;
            double sPureZeroTollW = spatial.EvaluateCandidateSpatialDelta(obsPureFar, moveF02, new ValueProfileService(zeroTollProf));
            Assert(Math.Abs(sPureZeroTollW - sPureFreeOpp) < 1e-6,
                $"Setting StrongholdOppDenialTollWeight=0 must match zero-toll denial: zeroW={sPureZeroTollW:F2}, free={sPureFreeOpp:F2}");
        }

        private static void TestRegEntranceLocationPriorityTrainable()
        {
            var map4 = new MapQueryService(StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId));
            var spatial4 = new SpatialValuationService(map4);
            var factory = ValueProfileFactory.CreateDefault();

            // 1) 新增入场可训练参数与企业入场偏好完整注册进 ParameterManifest
            var manifest = BotConfigResolver.ExportParameterManifest(factory);
            string[] expectedKeys =
            {
                "ft_ent_loc_rz_d", "ft_ent_loc_fwd_e", "ft_ent_loc_yel_a", "ft_ent_loc_hub_w",
                "ft_ent_loc_sreg_p", "ft_ent_loc_adjr_p", "ft_ent_loc_shre_p",
                "ft_ent_loc_ord_rz", "ft_ent_loc_ord_hb", "ft_ent_loc_ord_av",
                "ft_ent_loc_erz_s", "ft_ent_loc_tr_s", "ft_ent_loc_tc_s",
                "ft_ep_ent_rz_s", "ft_ep_ent_flk_s",
                "eo_bs_ent_rz", "eo_bs_ent_flk", "eo_rl_ent_rz", "eo_rl_ent_flk",
                "ft_ent_loc_2hop_p", "ft_ent_loc_rv_ord", "ft_ent_loc_rv_ent",
                "ft_ent_loc_sty_rz", "ft_ent_loc_sty_flk", "ft_ent_sty_req_flk",
                "ft_ent_fac_aff_rz", "ft_ent_fac_aff_flk", "ft_ent_fac_syn_rz", "ft_ent_fac_syn_flk",
                "ft_ent_fac_ent_rz", "ft_ent_fac_bas_yl", "ft_ep_rv_cor_s", "ft_ep_rv_nbr_s",
                "so_ccf_ent_rz", "so_ccf_ent_flk", "so_dm_ent_rz", "so_dm_ent_flk"
            };
            foreach (string key in expectedKeys)
            {
                Assert(manifest.Parameters.Any(p => p.Key == key), $"Missing trainable entrance manifest key: {key}");
            }

            var entProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: false, useCampOverlay: false);
            var vp = new ValueProfileService(entProf);

            GameStateView BuildEntranceView(List<int> launchOrder, int selfPid, Dictionary<int, string> placedCities, List<(string DefId, int SelfLvl)> enterprises = null)
            {
                var items = new List<ItemInstanceState>();
                var zones = new List<ZoneStateView>();
                if (enterprises != null)
                {
                    for (int i = 0; i < enterprises.Count; i++)
                    {
                        string eid = "ent_item_" + i;
                        string zid = "ent_zone_" + i;
                        items.Add(new ItemInstanceState { ItemId = eid, DefinitionId = enterprises[i].DefId, TypeId = "core.board_card", ZoneId = "enterprise_display" });
                        zones.Add(new ZoneStateView
                        {
                            Zone = new ZoneInstanceState
                            {
                                ZoneId = zid,
                                ParentKind = ZoneParentKind.Item,
                                ParentId = eid,
                                TemplateId = "core.zone.board_marker_track",
                                LocalZoneId = "cooperation_" + selfPid,
                                OwnerPlayerId = selfPid
                            }
                        });
                        items.Add(new ItemInstanceState
                        {
                            ItemId = "ent_mk_" + i,
                            DefinitionId = "core.player_marker",
                            TypeId = "core.player_marker",
                            ZoneId = zid,
                            SlotId = "level_" + enterprises[i].SelfLvl
                        });
                    }
                }
                var players = new List<PlayerStateView>();
                foreach (int pid in launchOrder)
                {
                    placedCities.TryGetValue(pid, out string cLoc);
                    players.Add(new PlayerStateView
                    {
                        PlayerId = pid,
                        CityLocationId = cLoc ?? string.Empty,
                        InfluenceSupply = 20,
                        Resources = new ResourceSet { GoldVoucher = 12 }
                    });
                }
                return new GameStateView
                {
                    GameId = "reg08-entrance",
                    StateRevision = 1,
                    ViewerRole = GameStateViewerRole.Player,
                    ViewerPlayerId = selfPid,
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    Round = 1,
                    MaxRounds = 8,
                    StartPlayerId = launchOrder[0],
                    LaunchPlayerOrder = new List<int>(launchOrder),
                    Phase = GamePhase.Entrance,
                    Players = players,
                    Map = new PublicMapStateView(),
                    ItemZones = new ItemZoneStateView { Items = items, Zones = zones }
                };
            }

            BotCandidate Cand(string locId) => new BotCandidate
            {
                CandidateId = "answer:" + locId,
                Category = "interaction.entrance.location",
                RequestKind = PlayerEntranceEffectExecutor.InteractionTypeId,
                TargetId = locId
            };

            // 2) 四人图空盘首动：不得再把离红区 4 步的死角 B-01 排在 A-02 / B-02 前面
            var vEmpty = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 1, new Dictionary<int, string>());
            var obsFirst = new BotObservation { View = vEmpty, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vEmpty.Players[0] };
            double sA02 = spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("A-02"), vp);
            double sB01 = spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("B-01"), vp);
            double sC01 = spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("C-01"), vp);
            Assert(sA02 > sB01 + 10.0 && sC01 > sB01 + 8.0,
                $"4P empty-board 1st picker must prefer red-zone-fast A-02/C-01 over dead-corner B-01(dist=4): A02={sA02:F2}, C01={sC01:F2}, B01={sB01:F2}");

            // 3) 拥挤与撞区规避：先手已落 A-02 后，后续玩家应优先避开同区相邻的 A-01，转向独立空区 C-01 / G-01
            var vCrowd = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 2, new Dictionary<int, string> { [1] = "A-02" });
            var obsSecond = new BotObservation { View = vCrowd, SeatPlayerId = 2, Round = 1, MaxRounds = 8, Self = vCrowd.Players[1] };
            double sA01Crowded = spatial4.EvaluateCandidateSpatialDelta(obsSecond, Cand("A-01"), vp);
            double sC01Clean = spatial4.EvaluateCandidateSpatialDelta(obsSecond, Cand("C-01"), vp);
            double sG01Clean = spatial4.EvaluateCandidateSpatialDelta(obsSecond, Cand("G-01"), vp);
            Assert(sC01Clean > sA01Crowded + 4.0 && sG01Clean > sA01Crowded + 5.0,
                $"After rival enters A-02, 2nd picker must prefer uncontested G-01/C-01 over same-region crowded A-01: C01={sC01Clean:F2}, G01={sG01Clean:F2}, A01={sA01Crowded:F2}");

            // 4) 入场顺序驱动：首动比末动对红区快车道 (A-02 vs B-01) 溢价更高
            var vLast = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 4, new Dictionary<int, string>());
            var obsLast = new BotObservation { View = vLast, SeatPlayerId = 4, Round = 1, MaxRounds = 8, Self = vLast.Players[3] };
            double firstRedGap = spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("A-02"), vp)
                               - spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("B-01"), vp);
            double lastRedGap = spatial4.EvaluateCandidateSpatialDelta(obsLast, Cand("A-02"), vp)
                              - spatial4.EvaluateCandidateSpatialDelta(obsLast, Cand("B-01"), vp);
            Assert(firstRedGap > lastRedGap + 3.0,
                $"1st picker must value red-zone speed gap (A-02 vs B-01) more than 4th picker: firstGap={firstRedGap:F2}, lastGap={lastRedGap:F2}");

            // 5) 自选企业 + 在场企业 + 企业家可训练偏好实时决定落点优先级
            var tunedProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: false, useCampOverlay: false);
            tunedProf.ActiveEnterpriseProfiles = new Dictionary<string, EnterpriseStrategyOverlay>(StringComparer.Ordinal)
            {
                ["enterprise.rhine_lab"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.rhine_lab", EntranceRedRushBias = 4.0, EntranceFlankAloneBias = -3.0 },
                ["enterprise.blacksteel"] = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.blacksteel", EntranceRedRushBias = -2.0, EntranceFlankAloneBias = 6.0 }
            };
            var vpTuned = new ValueProfileService(tunedProf);
            var vSelfRhine = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 1, new Dictionary<int, string>(),
                new List<(string, int)> { ("enterprise.rhine_lab", 1), ("enterprise.blacksteel", 0) });
            var vSelfBlacksteel = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 1, new Dictionary<int, string>(),
                new List<(string, int)> { ("enterprise.rhine_lab", 0), ("enterprise.blacksteel", 1) });
            var obsRhine = new BotObservation { View = vSelfRhine, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vSelfRhine.Players[0] };
            var obsBs = new BotObservation { View = vSelfBlacksteel, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vSelfBlacksteel.Players[0] };
            double rhineHubMinusWing = spatial4.EvaluateCandidateSpatialDelta(obsRhine, Cand("A-02"), vpTuned)
                                     - spatial4.EvaluateCandidateSpatialDelta(obsRhine, Cand("C-01"), vpTuned);
            double bsHubMinusWing = spatial4.EvaluateCandidateSpatialDelta(obsBs, Cand("A-02"), vpTuned)
                                  - spatial4.EvaluateCandidateSpatialDelta(obsBs, Cand("C-01"), vpTuned);
            Assert(rhineHubMinusWing > bsHubMinusWing + 3.0,
                $"Self-chosen enterprise overlays must shift hub vs flank entrance preference: rhine={rhineHubMinusWing:F2}, blacksteel={bsHubMinusWing:F2}");

            // 企业家叠加层实时生效
            var epProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "entrepreneur", "entrepreneur.ability.A01", useRouteOverlay: false, useCampOverlay: false);
            epProf.ActiveEntrepreneurTuning = (epProf.ActiveEntrepreneurTuning ?? new EntrepreneurLayer3Params { EntrepreneurId = "entrepreneur.ability.A01" }).Clone();
            epProf.ActiveEntrepreneurTuning.EntranceRedRushBias = 6.0;
            epProf.ActiveEntrepreneurTuning.EntranceFlankAloneBias = 0.0;
            double epHighRedGap = spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("A-02"), new ValueProfileService(epProf))
                                - spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("B-01"), new ValueProfileService(epProf));
            epProf.ActiveEntrepreneurTuning.EntranceRedRushBias = -4.0;
            double epLowRedGap = spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("A-02"), new ValueProfileService(epProf))
                               - spatial4.EvaluateCandidateSpatialDelta(obsFirst, Cand("B-01"), new ValueProfileService(epProf));
            Assert(epHighRedGap > epLowRedGap + 10.0,
                $"Entrepreneur EntranceRedRushBias must shift entrance priority: high={epHighRedGap:F2}, low={epLowRedGap:F2}");

            // 5b) 已入场城市（不可选位置）的先后手顺序与所用企业家必须直接影响后入场玩家的避让惩罚
            var vRival1st = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 4, new Dictionary<int, string> { [1] = "A-02" });
            var vRival3rd = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 4, new Dictionary<int, string> { [3] = "A-02" });
            var obsRv1st = new BotObservation { View = vRival1st, SeatPlayerId = 4, Round = 1, MaxRounds = 8, Self = vRival1st.Players[3] };
            var obsRv3rd = new BotObservation { View = vRival3rd, SeatPlayerId = 4, Round = 1, MaxRounds = 8, Self = vRival3rd.Players[3] };
            double sA01Vs1st = spatial4.EvaluateCandidateSpatialDelta(obsRv1st, Cand("A-01"), vp);
            double sA01Vs3rd = spatial4.EvaluateCandidateSpatialDelta(obsRv3rd, Cand("A-01"), vp);
            Assert(sA01Vs1st < sA01Vs3rd - 1.5,
                $"1st-mover rival placed on A-02 must repel adjacent same-region A-01 more than 3rd-mover rival: vs1st={sA01Vs1st:F2}, vs3rd={sA01Vs3rd:F2}");

            var rvEpProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "entrepreneur", "entrepreneur.ability.M13", useRouteOverlay: false, useCampOverlay: false);
            rvEpProf.EntrepreneurProfiles = new Dictionary<string, EntrepreneurLayer3Params>(StringComparer.Ordinal)
            {
                ["entrepreneur.ability.P09"] = new EntrepreneurLayer3Params { EntrepreneurId = "entrepreneur.ability.P09", EntranceRivalRepelBias = 5.0, EntranceRedRushBias = 4.0 },
                ["entrepreneur.ability.T09"] = new EntrepreneurLayer3Params { EntrepreneurId = "entrepreneur.ability.T09", EntranceRivalRepelBias = -1.0, EntranceRedRushBias = -2.0 }
            };
            var vpRvEp = new ValueProfileService(rvEpProf);
            var vRvAggressiveEp = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 2, new Dictionary<int, string> { [1] = "A-02" });
            vRvAggressiveEp.Entrepreneurs = new EntrepreneurStateView
            {
                Enabled = true,
                Players = new List<EntrepreneurPlayerView>
                {
                    new EntrepreneurPlayerView { PlayerId = 1, DefinitionId = "entrepreneur.ability.P09" },
                    new EntrepreneurPlayerView { PlayerId = 2, DefinitionId = "entrepreneur.ability.M13" }
                }
            };
            var vRvPassiveEp = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 2, new Dictionary<int, string> { [1] = "A-02" });
            vRvPassiveEp.Entrepreneurs = new EntrepreneurStateView
            {
                Enabled = true,
                Players = new List<EntrepreneurPlayerView>
                {
                    new EntrepreneurPlayerView { PlayerId = 1, DefinitionId = "entrepreneur.ability.T09" },
                    new EntrepreneurPlayerView { PlayerId = 2, DefinitionId = "entrepreneur.ability.M13" }
                }
            };
            double sA01VsAggEp = spatial4.EvaluateCandidateSpatialDelta(
                new BotObservation { View = vRvAggressiveEp, SeatPlayerId = 2, Round = 1, MaxRounds = 8, Self = vRvAggressiveEp.Players[1] }, Cand("A-01"), vpRvEp);
            double sA01VsPasEp = spatial4.EvaluateCandidateSpatialDelta(
                new BotObservation { View = vRvPassiveEp, SeatPlayerId = 2, Round = 1, MaxRounds = 8, Self = vRvPassiveEp.Players[1] }, Cand("A-01"), vpRvEp);
            Assert(sA01VsAggEp < sA01VsPasEp - 3.0,
                $"Placed rival with high EntranceRivalRepelBias entrepreneur must repel adjacent A-01 more: agg={sA01VsAggEp:F2}, pas={sA01VsPasEp:F2}");

            // 5c) 城市样式与初始设施供应区作为选座输入实时生效
            var styleProf = ValueProfileFactory.ComposeEffectiveProfile(factory, "enterprise", string.Empty, useRouteOverlay: false, useCampOverlay: false);
            styleProf.ActiveCityStyleProfiles = new Dictionary<string, CityStyleStrategyOverlay>(StringComparer.Ordinal)
            {
                ["city_style_composite_power_system"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_composite_power_system", EntranceRedRushBias = 8.0, EntranceFlankAloneBias = -4.0 },
                ["city_style_city_construction_frontier"] = new CityStyleStrategyOverlay { CityStyleId = "city_style_city_construction_frontier", EntranceRedRushBias = -4.0, EntranceFlankAloneBias = 8.0 }
            };
            var vpStyle = new ValueProfileService(styleProf);
            var vStyleRed = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 1, new Dictionary<int, string>());
            vStyleRed.Decks = new PublicDeckStateView { PublicCityStyleSupplyIds = new List<string> { "city_style_composite_power_system" } };
            var vStyleFlank = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 1, new Dictionary<int, string>());
            vStyleFlank.Decks = new PublicDeckStateView { PublicCityStyleSupplyIds = new List<string> { "city_style_city_construction_frontier" } };
            double styRedGap = spatial4.EvaluateCandidateSpatialDelta(new BotObservation { View = vStyleRed, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vStyleRed.Players[0] }, Cand("A-02"), vpStyle)
                             - spatial4.EvaluateCandidateSpatialDelta(new BotObservation { View = vStyleRed, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vStyleRed.Players[0] }, Cand("B-01"), vpStyle);
            double styFlankGap = spatial4.EvaluateCandidateSpatialDelta(new BotObservation { View = vStyleFlank, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vStyleFlank.Players[0] }, Cand("A-02"), vpStyle)
                               - spatial4.EvaluateCandidateSpatialDelta(new BotObservation { View = vStyleFlank, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vStyleFlank.Players[0] }, Cand("B-01"), vpStyle);
            Assert(styRedGap > styFlankGap + 3.0,
                $"Visible CityStyleStrategyOverlay must shift entrance red-rush preference: redStyleGap={styRedGap:F2}, flankStyleGap={styFlankGap:F2}");

            // 初始设施供应区（廉价+入场节奏+高基础矿需求 vs 昂贵纯金券无入场设施）实时改变选座评分
            var synthDefs = new GameContentDefinitions
            {
                CityStyles = new List<YC.Domain.CityStyles.CityStyleDefinition>
                {
                    new YC.Domain.CityStyles.CityStyleDefinition
                    {
                        CityStyleId = "synth_blue_style",
                        Level = 1,
                        DeclarationRequirement = new YC.Domain.CityStyles.CityStyleRequirement
                        {
                            RequiredFacilityCount = 2,
                            RequiredPatternCells = new List<YC.Domain.CityStyles.CityStylePatternCell>
                            {
                                new YC.Domain.CityStyles.CityStylePatternCell { AllowedFacilityColors = new List<string> { "blue" } },
                                new YC.Domain.CityStyles.CityStylePatternCell { AllowedFacilityColors = new List<string> { "blue" } }
                            }
                        }
                    }
                },
                Facilities = new List<YC.Domain.Facilities.FacilityCardDefinition>
                {
                    new YC.Domain.Facilities.FacilityCardDefinition
                    {
                        FacilityId = "synth_fac_cheap_entry_blue",
                        Color = "blue",
                        HasEntryEffect = true,
                        GoldVoucherCost = 0,
                        ResourceCost = new ResourceSet { Originium = 1, Iron = 1 }
                    },
                    new YC.Domain.Facilities.FacilityCardDefinition
                    {
                        FacilityId = "synth_fac_expensive_gold_red",
                        Color = "red",
                        HasEntryEffect = false,
                        GoldVoucherCost = 22,
                        ResourceCost = new ResourceSet()
                    }
                }
            };
            var vFacCheap = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 1, new Dictionary<int, string>());
            vFacCheap.Decks = new PublicDeckStateView
            {
                PublicCityStyleSupplyIds = new List<string> { "synth_blue_style" },
                PublicFacilitySupplyIds = new List<string> { "synth_fac_cheap_entry_blue", "synth_fac_cheap_entry_blue" }
            };
            var vFacExp = BuildEntranceView(new List<int> { 1, 2, 3, 4 }, 1, new Dictionary<int, string>());
            vFacExp.Decks = new PublicDeckStateView
            {
                PublicCityStyleSupplyIds = new List<string> { "synth_blue_style" },
                PublicFacilitySupplyIds = new List<string> { "synth_fac_expensive_gold_red", "synth_fac_expensive_gold_red" }
            };
            double facCheapScore = spatial4.EvaluateCandidateSpatialDelta(
                new BotObservation { View = vFacCheap, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vFacCheap.Players[0], PublicDefinitions = synthDefs }, Cand("A-02"), vp);
            double facExpScore = spatial4.EvaluateCandidateSpatialDelta(
                new BotObservation { View = vFacExp, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = vFacExp.Players[0], PublicDefinitions = synthDefs }, Cand("A-02"), vp);
            Assert(Math.Abs(facCheapScore - facExpScore) > 1.0,
                $"Initial FacilitySupply composition & style color synergy must affect entrance score: cheapBasicBlue={facCheapScore:F2}, expGoldRed={facExpScore:F2}");

            // 6) 三人图 B-01 InitialEntranceReward (2源石+2铁+2碎石) 必须由 BotInteractionCandidateBuilder 精确纳入 SelfDelta
            var map3 = new MapQueryService(StaticMapDefinitions.Resolve(StaticMapDefinitions.ThreePlayerMapId));
            var v3 = new GameStateView
            {
                GameId = "reg08-3p-reward",
                StateRevision = 1,
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.ThreePlayerMapId,
                Round = 1,
                MaxRounds = 8,
                StartPlayerId = 1,
                LaunchPlayerOrder = new List<int> { 1, 2, 3 },
                Phase = GamePhase.Entrance,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 20, Resources = new ResourceSet { GoldVoucher = 10 } },
                    new PlayerStateView { PlayerId = 2, InfluenceSupply = 20, Resources = new ResourceSet { GoldVoucher = 12 } },
                    new PlayerStateView { PlayerId = 3, InfluenceSupply = 20, Resources = new ResourceSet { GoldVoucher = 18 } }
                },
                Map = new PublicMapStateView(),
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "int_ent_3p",
                        Kind = PlayerEntranceEffectExecutor.InteractionTypeId,
                        AnsweringPlayerId = 1,
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        CandidateIds = new List<string> { "A-01", "A-02", "B-01", "B-02", "C-01" }
                    }
                }
            };
            var adapter3 = new BotCandidateAdapter(map3);
            var obs3 = new BotObservation { View = v3, SeatPlayerId = 1, Round = 1, MaxRounds = 8, Self = v3.Players[0], OpenRequests = v3.Interactions };
            var cands3 = adapter3.EnumerateCandidates(obs3, valueProfileService: vp);
            var b01Cand3 = cands3.Single(c => c.TargetId == "B-01");
            Assert(b01Cand3.EffectSummary.SelfDelta.Originium == 2 &&
                   b01Cand3.EffectSummary.SelfDelta.Iron == 2 &&
                   b01Cand3.EffectSummary.SelfDelta.OriginiumShard == 2 &&
                   b01Cand3.EffectSummary.CoverageLevel == ValuationCoverageLevel.Full,
                $"3P map B-01 InitialEntranceReward must be populated in SelfDelta: {b01Cand3.EffectSummary.SelfDelta.Originium}/{b01Cand3.EffectSummary.SelfDelta.Iron}/{b01Cand3.EffectSummary.SelfDelta.OriginiumShard}");
        }

        private static void TestRegHarvestTollGoldBudgetTable()
        {
            var map4 = new MapQueryService(StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId));
            // 找一条距离起点城市恰好 2 条付费航道（过路费 4 金）的远端格，以及一条恰好 1 条付费航道覆盖 ≥2 个远端格的共享航道
            string startLoc = map4.Map.Locations.First(l => l != null && l.CanDockCity).LocationId;
            var route1 = map4.Map.Routes.First(r => r != null && (r.FromLocationId == startLoc || r.ToLocationId == startLoc || (r.CoveredLocationIds != null && r.CoveredLocationIds.Contains(startLoc))));
            var r1Locs = new List<string>();
            if (route1.CoveredLocationIds != null) r1Locs.AddRange(route1.CoveredLocationIds);
            if (!r1Locs.Contains(route1.FromLocationId)) r1Locs.Add(route1.FromLocationId);
            if (!r1Locs.Contains(route1.ToLocationId)) r1Locs.Add(route1.ToLocationId);
            string midLoc = r1Locs.First(l => l != startLoc);
            var route2 = map4.Map.Routes.First(r => r != null && r.RouteId != route1.RouteId &&
                ((r.CoveredLocationIds != null && r.CoveredLocationIds.Contains(midLoc)) || r.FromLocationId == midLoc || r.ToLocationId == midLoc) &&
                !((r.CoveredLocationIds != null && r.CoveredLocationIds.Contains(startLoc)) || r.FromLocationId == startLoc || r.ToLocationId == startLoc));
            var r2Locs = new List<string>();
            if (route2.CoveredLocationIds != null) r2Locs.AddRange(route2.CoveredLocationIds);
            if (!r2Locs.Contains(route2.FromLocationId)) r2Locs.Add(route2.FromLocationId);
            if (!r2Locs.Contains(route2.ToLocationId)) r2Locs.Add(route2.ToLocationId);
            string farLoc = r2Locs.First(l => l != midLoc && !r1Locs.Contains(l));

            var prof = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: false);
            prof.FormulaTuning.HarvestTollPotentialWeight = 0.80;
            prof.FormulaTuning.HarvestTollCliffRampRatio = 0.0; // 纯阶跃悬崖验证
            var staticVp = new ValueProfileService(prof);

            GameStateView MakeView(int gold, GamePhase phase, List<InfluencePlacementView> infs, List<ResourceTokenView> toks, List<string> roads = null)
            {
                return new GameStateView
                {
                    GameId = string.Empty, // 合成单测不走缓存
                    StateRevision = 0,
                    ViewerRole = GameStateViewerRole.Player,
                    ViewerPlayerId = 1,
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    Round = 5,
                    MaxRounds = 8,
                    Phase = phase,
                    Players = new List<PlayerStateView>
                    {
                        new PlayerStateView
                        {
                            PlayerId = 1,
                            CityLocationId = startLoc,
                            InfluenceSupply = 15,
                            Resources = new ResourceSet { GoldVoucher = gold }
                        }
                    },
                    Map = new PublicMapStateView
                    {
                        Influences = infs,
                        ResourceTokens = toks,
                        RoadRouteIds = roads ?? new List<string>()
                    }
                };
            }

            // 1) 单格远端至纯源石矿（需 4 金过路费）：g=4->2 触发悬崖损失，g=6->4 无额外悬崖损失，且 4->2 与 2->4 严格正负守恒
            var singleInfs = new List<InfluencePlacementView> { new InfluencePlacementView { InfluenceId = "i_far", PlayerId = 1, LocationId = farLoc, SlotId = $"location:{farLoc}:0" } };
            var singleToks = new List<ResourceTokenView> { new ResourceTokenView { LocationId = farLoc, ResourceType = ResourceType.PureOriginium, Amount = 1 } };

            var v4 = MakeView(4, GamePhase.ActionRound1, singleInfs, singleToks);
            var v6 = MakeView(6, GamePhase.ActionRound1, singleInfs, singleToks);
            var v2 = MakeView(2, GamePhase.ActionRound1, singleInfs, singleToks);
            var vp4 = DynamicMarginalPricingService.BindObservation(staticVp, new BotObservation { View = v4, SeatPlayerId = 1, Round = 5, MaxRounds = 8, Phase = GamePhase.ActionRound1, Self = v4.Players[0] }, null, map4);
            var vp6 = DynamicMarginalPricingService.BindObservation(staticVp, new BotObservation { View = v6, SeatPlayerId = 1, Round = 5, MaxRounds = 8, Phase = GamePhase.ActionRound1, Self = v6.Players[0] }, null, map4);
            var vp2 = DynamicMarginalPricingService.BindObservation(staticVp, new BotObservation { View = v2, SeatPlayerId = 1, Round = 5, MaxRounds = 8, Phase = GamePhase.ActionRound1, Self = v2.Players[0] }, null, map4);

            double spend4to2 = vp4.DynamicPricing.EvaluateResourceDelta(AssetValueKind.GoldVoucher, -2, vp4, 5);
            double spend6to4 = vp6.DynamicPricing.EvaluateResourceDelta(AssetValueKind.GoldVoucher, -2, vp6, 5);
            double earn2to4 = vp2.DynamicPricing.EvaluateResourceDelta(AssetValueKind.GoldVoucher, +2, vp2, 5);
            Assert(spend4to2 < spend6to4 - 4.0,
                $"Single remote mine (toll=4): spending 4->2 ({spend4to2:F2}) must be significantly costlier than 6->4 ({spend6to4:F2})");
            Assert(Math.Abs(spend4to2 + earn2to4) < 1e-6,
                $"Harvest toll potential must be strictly conservative: spend(4->2)={spend4to2:F4} + earn(2->4)={earn2to4:F4} != 0");

            // 2) 采集阶段（ResourceCollection）必须自动关闭势能表，避免采集付过路费时自指惩罚
            var vCol = MakeView(4, GamePhase.ResourceCollection, singleInfs, singleToks);
            var vpCol = DynamicMarginalPricingService.BindObservation(staticVp, new BotObservation { View = vCol, SeatPlayerId = 1, Round = 5, MaxRounds = 8, Phase = GamePhase.ResourceCollection, Self = vCol.Players[0] }, null, map4);
            Assert(vpCol.DynamicPricing.GetCurve(AssetValueKind.GoldVoucher).HarvestTollPotential == null,
                "ResourceCollection phase must disable HarvestTollPotential to prevent self-penalization");

            // 3) 公路免费连通时（0 过路费）势能表必须为空，不产生虚假低金溢价
            var vFree = MakeView(4, GamePhase.ActionRound1, singleInfs, singleToks, roads: new List<string> { route1.RouteId, route2.RouteId });
            var vpFree = DynamicMarginalPricingService.BindObservation(staticVp, new BotObservation { View = vFree, SeatPlayerId = 1, Round = 5, MaxRounds = 8, Phase = GamePhase.ActionRound1, Self = vFree.Players[0] }, null, map4);
            Assert(vpFree.DynamicPricing.GetCurve(AssetValueKind.GoldVoucher).HarvestTollPotential == null,
                "Free-connected mine via roads must produce null HarvestTollPotential");

            // 4) 多格共享同一付费航道：只付 1 次 2 金即可同时解锁 2 格矿，Φ[2] 必须大于单格矿的 Φ[2]
            var sharedRoute = map4.Map.Routes.FirstOrDefault(r => r != null && r.CoveredLocationIds != null && r.CoveredLocationIds.Count >= 3 && r.CoveredLocationIds.Contains(startLoc));
            Assert(sharedRoute != null, "Expected a shared 3+ location route touching startLoc on 4P map");
            {
                var otherLocs = sharedRoute.CoveredLocationIds.Where(l => l != startLoc).Take(2).ToList();
                var oneInfs = new List<InfluencePlacementView> { new InfluencePlacementView { InfluenceId = "s1", PlayerId = 1, LocationId = otherLocs[0], SlotId = $"location:{otherLocs[0]}:0" } };
                var oneToks = new List<ResourceTokenView> { new ResourceTokenView { LocationId = otherLocs[0], ResourceType = ResourceType.PureOriginium, Amount = 1 } };
                var twoInfs = new List<InfluencePlacementView>
                {
                    new InfluencePlacementView { InfluenceId = "s1", PlayerId = 1, LocationId = otherLocs[0], SlotId = $"location:{otherLocs[0]}:0" },
                    new InfluencePlacementView { InfluenceId = "s2", PlayerId = 1, LocationId = otherLocs[1], SlotId = $"location:{otherLocs[1]}:0" }
                };
                var twoToks = new List<ResourceTokenView>
                {
                    new ResourceTokenView { LocationId = otherLocs[0], ResourceType = ResourceType.PureOriginium, Amount = 1 },
                    new ResourceTokenView { LocationId = otherLocs[1], ResourceType = ResourceType.PureOriginium, Amount = 1 }
                };
                var tblOne = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(MakeView(2, GamePhase.ActionRound1, oneInfs, oneToks), 1, 5, GamePhase.ActionRound1, staticVp, map4);
                var tblTwo = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(MakeView(2, GamePhase.ActionRound1, twoInfs, twoToks), 1, 5, GamePhase.ActionRound1, staticVp, map4);
                Assert(tblOne != null && tblTwo != null && tblTwo[2] > tblOne[2] + 5.0,
                    $"Shared paid route must unlock both mines at g=2: one={tblOne?[2]:F2}, two={tblTwo?[2]:F2}");
            }
        }

        private static void TestRegHarvestTollAmountAndCacheIsolation()
        {
            var map4 = new MapQueryService(StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId));
            string startLoc = map4.Map.Locations.First(l => l != null && l.CanDockCity).LocationId;
            var adjRoute = map4.Map.Routes.First(r => r != null && (r.FromLocationId == startLoc || r.ToLocationId == startLoc || (r.CoveredLocationIds != null && r.CoveredLocationIds.Contains(startLoc))));
            string nearLoc = (adjRoute.CoveredLocationIds != null && adjRoute.CoveredLocationIds.Any(l => l != startLoc))
                ? adjRoute.CoveredLocationIds.First(l => l != startLoc)
                : (adjRoute.FromLocationId == startLoc ? adjRoute.ToLocationId : adjRoute.FromLocationId);

            var profA = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: false);
            profA.FormulaTuning.HarvestTollPotentialWeight = 0.60;
            profA.FormulaTuning.HarvestTollCliffRampRatio = 0.0;
            var vpA = new ValueProfileService(profA);

            var profB = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: false);
            profB.FormulaTuning.HarvestTollPotentialWeight = 0.60;
            profB.FormulaTuning.HarvestTollCliffRampRatio = 0.0;
            profB.RoundConversionCurves[AssetValueKind.Iron] = new[] { 1.5, 1.5, 1.5, 1.5, 1.5, 1.5, 1.5, 1.5 };
            var vpB = new ValueProfileService(profB);

            GameStateView MakeCachedView(string gid, int rev, GamePhase phase, List<ResourceTokenView> toks)
            {
                return new GameStateView
                {
                    GameId = gid,
                    StateRevision = rev,
                    ViewerRole = GameStateViewerRole.Player,
                    ViewerPlayerId = 1,
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    Round = 5,
                    MaxRounds = 8,
                    Phase = phase,
                    Players = new List<PlayerStateView>
                    {
                        new PlayerStateView { PlayerId = 1, CityLocationId = startLoc, InfluenceSupply = 10, Resources = new ResourceSet { GoldVoucher = 4 } }
                    },
                    Map = new PublicMapStateView
                    {
                        Influences = new List<InfluencePlacementView> { new InfluencePlacementView { InfluenceId = "i1", PlayerId = 1, LocationId = nearLoc, SlotId = $"location:{nearLoc}:0" } },
                        ResourceTokens = toks,
                        RoadRouteIds = new List<string>()
                    }
                };
            }

            // 1) Amount=3 与 3 条 Amount=1 必须严格等价且显著高于 Amount=1；Amount<=0 必须无增益
            var tAmt1 = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(
                MakeCachedView("reg10_g0", 10, GamePhase.ActionRound1, new List<ResourceTokenView> { new ResourceTokenView { LocationId = nearLoc, ResourceType = ResourceType.Iron, Amount = 1 } }),
                1, 5, GamePhase.ActionRound1, vpA, map4);
            var tAmt3 = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(
                MakeCachedView("reg10_g1", 10, GamePhase.ActionRound1, new List<ResourceTokenView> { new ResourceTokenView { LocationId = nearLoc, ResourceType = ResourceType.Iron, Amount = 3 } }),
                1, 5, GamePhase.ActionRound1, vpA, map4);
            var tThree1 = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(
                MakeCachedView("reg10_g2", 10, GamePhase.ActionRound1, new List<ResourceTokenView>
                {
                    new ResourceTokenView { LocationId = nearLoc, ResourceType = ResourceType.Iron, Amount = 1 },
                    new ResourceTokenView { LocationId = nearLoc, ResourceType = ResourceType.Iron, Amount = 1 },
                    new ResourceTokenView { LocationId = nearLoc, ResourceType = ResourceType.Iron, Amount = 1 }
                }),
                1, 5, GamePhase.ActionRound1, vpA, map4);
            Assert(tAmt3 != null && tThree1 != null && Math.Abs(tAmt3[2] - tThree1[2]) < 1e-6 && tAmt3[2] > (tAmt1?[2] ?? 0.0) + 0.5,
                $"Amount=3 ({tAmt3?[2]:F3}) must equal 3x Amount=1 ({tThree1?[2]:F3}) and exceed Amount=1 ({tAmt1?[2]:F3})");

            var tZero = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(
                MakeCachedView("reg10_g3", 10, GamePhase.ActionRound1, new List<ResourceTokenView> { new ResourceTokenView { LocationId = nearLoc, ResourceType = ResourceType.Iron, Amount = 0 } }),
                1, 5, GamePhase.ActionRound1, vpA, map4);
            Assert(tZero == null, "Amount=0 token must yield null HarvestTollPotential");

            // 2) 相同 GameId/StateRevision/GoldUnit 但不同铁单价配置不得读脏缓存
            var sameView = MakeCachedView("reg10_cache", 42, GamePhase.ActionRound1, new List<ResourceTokenView> { new ResourceTokenView { LocationId = nearLoc, ResourceType = ResourceType.Iron, Amount = 2 } });
            var tProfA = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(sameView, 1, 5, GamePhase.ActionRound1, vpA, map4);
            var tProfB = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(sameView, 1, 5, GamePhase.ActionRound1, vpB, map4);
            Assert(tProfA != null && tProfB != null && tProfB[2] > tProfA[2] + 2.0,
                $"Different Iron price profiles on same GameId/Rev must not collide in cache: A={tProfA?[2]:F2}, B={tProfB?[2]:F2}");

            // 3) GameOver 阶段必须返回 null
            var tOver = DynamicMarginalPricingService.ComputeHarvestTollPotentialTable(
                MakeCachedView("reg10_over", 99, GamePhase.GameOver, new List<ResourceTokenView> { new ResourceTokenView { LocationId = nearLoc, ResourceType = ResourceType.PureOriginium, Amount = 1 } }),
                1, 8, GamePhase.GameOver, vpA, map4);
            Assert(tOver == null, "GameOver phase must return null HarvestTollPotential");
        }

        private static void TestRegOutletExclusionCapacityRebuildAndExactId()
        {
            var prof = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: false);
            var vp = new ValueProfileService(prof);

            // 构造出口 A(cap=2, floor=8, sourceId="enterprise.special.a1") 与出口 B(cap=1, floor=5, sourceId="enterprise.special.a10")
            var curve = new ResourceMarginalCurve
            {
                Kind = AssetValueKind.Iron,
                CurrentInventory = 3,
                TotalOutletCap = 3,
                SaturationCap = 7,
                BaseSaturationCap = 6,
                EndgameUnitsPerBatch = 6,
                EndgamePointsPerBatch = 1,
                AvgEndgameUnitValue = 2.0
            };
            var spanA = new ResourceBracketSpan(2, 8.0, false, "enterprise.special.a1", capacityUnits: 2);
            var spanB = new ResourceBracketSpan(3, 5.0, false, "enterprise.special.a10", capacityUnits: 1);
            curve.OutletSpans.Add(spanA);
            curve.OutletSpans.Add(spanB);
            curve.AllOutletSpans.Add(spanA);
            curve.AllOutletSpans.Add(spanB);

            // 排除 a1 后：a10 不得被误排除，且 a10 的有效容量必须重算为 1（EndUnitInclusive=1），绝不能扩成 3
            curve.BuildEffectiveOutletView("enterprise.special.a1", false, out var effSpans, out int effCap, out _, out _);
            Assert(effSpans.Count == 1 && effSpans[0].SourceId == "enterprise.special.a10",
                $"Excluding a1 must preserve a10 (got count={effSpans.Count})");
            Assert(effCap == 1 && effSpans[0].EndUnitInclusive == 1,
                $"After excluding A(cap=2), B(cap=1) must rebuild to EndUnitInclusive=1, got effCap={effCap}, end={effSpans[0].EndUnitInclusive}");

            // token 边界匹配验证：前缀 enterprise.a1 可匹配 enterprise.a1.lv2，绝不匹配 enterprise.a10
            Assert(ResourceMarginalCurve.MatchesOutletSourceId("enterprise.a1.lv2", "enterprise.a1"), "Expected dot-boundary match");
            Assert(!ResourceMarginalCurve.MatchesOutletSourceId("enterprise.a10", "enterprise.a1"), "Must not substring-match a1 vs a10");
        }

        private static void TestRegCompanyVirtualSupplyRollbackAndEnterpriseMultiTarget()
        {
            var prof = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "infected", string.Empty, useRouteOverlay: false);
            var vp = new ValueProfileService(prof);
            var analyzer = new EffectSpecValuationAnalyzer();

            // 1) Distinct 企业升级 count=2（未传 levels）必须得到 2 级而非 2*2=4 级
            var distinctSpec = new EffectSpec
            {
                EffectTypeId = YC.Domain.Enterprises.EnterpriseDistinctUpgradeFlow.TypeId,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "count", NormalizedValue.CreateInteger(2))
            };
            var distinctSum = analyzer.AnalyzeSpecs(new List<EffectSpec> { distinctSpec }, null, 1, 3, vp, ignoreCurrentAffordability: true);
            Assert(distinctSum.SelfDelta.EnterpriseUpgradeCount == 2,
                $"EnterpriseDistinctUpgradeFlow(count=2) must count 2 upgrades, got {distinctSum.SelfDelta.EnterpriseUpgradeCount}");

            // 2) 多目标定向升级（A 升 1 级 + B 升 1 级）必须完整保留双目标字典而非合并成 A 升 2 级
            var upgA = new EffectSpec
            {
                EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "enterpriseId", NormalizedValue.CreateString("enterprise.raythean"),
                    "levels", NormalizedValue.CreateInteger(1))
            };
            var upgB = new EffectSpec
            {
                EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "enterpriseId", NormalizedValue.CreateString("enterprise.rhine_lab"),
                    "levels", NormalizedValue.CreateInteger(1))
            };
            var multiSum = analyzer.AnalyzeSpecs(new List<EffectSpec> { upgA, upgB }, null, 1, 3, vp, ignoreCurrentAffordability: true);
            Assert(multiSum.SelfDelta.EnterpriseUpgradeCount == 2,
                $"Two single-level upgrades must total 2, got {multiSum.SelfDelta.EnterpriseUpgradeCount}");
            Assert(multiSum.TargetedEnterpriseUpgradeSteps.Count == 2 &&
                   multiSum.TargetedEnterpriseUpgradeSteps["enterprise.raythean"] == 1 &&
                   multiSum.TargetedEnterpriseUpgradeSteps["enterprise.rhine_lab"] == 1,
                $"Multi-target upgrades must track A:1 and B:1 separately, got count={multiSum.TargetedEnterpriseUpgradeSteps.Count}");
        }

        private static void TestRegStep5AndSectionRTrainableSensitivity()
        {
            // 1) 特派统一时间曲线随 DispatchTimeCurveEarlyScale / R7Scale 变化
            var ftLo = new TacticalFormulaParams { DispatchTimeCurveEarlyScale = 0.80, DispatchTimeCurveR7Scale = 0.20 };
            var ftHi = new TacticalFormulaParams { DispatchTimeCurveEarlyScale = 2.10, DispatchTimeCurveR7Scale = 0.90 };
            Assert(StrategicContextService.GetOperatorDispatchTimeFactor(1, GamePhase.ActionRound1, ftHi) >
                   StrategicContextService.GetOperatorDispatchTimeFactor(1, GamePhase.ActionRound1, ftLo) + 1.0,
                "DispatchTimeCurveEarlyScale must steer R1 dispatch factor");
            Assert(StrategicContextService.GetOperatorDispatchTimeFactor(7, GamePhase.ActionRound1, ftHi) >
                   StrategicContextService.GetOperatorDispatchTimeFactor(7, GamePhase.ActionRound1, ftLo) + 0.5,
                "DispatchTimeCurveR7Scale must steer R7 dispatch factor");

            // 2) 建房过剩金券补贴随 BuildGoldReserveNoOutlet 变化
            var prof = ValueProfileFactory.ComposeEffectiveProfile(ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: false);
            var vp = new ValueProfileService(prof);
            var cons = new ConsumptionExpectation { HasGoldToScoreOutlet = false };
            var ftLowRes = new TacticalFormulaParams { BuildGoldReserveNoOutlet = 6.0 };
            var ftHighRes = new TacticalFormulaParams { BuildGoldReserveNoOutlet = 22.0 };
            double bLow = StrategicContextService.ComputeExcessBuildGoldLiquidationBonus(cons, ftLowRes, vp, 4, curGold: 18, facilityGoldCost: 8, facilityScore: 2);
            double bHigh = StrategicContextService.ComputeExcessBuildGoldLiquidationBonus(cons, ftHighRes, vp, 4, curGold: 18, facilityGoldCost: 8, facilityScore: 2);
            Assert(bLow > bHigh + 0.5, $"Lower BuildGoldReserveNoOutlet must give higher build bonus: low={bLow:F2}, high={bHigh:F2}");

            // 3) ValueProfileFactory 主副企业混合与 R4 提前介入随参数变化
            var baseP = ValueProfileFactory.CreateDefault();
            var entOvA = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.mama_johns", LateGoldCurveDelta = 1.0, UpgradeFocusBias = 8.0 };
            var entOvB = new EnterpriseStrategyOverlay { EnterpriseId = "enterprise.raythean", LateGoldCurveDelta = 0.0, UpgradeFocusBias = 0.0 };
            baseP.EnvironmentProfiles["enterprise"].EnterpriseStrategyProfiles["enterprise.mama_johns"] = entOvA;
            baseP.EnvironmentProfiles["enterprise"].EnterpriseStrategyProfiles["enterprise.raythean"] = entOvB;
            baseP.EnvironmentProfiles["enterprise"].FormulaTuning.EnterprisePrimaryBlendWeight = 0.85;
            baseP.EnvironmentProfiles["enterprise"].FormulaTuning.EnterpriseLateGoldR4LeadIn = 0.90;
            var compHi = ValueProfileFactory.ComposeEffectiveProfile(baseP, "enterprise", string.Empty, useRouteOverlay: false,
                primaryEnterpriseId: "enterprise.mama_johns", secondaryEnterpriseId: "enterprise.raythean");
            baseP.EnvironmentProfiles["enterprise"].FormulaTuning.EnterprisePrimaryBlendWeight = 0.40;
            baseP.EnvironmentProfiles["enterprise"].FormulaTuning.EnterpriseLateGoldR4LeadIn = 0.10;
            var compLo = ValueProfileFactory.ComposeEffectiveProfile(baseP, "enterprise", string.Empty, useRouteOverlay: false,
                primaryEnterpriseId: "enterprise.mama_johns", secondaryEnterpriseId: "enterprise.raythean");
            Assert(compHi.ActiveSeatEnterpriseOverlay.UpgradeFocusBias > compLo.ActiveSeatEnterpriseOverlay.UpgradeFocusBias + 2.0,
                "EnterprisePrimaryBlendWeight must steer primary/secondary overlay blend");
            Assert(compHi.RoundConversionCurves[AssetValueKind.GoldVoucher][3] > compLo.RoundConversionCurves[AssetValueKind.GoldVoucher][3] + 0.3,
                "EnterpriseLateGoldR4LeadIn must steer R4 gold curve lead-in");
        }

        private static void TestRegUnifiedMainActionBudgetAndCompositeAlignment()
        {
            var session = CreateStandardSession(14141);
            var mapQuery = session.MapQuery;
            var analyzer = new EffectSpecValuationAnalyzer(mapQuery);
            var spatial = new SpatialValuationService(mapQuery);

            var extremeProf = ValueProfileFactory.CreateDefault("reg14-extreme-action-main");
            extremeProf.EnvironmentProfiles["enterprise"].EffectRoundCurves["action.main"] =
                new double[] { 0.0, -0.87, 0.0, 0.50, -0.35, -1.0, 0.65, -0.25 };
            extremeProf.EnvironmentProfiles["enterprise"].CityStyleStrategyProfiles["city_style_core_commercial_area"] =
                new CityStyleStrategyOverlay
                {
                    CityStyleId = "city_style_core_commercial_area",
                    SpecialActionPriorityMult = 0.25
                };
            var entR6Prof = ValueProfileFactory.ComposeEffectiveProfile(extremeProf, "enterprise", string.Empty, useRouteOverlay: false);
            var vpR6 = new ValueProfileService(entR6Prof);

            // 1) 非消耗外层主行动的 ExecuteMainAction（如刻俄柏）进入 ExtraActionCount=1（溢出动数），不受 action.main R6=-1.0 归零影响
            var execMainSpec = new EffectSpec
            {
                EffectTypeId = LuaDomainEffectTypeIds.ExecuteMainAction,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "player", NormalizedValue.CreateInteger(1),
                    "executionMode", NormalizedValue.CreateString("immediate"))
            };
            var freeMainSum = analyzer.AnalyzeSpecs(new List<EffectSpec> { execMainSpec }, null, 1, 6, vpR6,
                ignoreCurrentAffordability: true, overflowActionValue: 13.0, outerConsumesMainAction: false);
            Assert(freeMainSum.ExtraActionCount == 1 && freeMainSum.SelfDelta.MainActionCount == 0 && !freeMainSum.IncludesWholeActionBudget,
                $"Free ExecuteMainAction must enter ExtraActionCount=1, got extra={freeMainSum.ExtraActionCount}, main={freeMainSum.SelfDelta.MainActionCount}, whole={freeMainSum.IncludesWholeActionBudget}");
            double freeMainVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(freeMainSum, vpR6, null, 1, 6, overflowActionValue: 13.0);
            Assert(Math.Abs(freeMainVal - 13.0) < 1e-6,
                $"Free ExecuteMainAction at R6 (action.main curve=-1.0) must value at OverflowAction=13.0, got {freeMainVal:F4}");

            // 2) 1 换 2 动（GrantMainActions amount=2，outerConsumesMainAction=true）：第 1 动包装主行动本体，第 2 动进入 ExtraActionCount=1 且绝不被 IncludesWholeActionBudget 吞掉
            var grant2Spec = new EffectSpec
            {
                EffectTypeId = CityStyleSpecialActionEffectTypeIds.GrantMainActions,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "player", NormalizedValue.CreateInteger(1),
                    "amount", NormalizedValue.CreateInteger(2))
            };
            var grant2Sum = analyzer.AnalyzeSpecs(new List<EffectSpec> { grant2Spec }, null, 1, 6, vpR6,
                ignoreCurrentAffordability: true, overflowActionValue: 13.0, outerConsumesMainAction: true);
            Assert(grant2Sum.IncludesWholeActionBudget && grant2Sum.SelfDelta.MainActionCount == 1 && grant2Sum.ExtraActionCount == 1,
                $"1-for-2 GrantMainActions must split into MainActionCount=1 + ExtraActionCount=1, got main={grant2Sum.SelfDelta.MainActionCount}, extra={grant2Sum.ExtraActionCount}, whole={grant2Sum.IncludesWholeActionBudget}");
            var grant2Core = EffectSpecValuationAnalyzer.EvaluateSummaryCore(grant2Sum, vpR6, null, 1, 6, overflowActionValue: 13.0);
            Assert(Math.Abs(grant2Core.ExtraBudgetValue - 13.0) < 1e-6,
                $"IncludesWholeActionBudget must NOT swallow ExtraActionCount=+1: extraBudget={grant2Core.ExtraBudgetValue:F4}");

            // 3) R6–R8 免费 MoveCity 与免费 Explore 全回合参与动数计算（不再被 R<=5 截断），且补动移城不受 L3 city.move 曲线倒扣漂移
            var viewR6 = new GameStateView
            {
                GameId = "reg14-r6",
                Round = 6,
                MaxRounds = 8,
                Phase = GamePhase.ActionRound1,
                RuleConfiguration = new GameRuleConfiguration { EnabledExpansionIds = new List<string> { "core", "enterprise" } },
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView
                    {
                        PlayerId = 1,
                        CityLocationId = "C-02",
                        InfluenceSupply = 6,
                        Resources = new ResourceSet { GoldVoucher = 12, OriginiumShard = 4 }
                    }
                },
                Map = new PublicMapStateView(),
                Decks = new PublicDeckStateView
                {
                    EventDeckGreenCount = 6,
                    EventDeckYellowCount = 6,
                    EventDeckRedCount = 6
                }
            };
            var freeMoveSpec = new EffectSpec
            {
                EffectTypeId = CityMoveEffectTypeIds.Move,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "player", NormalizedValue.CreateInteger(1),
                    "waiveBaseCost", NormalizedValue.CreateBoolean(true),
                    "consumeMainAction", NormalizedValue.CreateBoolean(false))
            };
            var freeMoveR6 = analyzer.AnalyzeSpecs(new List<EffectSpec> { freeMoveSpec }, viewR6, 1, 6, vpR6,
                overflowActionValue: 12.0, outerConsumesMainAction: false);
            Assert(freeMoveR6.ExtraActionCount == 1 && freeMoveR6.BonusCityMoveCount == 1,
                $"Free MoveCity at R6 with unrevealed targets must enter ExtraActionCount=1 & BonusCityMoveCount=1, got extra={freeMoveR6.ExtraActionCount}, bonusMv={freeMoveR6.BonusCityMoveCount}");

            var profMoveLo = ValueProfileFactory.ComposeEffectiveProfile(extremeProf, "enterprise", string.Empty, useRouteOverlay: false);
            profMoveLo.EffectRoundCurves["city.move"] = new double[] { 0, 0, 0, 0, 0, -0.85, 0, 0 };
            var profMoveHi = ValueProfileFactory.ComposeEffectiveProfile(extremeProf, "enterprise", string.Empty, useRouteOverlay: false);
            profMoveHi.EffectRoundCurves["city.move"] = new double[] { 0, 0, 0, 0, 0, 0.85, 0, 0 };
            var vpMoveLo = new ValueProfileService(profMoveLo);
            var vpMoveHi = new ValueProfileService(profMoveHi);
            var obsR6 = new BotObservation { View = viewR6, SeatPlayerId = 1, Round = 6, MaxRounds = 8, Self = viewR6.Players[0] };
            var sumMoveLo = analyzer.AnalyzeSpecs(new List<EffectSpec> { freeMoveSpec }, viewR6, 1, 6, vpMoveLo, overflowActionValue: 12.0, outerConsumesMainAction: false);
            var sumMoveHi = analyzer.AnalyzeSpecs(new List<EffectSpec> { freeMoveSpec }, viewR6, 1, 6, vpMoveHi, overflowActionValue: 12.0, outerConsumesMainAction: false);
            double totMoveLo = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(sumMoveLo, vpMoveLo, viewR6, 1, 6, 12.0) +
                               spatial.EvaluateCandidateSpatialDelta(obsR6, new BotCandidate { Category = "ability_action", EffectSummary = sumMoveLo }, vpMoveLo);
            double totMoveHi = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(sumMoveHi, vpMoveHi, viewR6, 1, 6, 12.0) +
                               spatial.EvaluateCandidateSpatialDelta(obsR6, new BotCandidate { Category = "ability_action", EffectSummary = sumMoveHi }, vpMoveHi);
            Assert(Math.Abs(totMoveHi - totMoveLo) < 1e-6,
                $"Bonus MoveCity Analyzer+Spatial total must NOT drift with L3 city.move curve (-0.85 vs +0.85): lo={totMoveLo:F4}, hi={totMoveHi:F4}");

            var freeExploreSpec = new EffectSpec
            {
                EffectTypeId = ExplorationEffectTypeIds.Explore,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "player", NormalizedValue.CreateInteger(1),
                    "consumeMainAction", NormalizedValue.CreateBoolean(false))
            };
            var freeExploreR6 = analyzer.AnalyzeSpecs(new List<EffectSpec> { freeExploreSpec }, viewR6, 1, 6, vpR6,
                overflowActionValue: 12.0, outerConsumesMainAction: false);
            Assert(freeExploreR6.ExtraActionCount == 1,
                $"Free Explore at R6 with reachable unrevealed tiles must enter ExtraActionCount=1, got {freeExploreR6.ExtraActionCount}");

            // 排除边界守恒：放置 / 调度 / 升企 / 企特 均不计入 ExtraActionCount
            var nonMainSpecs = new List<EffectSpec>
            {
                new EffectSpec
                {
                    EffectTypeId = InfluenceEffectTypeIds.PlaceInfluence,
                    NormalizedArguments = ItemTransferEffectExecutor.Object("player", NormalizedValue.CreateInteger(1), "count", NormalizedValue.CreateInteger(1))
                },
                new EffectSpec
                {
                    EffectTypeId = InfluenceEffectTypeIds.MoveInfluence,
                    NormalizedArguments = ItemTransferEffectExecutor.Object("player", NormalizedValue.CreateInteger(1), "count", NormalizedValue.CreateInteger(1))
                },
                new EffectSpec
                {
                    EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise,
                    NormalizedArguments = ItemTransferEffectExecutor.Object("levels", NormalizedValue.CreateInteger(1))
                },
                new EffectSpec
                {
                    EffectTypeId = LuaDomainEffectTypeIds.ActivateEnterpriseSpecial,
                    NormalizedArguments = ItemTransferEffectExecutor.Object("player", NormalizedValue.CreateInteger(1))
                }
            };
            var nonMainSum = analyzer.AnalyzeSpecs(nonMainSpecs, viewR6, 1, 6, vpR6,
                ignoreCurrentAffordability: true, overflowActionValue: 12.0, outerConsumesMainAction: false);
            Assert(nonMainSum.ExtraActionCount == 0,
                $"Deploy/Dispatch/EnterpriseUpgrade/EnterpriseSpecial must NOT add ExtraActionCount, got {nonMainSum.ExtraActionCount}");

            // 4) 7c 双向精确对齐 + SpecialActionPriorityMult=0.25 剥离内嵌主行动本体 + 'special' 允许池
            var tacExtreme = new TacticalDecisionService(mapQuery, extremeProf, new TacticalScoringOptions
            {
                EnableLocalSpatialEval = false,
                EnableOneStepStyleEval = false,
                EnableStrategicBonus = false,
                EnableRelationBonus = false
            });
            var scEnt = new StrategicContext { SeatPlayerId = 1, RouteStance = StrategicRouteStance.RedZone };
            var baseBuildR6 = new BotCandidate
            {
                CandidateId = "m:build_r6",
                Category = "build_facility",
                CommandKind = GameCommandKind.BuildFacility,
                EffectSummary = new CandidateEffectSummary { ConsumesMainAction = true, SelfDelta = new AssetDelta { Score = 2 } }
            };
            var commSummaryR6 = new CandidateEffectSummary
            {
                ConsumesMainAction = true,
                IncludesWholeActionBudget = true,
                SelfDelta = new AssetDelta { Originium = 1, MainActionCount = 1 },
                AllowedWrappedMainActions = new List<string> { "build", "explore", "move_city", "deploy", "dispatch" }
            };
            var boundVpR6 = tacExtreme.ResolveProfileForObservation(obsR6, scEnt);
            double rawCommR6 = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(commSummaryR6, boundVpR6, viewR6, 1, 6, 10.0);
            double scalableR6 = Math.Max(0.0, rawCommR6 - boundVpR6.GetEffectValue("action.main", 6));
            commSummaryR6.MechanismScoreBonus += (0.25 - 1.0) * scalableR6;
            var commCandR6 = new BotCandidate
            {
                CandidateId = "s:core_comm_r6",
                Category = "ability_action",
                CommandKind = GameCommandKind.UseSpecialAction,
                EffectSummary = commSummaryR6
            };
            var decR6 = tacExtreme.SelectDecision(obsR6, new[] { baseBuildR6, commCandR6 }, scEnt, null, null, new Random(1));
            var baseScoreR6 = tacExtreme.ScoreCandidate(obsR6, baseBuildR6, scEnt, null, null);
            Assert(decR6.SelectedCandidateId == "s:core_comm_r6" &&
                   decR6.Breakdown.FinalScore > baseScoreR6.FinalScore + 0.25,
                $"R6 (action.main=-1.0, act_m=0.25) composite core_commercial_area must strictly dominate base build: sel={decR6.SelectedCandidateId}, comm={decR6.Breakdown.FinalScore:F3}, base={baseScoreR6.FinalScore:F3}");

            // R7 反向对齐测试：action.main 曲线 +0.65 (=33.0)，但场上最好允许基础主行动仅值 ~12 分，7c 必须向下对齐而非虚高在 33+ 分
            var viewR7 = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(viewR6));
            viewR7.Round = 7;
            var obsR7 = new BotObservation { View = viewR7, SeatPlayerId = 1, Round = 7, MaxRounds = 8, Self = viewR7.Players[0] };
            var weakMainR7 = new BotCandidate
            {
                CandidateId = "m:weak_explore_r7",
                Category = "explore_location",
                CommandKind = GameCommandKind.ExploreLocation,
                EffectSummary = new CandidateEffectSummary { ConsumesMainAction = true, SelfDelta = new AssetDelta { Score = 1 } }
            };
            var strongNonCompR7 = new BotCandidate
            {
                CandidateId = "s:strong_non_composite_r7",
                Category = "ability_action",
                CommandKind = GameCommandKind.UseSpecialAction,
                EffectSummary = new CandidateEffectSummary { ConsumesMainAction = true, SelfDelta = new AssetDelta { Score = 2 } }
            };
            var restrictedWrappedR7 = new BotCandidate
            {
                CandidateId = "s:wrapped_only_explore_r7",
                Category = "ability_action",
                CommandKind = GameCommandKind.UseSpecialAction,
                EffectSummary = new CandidateEffectSummary
                {
                    ConsumesMainAction = true,
                    IncludesWholeActionBudget = true,
                    SelfDelta = new AssetDelta { GoldVoucher = 1, MainActionCount = 1 },
                    AllowedWrappedMainActions = new List<string> { "explore" }
                }
            };
            var decR7 = tacExtreme.SelectDecision(obsR7, new[] { weakMainR7, strongNonCompR7, restrictedWrappedR7 }, scEnt, null, null, new Random(1));
            Assert(decR7.SelectedCandidateId == "s:strong_non_composite_r7",
                $"R7 (action.main=+0.65=33.0) bidirectional 7c must align restricted wrapped main down to weak explore (~12) so 2-VP strong special (~24) wins: sel={decR7.SelectedCandidateId}, score={decR7.Breakdown.FinalScore:F3}");

            // 允许 'special'（如 GrantMainActions 无限制）时，bestAllowedGross 必须纳入非复合特殊行动（24 分）+ 自身增量超越单做该特殊行动
            var unrestrictedGrantR6 = new BotCandidate
            {
                CandidateId = "s:unrestricted_grant_r6",
                Category = "ability_action",
                CommandKind = GameCommandKind.UseSpecialAction,
                EffectSummary = new CandidateEffectSummary
                {
                    ConsumesMainAction = true,
                    IncludesWholeActionBudget = true,
                    SelfDelta = new AssetDelta { Score = 1, MainActionCount = 1 }
                }
            };
            var decUnres = tacExtreme.SelectDecision(obsR6, new[] { weakMainR7, strongNonCompR7, unrestrictedGrantR6 }, scEnt, null, null, new Random(1));
            Assert(decUnres.SelectedCandidateId == "s:unrestricted_grant_r6",
                $"Unrestricted wrapped main action must include non-composite 'special' in bestAllowedGross: sel={decUnres.SelectedCandidateId}");

            // 5) 即时主行动子交互入口（MainActionEntrySelectionInteraction）真实盘面估值：
            //    总资源 >= 4（模拟刚领完核心商业区 4 金券），但买不起任何设施时 build 必须评为不可达（<=-20），
            //    且在红区边 C-03 有未探索红区邻格 G-03 + 充足源石碎时，必须选高价值 explore / move_city，绝不被旧硬编码 build=14 / deploy=12 劫持
            string redBorderCity = "C-03";
            var liveView = session.Session.ProjectFor(GameStateViewer.Player(1));
            liveView.Round = 4;
            liveView.Phase = GamePhase.ActionRound1;
            liveView.CurrentPlayerId = 1;
            var viewP1 = liveView.Players.Single(p => p.PlayerId == 1);
            viewP1.CityLocationId = redBorderCity;
            viewP1.InfluenceSupply = 6;
            // 仅给 3 源石碎 + 1 金券（合计 4 资源 >= 2，旧逻辑必触发 build=14.0，但实际买不起任何金券/多资源设施，却足够免费探索邻近红区格 G-03 或付 2 碎移城！）
            viewP1.Resources = new ResourceSet { GoldVoucher = 1, OriginiumShard = 3, Originium = 0, Iron = 0, PureOriginium = 0 };
            if (liveView.ItemZones?.Items != null)
            {
                // 清空投影实体资源，确保投影 ClientState 与 Resources 严格一致
                liveView.ItemZones.Items.RemoveAll(it => it != null && it.TypeId != null && it.TypeId.IndexOf("resource", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            liveView.Map.ResourceTokens.Clear();
            liveView.Decks.EventDeckGreenCount = 6;
            liveView.Decks.EventDeckYellowCount = 6;
            liveView.Decks.EventDeckRedCount = 6;
            liveView.StateRevision += 10;
            liveView.Interactions.Clear();
            var immReq = new InteractionView
            {
                InteractionId = "int_imm_main_entry",
                Kind = LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction,
                AnsweringPlayerId = 1,
                Status = "open",
                AnswerSchema = "candidate_id",
                MinSelections = 1,
                MaxSelections = 1,
                AllowDecline = true,
                CandidateIds = new List<string> { "deploy", "dispatch", "explore", "move_city", "build" },
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "allowedActionTypes", NormalizedValue.CreateArray(new List<NormalizedValue>
                    {
                        NormalizedValue.CreateString("deploy"),
                        NormalizedValue.CreateString("dispatch"),
                        NormalizedValue.CreateString("explore"),
                        NormalizedValue.CreateString("move_city"),
                        NormalizedValue.CreateString("build")
                    }))
            };
            liveView.Interactions.Add(immReq);
            var adapter = new BotCandidateAdapter(mapQuery, session.ActiveCatalog.ContentDefinitions, session.ActiveCatalog.TextCatalog, session.EffectRegistry);
            var entryObs = BotObservationBuilder.Build(liveView, 1);
            entryObs.PublicDefinitions = session.ActiveCatalog.ContentDefinitions;
            if (entryObs.OpenRequests.Count == 0) entryObs.OpenRequests.Add(immReq);
            var entrySc = new StrategicContext
            {
                SeatPlayerId = 1,
                RouteStance = StrategicRouteStance.RedZone,
                OverflowAction = new OverflowActionPlan { MarginalActionValue = 13.0, LostActionValue = 14.04 }
            };
            var entryPol = (TacticalDecisionService)Program.CreatePolicy("hard", mapQuery);
            var entryVp = entryPol.ResolveProfileForObservation(entryObs, entrySc);
            var entryCands = adapter.EnumerateCandidates(entryObs, strategicContext: entrySc, valueProfileService: entryVp);
            var buildEntryCand = entryCands.Single(c => c.CandidateId == "immediate_main_action:build");
            var deployEntryCand = entryCands.Single(c => c.CandidateId == "immediate_main_action:deploy");
            var entryDec = entryPol.SelectDecision(entryObs, entryCands, entrySc, null, null, new Random(1));
            Assert(buildEntryCand.EffectSummary.MechanismScoreBonus <= -20.0,
                $"Unaffordable build inside MainActionEntrySelectionInteraction must score <= -20 (not hardcoded 14.0), got {buildEntryCand.EffectSummary.MechanismScoreBonus:F2}");
            Assert((entryDec.SelectedCandidateId == "immediate_main_action:move_city" || entryDec.SelectedCandidateId == "immediate_main_action:explore") &&
                   entryDec.Breakdown.FinalScore > deployEntryCand.EffectSummary.MechanismScoreBonus + 1.0,
                $"Immediate main action entry at RedZone border must pick move_city/explore over deploy (no hardcoded deploy=12 hijack): sel={entryDec.SelectedCandidateId}, score={entryDec.Breakdown.FinalScore:F2}, deploy={deployEntryCand.EffectSummary.MechanismScoreBonus:F2}");

            // 6) R2 在 C-02 (dRed=2) 且场上仅剩唯一进红区咽喉格 C-03 (dRed=1) 未被探索时：
            //    MainActionEntrySelectionInteraction 中 explore 必须计入红区咽喉路径亏动惩罚，得分严格低于合法 move_city
            var chokeView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(liveView));
            chokeView.Round = 2;
            chokeView.StateRevision += 10;
            var chokeP1 = chokeView.Players.Single(p => p.PlayerId == 1);
            chokeP1.CityLocationId = "C-02";
            chokeP1.InfluenceSupply = 6;
            chokeP1.Resources = new ResourceSet { GoldVoucher = 0, OriginiumShard = 3 };
            if (chokeView.Players.Count >= 2)
                chokeView.Players[1].CityLocationId = "A-01";
            chokeView.Map.ResourceTokens.Clear();
            foreach (var loc in mapQuery.Map.Locations)
            {
                if (loc == null || string.Equals(loc.LocationId, "C-03", StringComparison.Ordinal))
                    continue;
                chokeView.Map.ResourceTokens.Add(new ResourceTokenView
                {
                    LocationId = loc.LocationId,
                    ResourceType = ResourceType.Originium,
                    Amount = 2
                });
            }
            var chokeObs = BotObservationBuilder.Build(chokeView, 1);
            chokeObs.PublicDefinitions = session.ActiveCatalog.ContentDefinitions;
            if (chokeObs.OpenRequests.Count == 0) chokeObs.OpenRequests.Add(immReq);
            var chokeSc = new StrategicContext
            {
                SeatPlayerId = 1,
                RouteStance = StrategicRouteStance.RedZone,
                OverflowAction = new OverflowActionPlan { MarginalActionValue = 16.0, LostActionValue = 17.28 }
            };
            // 故意传入未叠加路线姿态的基础 ValueProfileService，同时验证自动补齐 RedZoneOverlay 后路径亏动必生效
            var chokeCands = adapter.EnumerateCandidates(chokeObs, strategicContext: chokeSc, valueProfileService: new ValueProfileService());
            var chokeExpCand = chokeCands.Single(c => c.CandidateId == "immediate_main_action:explore");
            var chokeMoveCand = chokeCands.Single(c => c.CandidateId == "immediate_main_action:move_city");
            Assert(chokeMoveCand.EffectSummary.MechanismScoreBonus > chokeExpCand.EffectSummary.MechanismScoreBonus + 1.0,
                $"R2 at C-02 with only RedZone choke C-03 unrevealed must penalize explore below move_city: move={chokeMoveCand.EffectSummary.MechanismScoreBonus:F2}, explore={chokeExpCand.EffectSummary.MechanismScoreBonus:F2}");

            // 7) DIY MainActionDeploy / MainActionDispatch 边界：
            //    外层不耗主行动时不落入 action.main 曲线；外层耗 1 动时正确占用外层槽，使同效果后续 Build 正常获得 ExtraActionCount=1
            var diyDeploySpec = new EffectSpec
            {
                EffectTypeId = LuaDomainEffectTypeIds.MainActionDeploy,
                NormalizedArguments = ItemTransferEffectExecutor.Object("player", NormalizedValue.CreateInteger(1))
            };
            var diyFreeDeploySum = analyzer.AnalyzeSpecs(new List<EffectSpec> { diyDeploySpec }, viewR6, 1, 6, vpR6,
                overflowActionValue: 13.0, outerConsumesMainAction: false);
            Assert(diyFreeDeploySum.ExtraActionCount == 0 &&
                   diyFreeDeploySum.SelfDelta.MainActionCount == 0 &&
                   !diyFreeDeploySum.IncludesWholeActionBudget &&
                   diyFreeDeploySum.SelfDelta.PlaceInfluenceCount == 1,
                $"Free MainActionDeploy must map to PlaceInfluenceCount=1 (not action.main curve or ExtraActionCount), got place={diyFreeDeploySum.SelfDelta.PlaceInfluenceCount}, main={diyFreeDeploySum.SelfDelta.MainActionCount}, extra={diyFreeDeploySum.ExtraActionCount}");

            var diyBuildAfterDeploy = new List<EffectSpec>
            {
                diyDeploySpec,
                new EffectSpec
                {
                    EffectTypeId = FacilityEntryEffectTypeIds.Build,
                    NormalizedArguments = ItemTransferEffectExecutor.Object(
                        "player", NormalizedValue.CreateInteger(1),
                        "paymentMode", NormalizedValue.CreateString("free"),
                        "consumeMainAction", NormalizedValue.CreateBoolean(false))
                }
            };
            var diyComboSum = analyzer.AnalyzeSpecs(diyBuildAfterDeploy, viewR6, 1, 6, vpR6,
                ignoreCurrentAffordability: true, overflowActionValue: 13.0, outerConsumesMainAction: true);
            Assert(diyComboSum.ExtraActionCount == 1 && diyComboSum.SelfDelta.PlaceInfluenceCount == 1 && diyComboSum.SelfDelta.BuildFacilityCount == 1,
                $"Outer 1-main-action (MainActionDeploy + Build) must consume outer slot on Deploy so subsequent Build gets ExtraActionCount=1, got extra={diyComboSum.ExtraActionCount}");
        }

        private static void TestRegZeroMainActionWaiverAndRhineLabDepartmentValuation()
        {
            HeadlessMatchSession session = null;
            for (int trySeed = 20261221; trySeed < 20261260; trySeed++)
            {
                var candidateSession = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
                {
                    ContentRoot = Path.GetFullPath("Assets/StreamingAssets/Content/core"),
                    RuleModeId = "standard",
                    EnabledExpansionIds = new List<string> { "core", "enterprise" },
                    PlayerCount = 4,
                    GameId = "reg15-rhine-and-zero-action-" + trySeed,
                    ExplicitSeed = trySeed
                });
                var coordTry = new BotSeatCoordinator(
                    candidateSession.MapQuery,
                    candidateSession.ActiveCatalog.ContentDefinitions,
                    candidateSession.ActiveCatalog.TextCatalog,
                    candidateSession.EffectRegistry);
                for (int pid = 1; pid <= 4; pid++)
                {
                    coordTry.RegisterBotSeat(pid, Program.CreatePolicy("hard", candidateSession.MapQuery), trySeed * 31 + pid, candidateSession.Session.State.GameId);
                }

                int safety = 0;
                while (safety++ < 220)
                {
                    var st = candidateSession.Session.State;
                    if ((st.Phase == GamePhase.ActionRound1 || st.Phase == GamePhase.ActionRound2) &&
                        string.IsNullOrEmpty(st.EffectRuntime?.ActiveSettlementWindowId) &&
                        !st.HasOpenActionableInteraction())
                    {
                        break;
                    }
                    bool stepped = false;
                    for (int pid = 1; pid <= 4; pid++)
                    {
                        if (coordTry.TryStepSingleSeat(candidateSession.Session, pid, out _, out _))
                        {
                            stepped = true;
                            break;
                        }
                    }
                    if (!stepped) break;
                }

                var checkView = candidateSession.Session.ProjectFor(GameStateViewer.Player(1));
                bool hasPublicRhine = Enumerable.Range(1, 4).Any(pid =>
                    EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(
                        candidateSession.Session.ProjectFor(GameStateViewer.Player(pid)), pid)
                    .Any(e => e.DefId == "enterprise.rhine_lab"));
                if (hasPublicRhine &&
                    (candidateSession.Session.State.Phase == GamePhase.ActionRound1 ||
                     candidateSession.Session.State.Phase == GamePhase.ActionRound2))
                {
                    session = candidateSession;
                    break;
                }
            }
            Assert(session != null, "REG15 failed to find a 4P enterprise match seed with public enterprise.rhine_lab");

            var liveState = session.Session.State;
            int activePid = liveState.CurrentPlayerId;
            Assert(activePid >= 1 && activePid <= 4, $"Expected active player in [1..4], got {activePid}");

            // 1) 正常有合法主要行动时，未执行主要行动前提交 EndAction 必须照常被拒绝
            var prematureEnd = session.Session.Submit(new GameCommand { PlayerId = activePid, Kind = GameCommandKind.EndAction });
            Assert(!prematureEnd.Succeeded && prematureEnd.Validation?.ErrorCode == CommandErrorCode.InvalidTarget,
                $"EndAction before main action when legal main actions exist must be rejected, got Succeeded={prematureEnd.Succeeded}, Code={prematureEnd.Validation?.ErrorCode}");

            // 2) 莱茵生命企业特效与科室估值回归（基于真实对局投影验证）
            int rhineHolderPid = Enumerable.Range(1, 4).First(pid =>
                EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(
                    session.Session.ProjectFor(GameStateViewer.Player(pid)), pid)
                .Any(e => e.DefId == "enterprise.rhine_lab"));
            var viewForRhine = session.Session.ProjectFor(GameStateViewer.Player(rhineHolderPid));
            var rhineSeat = EnterpriseAndFacilityValuationService.GetPlayerEnterpriseStates(viewForRhine, rhineHolderPid)
                .First(e => e.DefId == "enterprise.rhine_lab");
            string rhineItemId = rhineSeat.ItemId;

            var profile = ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: true);
            var vp = new ValueProfileService(profile);
            var analyzer = new EffectSpecValuationAnalyzer(session.MapQuery);
            var adapter = new BotCandidateAdapter(
                session.MapQuery,
                session.ActiveCatalog.ContentDefinitions,
                session.ActiveCatalog.TextCatalog,
                session.EffectRegistry);

            // 2a) 结构科 5 级（ChangeEnterpriseLevel levelDelta=-1, resolveArrivalReward=true）在有 3 源石碎时必须正确结算 4 级到达奖励（3 碎换 1 至纯），不得归零
            viewForRhine.Round = 6;
            var selfView = viewForRhine.Players.Single(p => p.PlayerId == rhineHolderPid);
            selfView.Resources = new ResourceSet { GoldVoucher = 4, Originium = 4, OriginiumShard = 4, Iron = 2, PureOriginium = 1 };
            if (viewForRhine.ItemZones?.Items != null)
            {
                viewForRhine.ItemZones.Items.RemoveAll(it => it != null && it.TypeId != null && it.TypeId.IndexOf("resource", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            var previewForRhine = GameStateViewProjector.ToClientState(viewForRhine);
            if (previewForRhine.EffectRuntime == null) previewForRhine.EffectRuntime = new EffectRuntimeState();

            Assert(session.EffectRegistry.TryPreviewEnterpriseAbilitySpecs(
                       previewForRhine, rhineHolderPid, rhineItemId, "enterprise.department.structural.level_5.reward", out var structL5Specs) &&
                   structL5Specs != null && structL5Specs.Count > 0,
                "Failed to preview structural.level_5.reward specs");
            var structL5Sum = analyzer.AnalyzeSpecs(
                structL5Specs, viewForRhine, rhineHolderPid, 6, vp,
                sourceCategory: "enterprise.department",
                sourceDefinitionId: "enterprise.department.structural.level_5.reward",
                effectRegistry: session.EffectRegistry,
                previewState: previewForRhine,
                ignoreCurrentAffordability: false,
                preserveDirectConditionNetValue: false,
                overflowActionValue: 12.0);
            double structL5Val = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(structL5Sum, vp, viewForRhine, rhineHolderPid, 6, 12.0);
            Assert(structL5Sum.SelfDelta.PureOriginium == 1 && structL5Sum.SelfDelta.OriginiumShard == -3 && structL5Val > 2.5,
                $"Structural L5 (-1 level + resolve L4 arrival) must resolve 3 Shard -> +1 Pure (val>2.5), got Pure={structL5Sum.SelfDelta.PureOriginium}, Shard={structL5Sum.SelfDelta.OriginiumShard}, val={structL5Val:F2}");

            // 定位真实盘面上的莱茵合作标记与 3 张科室板
            string localCoopId = "cooperation_" + rhineHolderPid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var coopZone = viewForRhine.ItemZones.Zones.First(z =>
                z?.Zone != null && z.Zone.ParentId == rhineItemId && z.Zone.LocalZoneId == localCoopId);
            var rhineMarker = viewForRhine.ItemZones.Items.First(i => i != null && i.ZoneId == coopZone.Zone.ZoneId);
            var deptSlotZone = viewForRhine.ItemZones.Zones.First(z =>
                z?.Zone != null && z.Zone.ParentId == rhineItemId && z.Zone.LocalZoneId == "active_department");
            var deptPoolZone = viewForRhine.ItemZones.Zones.First(z =>
                z?.Zone != null && z.Zone.LocalZoneId == "departments");
            var deptDefItem = viewForRhine.ItemZones.Items.First(i => i != null && i.DefinitionId == "enterprise.department.defense");
            var deptEngItem = viewForRhine.ItemZones.Items.First(i => i != null && i.DefinitionId == "enterprise.department.engineering");
            var deptStrItem = viewForRhine.ItemZones.Items.First(i => i != null && i.DefinitionId == "enterprise.department.structural");

            var swSpec = new EffectSpec
            {
                EffectTypeId = LuaDomainEffectTypeIds.SwitchDepartment,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "apiVersion", NormalizedValue.CreateInteger(1),
                    "player", NormalizedValue.CreateString(rhineHolderPid.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    "enterpriseItemId", NormalizedValue.CreateString(rhineItemId))
            };

            // 2b) L1（轮次 R7）：1 级切换无即时奖励，不得虚报 3.7~6.0 固定正分误导空转
            rhineMarker.SlotId = "level_1";
            deptDefItem.ZoneId = deptSlotZone.Zone.ZoneId;
            deptEngItem.ZoneId = deptPoolZone.Zone.ZoneId;
            deptStrItem.ZoneId = deptPoolZone.Zone.ZoneId;
            viewForRhine.Round = 7;
            viewForRhine.StateRevision += 1;
            var previewL1 = GameStateViewProjector.ToClientState(viewForRhine);
            if (previewL1.EffectRuntime == null) previewL1.EffectRuntime = new EffectRuntimeState();
            var swL1Sum = analyzer.AnalyzeSpecs(new List<EffectSpec> { swSpec }, viewForRhine, rhineHolderPid, 7, vp,
                effectRegistry: session.EffectRegistry, previewState: previewL1, ignoreCurrentAffordability: false, overflowActionValue: 12.0);
            double swL1Val = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(swL1Sum, vp, viewForRhine, rhineHolderPid, 7, 12.0);
            Assert(swL1Val <= 0.05, $"Rhine Lab L1 SwitchDepartment at R7 must give ~0 immediate value (no arrival reward at L1), got {swL1Val:F2}");

            // 2c) L4 真实可付性穿透校验：
            //     仅 2 金 + 4 源石 + 1 碎时，扣完工程科 4 级前置 3 源石后买不起任何供应区设施（且不足结构科 3 碎），必须拒绝空亏 3 源石（val ~ 0）；
            //     当补足 18 金 + 4 源石（足以在付 3 源石后买下供应区高分设施，而 1 碎仍付不起结构科 4 级）时，必须精准激活工程科 4 级额外建设（val > 8, BuildFacilityCount == 1）
            rhineMarker.SlotId = "level_4";
            viewForRhine.Round = 6;
            viewForRhine.StateRevision += 1;
            selfView.Resources = new ResourceSet { GoldVoucher = 2, Originium = 4, OriginiumShard = 1, Iron = 0, PureOriginium = 0 };
            var previewL4Broke = GameStateViewProjector.ToClientState(viewForRhine);
            if (previewL4Broke.EffectRuntime == null) previewL4Broke.EffectRuntime = new EffectRuntimeState();
            var swL4BrokeSum = analyzer.AnalyzeSpecs(new List<EffectSpec> { swSpec }, viewForRhine, rhineHolderPid, 6, vp,
                effectRegistry: session.EffectRegistry, previewState: previewL4Broke, ignoreCurrentAffordability: false, overflowActionValue: 12.0);
            double swL4BrokeVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(swL4BrokeSum, vp, viewForRhine, rhineHolderPid, 6, 12.0);
            Assert(swL4BrokeVal <= 0.5 && swL4BrokeSum.SelfDelta.BuildFacilityCount == 0,
                $"Rhine Lab L4 SwitchDepartment when unable to afford any facility after paying 3 Ori must NOT bait empty switch, got val={swL4BrokeVal:F2}");

            viewForRhine.StateRevision += 1;
            selfView.Resources = new ResourceSet { GoldVoucher = 18, Originium = 4, OriginiumShard = 1, Iron = 0, PureOriginium = 0 };
            var previewL4 = GameStateViewProjector.ToClientState(viewForRhine);
            if (previewL4.EffectRuntime == null) previewL4.EffectRuntime = new EffectRuntimeState();
            var swL4Sum = analyzer.AnalyzeSpecs(new List<EffectSpec> { swSpec }, viewForRhine, rhineHolderPid, 6, vp,
                effectRegistry: session.EffectRegistry, previewState: previewL4, ignoreCurrentAffordability: false, overflowActionValue: 12.0);
            double swL4Val = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(swL4Sum, vp, viewForRhine, rhineHolderPid, 6, 12.0);
            Assert(swL4Val > 8.0 && swL4Sum.SelfDelta.BuildFacilityCount == 1 && swL4Sum.SelfDelta.Originium <= -3,
                $"Rhine Lab L4 SwitchDepartment with 18 Gold + 4 Originium must resolve Engineering L4 bonus build (val>8, build=1, ori<=-3), got val={swL4Val:F2}, build={swL4Sum.SelfDelta.BuildFacilityCount}, ori={swL4Sum.SelfDelta.Originium}");

            // 2d) L5（enterprise.department 实战选科室交互：仅有 2 金券 + 1 至纯源石时，防卫科 5 级 25 金不可付，必须精准选工程科 5 级 1 至纯免费建 <=23 金大房）
            rhineMarker.SlotId = "level_5";
            deptDefItem.ZoneId = deptPoolZone.Zone.ZoneId;
            deptEngItem.ZoneId = deptPoolZone.Zone.ZoneId;
            deptStrItem.ZoneId = deptSlotZone.Zone.ZoneId;
            viewForRhine.Round = 7;
            viewForRhine.StateRevision += 1;
            selfView.Resources = new ResourceSet { GoldVoucher = 2, Originium = 0, OriginiumShard = 0, Iron = 0, PureOriginium = 1 };
            viewForRhine.Interactions.Clear();
            var deptReq = new InteractionView
            {
                InteractionId = "reg15_dept_switch_l5",
                Kind = "enterprise.department",
                AnsweringPlayerId = rhineHolderPid,
                Status = "open",
                AnswerSchema = "candidate_id",
                MinSelections = 1,
                MaxSelections = 1,
                AllowDecline = false,
                StateRevision = viewForRhine.StateRevision,
                CandidateIds = new List<string> { deptDefItem.ItemId, deptEngItem.ItemId }
            };
            viewForRhine.Interactions.Add(deptReq);
            var deptObs = BotObservationBuilder.Build(viewForRhine, rhineHolderPid);
            deptObs.PublicDefinitions = session.ActiveCatalog.ContentDefinitions;
            if (deptObs.OpenRequests.Count == 0) deptObs.OpenRequests.Add(deptReq);
            var deptCands = adapter.EnumerateCandidates(deptObs, valueProfileService: vp);
            var defCand = deptCands.Single(c => c.OptionIds.Contains(deptDefItem.ItemId));
            var engCand = deptCands.Single(c => c.OptionIds.Contains(deptEngItem.ItemId));
            Assert(engCand.EffectSummary.MechanismScoreBonus > defCand.EffectSummary.MechanismScoreBonus + 5.0,
                $"At L5 with 2 Gold & 1 Pure, enterprise.department must strongly prefer affordable Engineering L5 over unaffordable Defense L5: eng={engCand.EffectSummary.MechanismScoreBonus:F2}, def={defCand.EffectSummary.MechanismScoreBonus:F2}");

            // 3) 极端零可执行主要行动盘面边界回归（对应 Gen061 Seed 78613407 R8 ActionRound2）：
            //    通过实体区域（ItemZones）封死当前玩家全部 6 类主要行动，验证 EndAction 合法放弃不可执行预算推进而非死锁
            var boxedPlayer = liveState.FindPlayer(activePid);
            boxedPlayer.HasMovedCityThisRound = true;
            boxedPlayer.Resources = new ResourceSet { GoldVoucher = 0, Originium = 0, OriginiumShard = 0, Iron = 0, PureOriginium = 0 };
            if (liveState.ItemZones?.Items != null)
            {
                string retiredZoneId = liveState.ItemZones.Zones
                    .First(z => z != null && !string.IsNullOrEmpty(z.ZoneId) &&
                                (z.LocalZoneId == "public_retired" ||
                                 z.LocalZoneId == "secret_retired" ||
                                 z.ZoneId.IndexOf("retired", StringComparison.OrdinalIgnoreCase) >= 0))
                    .ZoneId;

                // 将当前玩家供应区标记、已宣告样式标记、手牌/盖牌及资源实体退回真实游戏盒区域，确保无部署供应与无特殊行动
                var activeOwnedZones = new HashSet<string>(
                    liveState.ItemZones.Zones
                        .Where(z => z != null && z.OwnerPlayerId == activePid &&
                                    z.LocalZoneId != "city_board" &&
                                    !z.LocalZoneId.StartsWith("cooperation_", StringComparison.Ordinal))
                        .Select(z => z.ZoneId),
                    StringComparer.Ordinal);
                foreach (var it in liveState.ItemZones.Items)
                {
                    if (it == null || it.TypeId == "core.mobile_city") continue;
                    if (activeOwnedZones.Contains(it.ZoneId))
                    {
                        it.ZoneId = retiredZoneId;
                        it.SlotId = string.Empty;
                    }
                }

                // 将当前玩家在地图上的影响力标记也收回真实游戏盒区域（0 供应 + 0 场上己方标记 => 部署与调度均无合法目标），并清空绿/黄/红事件牌堆（无未探索事件牌可探）
                var mapInfZoneIds = new HashSet<string>(
                    liveState.ItemZones.Zones.Where(z => z != null && z.TemplateId == "core.zone.influence_slots").Select(z => z.ZoneId),
                    StringComparer.Ordinal);
                var eventDeckZoneIds = new HashSet<string>(
                    liveState.ItemZones.Zones.Where(z => z != null && z.LocalZoneId != null && z.LocalZoneId.StartsWith("event_deck_", StringComparison.Ordinal)).Select(z => z.ZoneId),
                    StringComparer.Ordinal);
                foreach (var it in liveState.ItemZones.Items)
                {
                    if (it == null) continue;
                    if (mapInfZoneIds.Contains(it.ZoneId) && it.OwnerSubject?.PlayerId == activePid)
                    {
                        it.ZoneId = retiredZoneId;
                        it.SlotId = string.Empty;
                    }
                    else if (eventDeckZoneIds.Contains(it.ZoneId))
                    {
                        it.ZoneId = retiredZoneId;
                        it.SlotId = string.Empty;
                    }
                }
            }

            var boxedEnd = session.Session.Submit(new GameCommand { PlayerId = activePid, Kind = GameCommandKind.EndAction });
            Assert(boxedEnd.Succeeded,
                $"When all 6 main action types have 0 executable targets on live board, EndAction must forfeit budget and advance instead of deadlocking: {boxedEnd.Validation?.ErrorCode}:{boxedEnd.Validation?.Reason}");
        }

        private static void TestRegLargeStyleProtectionAndEndgameGoldCap()
        {
            HeadlessMatchSession session = null;
            for (int seed = 9201; seed < 9320; seed++)
            {
                var cand = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
                {
                    ContentRoot = Path.GetFullPath("Assets/StreamingAssets/Content/core"),
                    RuleModeId = "standard",
                    EnabledExpansionIds = new List<string> { "core", "enterprise" },
                    PlayerCount = 4,
                    GameId = "reg16-style-and-gold-" + seed,
                    ExplicitSeed = seed
                });
                bool hasMama = cand.Session.State.ItemZones?.Items != null &&
                               cand.Session.State.ItemZones.Items.Any(it => it != null && it.DefinitionId == "enterprise.mama_johns");
                bool hasFussen = cand.Session.State.ItemZones?.Items != null &&
                                 cand.Session.State.ItemZones.Items.Any(it => it != null && it.DefinitionId == "enterprise.fussen_bank");
                if (hasMama && hasFussen)
                {
                    session = cand;
                    break;
                }
            }
            Assert(session != null, "Expected to find a seed with enterprise.mama_johns and enterprise.fussen_bank");

            var defs = session.ActiveCatalog.ContentDefinitions;
            var vp = new ValueProfileService(ValueProfileFactory.ComposeEffectiveProfile(
                ValueProfileFactory.CreateDefault(), "enterprise", string.Empty, useRouteOverlay: false));
            var inspector = new ContentCapabilityInspector(defs, session.EffectRegistry, new EffectSpecValuationAnalyzer(session.MapQuery));

            // 1) 金券换分出口结构化元数据校验：约翰老妈 L4 起解锁 25 金换 3 分；纯产金企业富森银行不得误判为耗金出口
            var mamaItem = session.Session.State.ItemZones.Items.First(it => it != null && it.DefinitionId == "enterprise.mama_johns");
            var fussenItem = session.Session.State.ItemZones.Items.First(it => it != null && it.DefinitionId == "enterprise.fussen_bank");
            var initView = session.Session.ProjectFor(GameStateViewer.Player(1));
            var mamaFeat = inspector.InspectEnterprise(session.Session.State, initView, 1, 2, mamaItem.ItemId, "enterprise.mama_johns", 1, vp, 10.0, 10.0);
            var fussenFeat = inspector.InspectEnterprise(session.Session.State, initView, 1, 2, fussenItem.ItemId, "enterprise.fussen_bank", 1, vp, 10.0, 10.0);
            Assert(mamaFeat.HasGoldToScoreOutlet && mamaFeat.MinGoldOutletLevel == 4 && mamaFeat.MaxSingleGoldOutletCost == 25,
                $"Mama John's must detect MinGoldOutletLevel=4 and MaxSingleGoldOutletCost=25, got has={mamaFeat.HasGoldToScoreOutlet}, minLv={mamaFeat.MinGoldOutletLevel}, maxGold={mamaFeat.MaxSingleGoldOutletCost}");
            Assert(!fussenFeat.HasGoldToScoreOutlet,
                "Pure Gold-producing Fussen Bank must not be misclassified as HasGoldToScoreOutlet");

            // 2) 6 格 II 级大板（源石工业中枢，补主要行动）中轴槽位 [4,7] 防 2 格小板早熟吞噬 + R6 错过窗口自动放行
            var eval = new OneStepCityStyleEvaluator(defs);
            string facBlue = defs.Facilities.First(f => string.Equals(f.Color, "blue", StringComparison.OrdinalIgnoreCase)).FacilityId;
            string facYellow = defs.Facilities.First(f => string.Equals(f.Color, "yellow", StringComparison.OrdinalIgnoreCase)).FacilityId;
            var styleView = session.Session.ProjectFor(GameStateViewer.Player(1));
            styleView.Round = 2;
            styleView.MaxRounds = 8;
            styleView.Phase = GamePhase.ActionRound1;
            styleView.Interactions.Clear();
            styleView.Decks.PublicCityStyleSupplyIds = new List<string>
            {
                "city_style_source_stone_industrial_hub",
                "city_style_material_relay_station"
            };
            styleView.Map.Facilities.RemoveAll(f => f.PlayerId == 1);
            // 槽位 4(蓝) + 槽位 7(黄) 既凑齐 2 格物资中继站，又正好是源石工业中枢在 4x3 面板下唯一的 [1,1]/[2,1] 中轴核心格
            styleView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 4, ContentInstanceId = "reg16-f4" });
            styleView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = 1, FacilityCardId = facYellow, CityBoardSlotIndex = 7, ContentInstanceId = "reg16-f7" });

            double scoreUnit = vp.GetBaseUnitPrice(AssetValueKind.Score);
            double slotFriction = TacticalDecisionService.ComputeStyleExclusivitySlotFrictionCost(vp, vp.Profile.FormulaTuning);
            var engineMap = new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["city_style_source_stone_industrial_hub"] = 10.0
            };

            // R2（剩余建设充足且 missing=4 <= maxFeasible=6）：吃掉 [4,7] 会令 6 格源石工业中枢几何锁死，机会损失必须压过 2VP 小板直分
            var r2Excl = eval.EvaluateMutuallyExclusiveStyleChoices(
                styleView, 1, styleView.Decks.PublicCityStyleSupplyIds, scoreUnit,
                remainingBuildOpportunities: 8, estimatedSingleBuildNetCost: slotFriction,
                contentDefs: defs, allowOverlay: false, explicitMatchedSlotsByStyleId: null,
                firstUnlockEngineBonusesByStyleId: engineMap,
                maxFeasibleLargeStyleMissing: TacticalDecisionService.GetMaxFeasibleLargeStyleMissingForRound(2));
            var r2Relay = r2Excl.Single(x => x.StyleId == "city_style_material_relay_station");
            Assert(r2Relay.ImmediateReady &&
                   r2Relay.ForegoneAlternativeStyleId == "city_style_source_stone_industrial_hub" &&
                   r2Relay.ForegoneAlternativeValue > r2Relay.DirectScoreValue + 2.0,
                $"At R2, consuming spine [4,7] for 2-VP relay must incur foregone loss exceeding its 2-VP direct score: direct={r2Relay.DirectScoreValue:F2}, loss={r2Relay.ForegoneAlternativeValue:F2}");

            // R6（missing=4 > maxFeasible=2，大板窗口已过）：源石工业中枢止损归零，物资中继站机会损失归 0 立即变现
            var r6Excl = eval.EvaluateMutuallyExclusiveStyleChoices(
                styleView, 1, styleView.Decks.PublicCityStyleSupplyIds, scoreUnit,
                remainingBuildOpportunities: 5, estimatedSingleBuildNetCost: slotFriction,
                contentDefs: defs, allowOverlay: false, explicitMatchedSlotsByStyleId: null,
                firstUnlockEngineBonusesByStyleId: engineMap,
                maxFeasibleLargeStyleMissing: TacticalDecisionService.GetMaxFeasibleLargeStyleMissingForRound(6));
            var r6Relay = r6Excl.Single(x => x.StyleId == "city_style_material_relay_station");
            Assert(r6Relay.ImmediateReady && Math.Abs(r6Relay.ForegoneAlternativeValue) < 1e-6,
                $"At R6 when 6-cell style still misses 4 cells (> maxFeasible=2), stop-loss must release 2-cell relay with 0 foregone loss, got {r6Relay.ForegoneAlternativeValue:F2}");

            // 3) 末轮（R8）角色牌已打出后，25+ 幽灵金券托底必须撤除，释放余金用于建房
            var r8View = session.Session.ProjectFor(GameStateViewer.Player(1));
            r8View.Round = 8;
            r8View.MaxRounds = 8;
            r8View.Phase = GamePhase.ActionRound2;
            var r8Self = r8View.Players.Single(p => p.PlayerId == 1);
            r8Self.UsedCharacterThisRound = true;
            r8Self.HasCoveredCharacterCard = false;
            r8Self.ActedMainActionThisTurn = false;
            r8Self.RemainingMainActionsThisTurn = 1;
            r8Self.Resources = new ResourceSet { GoldVoucher = 20, Originium = 2, OriginiumShard = 2, Iron = 2 };
            var r8Obs = BotObservationBuilder.Build(r8View, 1);
            var fakeOldConsCtx = new StrategicContext
            {
                SeatPlayerId = 1,
                Consumption = new ConsumptionExpectation
                {
                    HasGoldToScoreOutlet = true,
                    GoldReserveTarget = 28,
                    ReachableCardFinisherGoldTarget = 0
                },
                DynamicBoardEngines = new DynamicBoardEnginePlan()
            };
            var snapAfterChar = DynamicMarginalPricingService.BuildSnapshotFromBoardPlan(vp, r8Obs, fakeOldConsCtx, fakeOldConsCtx.DynamicBoardEngines, session.MapQuery);
            double gold18Val = Math.Abs(snapAfterChar.EvaluateResourceDelta(AssetValueKind.GoldVoucher, -6, vp, 8)) / 6.0;
            double finisherFloor = Math.Max(0.85, vp.GetBaseUnitPrice(AssetValueKind.GoldVoucher) * (vp.Profile.FormulaTuning?.GoldFinisherReserveFloorRatio ?? 0.90));
            Assert(gold18Val < finisherFloor - 0.25,
                $"At R8 AR2 after covered character card is already spent, unbacked 28-Gold reserve must be released (avg unit={gold18Val:F3} < floor={finisherFloor:F3})");
        }

        private static void TestRegThreeEnterpriseHardStylePresetsAndSaveRoundtrip()
        {
            var session = CreateStandardSession(20261230);

            // 1) 三套困难模型预设编译、版本隔离、关系倍率正交不变式（严格保持 1.0x 训练关系权重与动态路线）
            var bBal = BotDifficultyCatalog.CreateHardPresetBundle(BotHardModelPresetId.Balanced);
            var bAgg = BotDifficultyCatalog.CreateHardPresetBundle(BotHardModelPresetId.Aggressive);
            var bFarm = BotDifficultyCatalog.CreateHardPresetBundle(BotHardModelPresetId.Farming);

            Assert(bBal.ValueProfile.ProfileVersion == ValueProfileFactory.EnterpriseBalancedVersion,
                $"Balanced preset version mismatch: {bBal.ValueProfile.ProfileVersion}");
            Assert(bAgg.ValueProfile.ProfileVersion == ValueProfileFactory.EnterpriseAggressiveVersion,
                $"Aggressive preset version mismatch: {bAgg.ValueProfile.ProfileVersion}");
            Assert(bFarm.ValueProfile.ProfileVersion == ValueProfileFactory.EnterpriseFarmingVersion,
                $"Farming preset version mismatch: {bFarm.ValueProfile.ProfileVersion}");

            foreach (var b in new[] { bBal, bAgg, bFarm })
            {
                Assert(b.ScoringOptions.EnableDynamicRouteStance &&
                       b.ScoringOptions.FixedRouteStance == StrategicRouteStance.Undecided &&
                       b.ScoringOptions.EnableRelationBonus &&
                       Math.Abs((b.ScoringOptions.RelationStyleScale ?? 1.0) - 1.0) < 1e-9 &&
                       Math.Abs(b.ScoringOptions.RelationLambda - 5.0) < 1e-9 &&
                       Math.Abs(b.ScoringOptions.Temperature) < 1e-9,
                    $"Hard preset {b.ValueProfile.ProfileVersion} must preserve 1.0x trained relation scale & auto route stance");

                var composedEnt = ValueProfileFactory.ComposeEffectiveProfile(b.ValueProfile, "enterprise", string.Empty, useRouteOverlay: true, useCampOverlay: false);
                double effLambda = BotConfigResolver.ResolveEffectiveRelationLambda(composedEnt, b.ScoringOptions);
                Assert(Math.Abs(effLambda - composedEnt.FormulaTuning.RelationLambda) < 1e-9,
                    $"Effective RelationLambda must equal trained FormulaTuning.RelationLambda ({composedEnt.FormulaTuning.RelationLambda}), got {effLambda}");
            }

            var defaultHardBundle = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto);
            string fpDefHardEnt = BotConfigResolver.ComputeConfigFingerprint(defaultHardBundle.ValueProfile, bBal.ScoringOptions, "enterprise", "v1");
            string fpBalEnt = BotConfigResolver.ComputeConfigFingerprint(bBal.ValueProfile, bBal.ScoringOptions, "enterprise", "v1");
            string fpAggEnt = BotConfigResolver.ComputeConfigFingerprint(bAgg.ValueProfile, bAgg.ScoringOptions, "enterprise", "v1");
            string fpFarmEnt = BotConfigResolver.ComputeConfigFingerprint(bFarm.ValueProfile, bFarm.ScoringOptions, "enterprise", "v1");
            Assert(fpDefHardEnt == fpBalEnt && defaultHardBundle.ValueProfile.ProfileVersion == ValueProfileFactory.EnterpriseBalancedVersion,
                "Default Hard bundle must use Balanced (1229 A_ema) enterprise preset");
            Assert(fpBalEnt != fpAggEnt && fpBalEnt != fpFarmEnt && fpAggEnt != fpFarmEnt,
                "All three Hard enterprise presets must produce distinct fingerprints");

            // 若本地存在三份源训练候选 JSON，逐字段做 769 维无损对齐校验（误差 <= 1e-4）
            static void AssertEnterpriseEnvMatchesJsonIfPresent(ValueProfile embedded, string relJsonPath)
            {
                string fullPath = Path.GetFullPath(relJsonPath);
                if (!File.Exists(fullPath)) return;
                var jsonBundle = BotConfigResolver.LoadBundleFromJson(File.ReadAllText(fullPath));
                var embEnv = embedded.EnvironmentProfiles["enterprise"];
                var srcEnv = jsonBundle.ValueProfile.EnvironmentProfiles["enterprise"];
                const double tol = 1.5e-4;

                Assert(Math.Abs(embEnv.Ar1CharacterHoldThresholdScale - srcEnv.Ar1CharacterHoldThresholdScale) <= tol,
                    $"{relJsonPath}: Ar1CharacterHoldThresholdScale mismatch ({embEnv.Ar1CharacterHoldThresholdScale} vs {srcEnv.Ar1CharacterHoldThresholdScale})");

                foreach (AssetValueKind kind in Enum.GetValues(typeof(AssetValueKind)))
                {
                    for (int r = 0; r < 8; r++)
                    {
                        double a = embEnv.RoundConversionCurves[kind][r];
                        double e = srcEnv.RoundConversionCurves[kind][r];
                        Assert(Math.Abs(a - e) <= tol, $"{relJsonPath}: RoundConversionCurves[{kind}][{r}] mismatch ({a} vs {e})");
                    }
                }
                foreach (var kv in srcEnv.EffectRoundCurves)
                {
                    for (int r = 0; r < 8; r++)
                    {
                        double a = embEnv.EffectRoundCurves[kv.Key][r];
                        double e = kv.Value[r];
                        Assert(Math.Abs(a - e) <= tol, $"{relJsonPath}: EffectRoundCurves[{kv.Key}][{r}] mismatch ({a} vs {e})");
                    }
                }

                static void AssertNumericFieldsEqual(object actual, object expected, string prefix)
                {
                    var fields = expected.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                    foreach (var f in fields)
                    {
                        if (f.FieldType == typeof(double))
                        {
                            double a = (double)f.GetValue(actual);
                            double e = (double)f.GetValue(expected);
                            Assert(Math.Abs(a - e) <= tol, $"{prefix}.{f.Name} mismatch ({a} vs {e})");
                        }
                    }
                }

                AssertNumericFieldsEqual(embEnv.RedZoneOverlay, srcEnv.RedZoneOverlay, relJsonPath + ":RedZoneOverlay");
                AssertNumericFieldsEqual(embEnv.CampOverlay, srcEnv.CampOverlay, relJsonPath + ":CampOverlay");
                AssertNumericFieldsEqual(embEnv.StrategicTuning, srcEnv.StrategicTuning, relJsonPath + ":StrategicTuning");
                AssertNumericFieldsEqual(embEnv.FormulaTuning, srcEnv.FormulaTuning, relJsonPath + ":FormulaTuning");

                foreach (var kv in srcEnv.EnterpriseStrategyProfiles)
                {
                    Assert(embEnv.EnterpriseStrategyProfiles.TryGetValue(kv.Key, out var embOv), $"{relJsonPath}: missing EnterpriseStrategyProfiles[{kv.Key}]");
                    AssertNumericFieldsEqual(embOv, kv.Value, $"{relJsonPath}:EntOverlay[{kv.Key}]");
                }
                foreach (var kv in srcEnv.EnterprisePairSynergies)
                {
                    Assert(embEnv.EnterprisePairSynergies.TryGetValue(kv.Key, out double a) && Math.Abs(a - kv.Value) <= tol,
                        $"{relJsonPath}: EnterprisePairSynergies[{kv.Key}] mismatch");
                }
                foreach (var kv in srcEnv.CityStyleStrategyProfiles)
                {
                    Assert(embEnv.CityStyleStrategyProfiles.TryGetValue(kv.Key, out var embSt), $"{relJsonPath}: missing CityStyleStrategyProfiles[{kv.Key}]");
                    AssertNumericFieldsEqual(embSt, kv.Value, $"{relJsonPath}:StyleOverlay[{kv.Key}]");
                }
            }

            AssertEnterpriseEnvMatchesJsonIfPresent(bBal.ValueProfile, "Artifacts/ai-eval/mcl_enterprise_14h_20261229/candidates/A_ema.json");
            AssertEnterpriseEnvMatchesJsonIfPresent(bAgg.ValueProfile, "Artifacts/ai-eval/mcl_enterprise_14h_20261229/candidates/hof_Aema_g036.json");
            AssertEnterpriseEnvMatchesJsonIfPresent(bFarm.ValueProfile, "Artifacts/ai-eval/mcl_enterprise_20h_20261226/candidates/A_ema.json");

            // 2) 房间 BotSeatProfileCatalog 规范化与摘要校验（困难保留三档风格，标准/简单折叠为默认且不展示风格尾缀）
            Assert(BotSeatProfileCatalog.RelationStyleSelectable && !BotSeatProfileCatalog.RouteStyleSelectable,
                "RelationStyleSelectable must be enabled while RouteStyleSelectable stays false");
            var expectedHardStyles = new[]
            {
                ("balanced", "均衡稳健", BotHardModelPresetId.Balanced),
                ("vindictive", "强压对抗", BotHardModelPresetId.Aggressive),
                ("neutral", "高分经营", BotHardModelPresetId.Farming)
            };
            foreach (var (styleId, expectedLabel, expectedPreset) in expectedHardStyles)
            {
                Assert(BotSeatProfileCatalog.TryNormalize(new BotSeatProfile
                {
                    DifficultyId = "hard",
                    RelationStyleId = styleId
                }, 1, out var normHard, out string errHard), $"Hard style {styleId} normalize failed: {errHard}");
                Assert(normHard.RelationStyleId == styleId, $"Hard style {styleId} was unexpectedly altered to {normHard.RelationStyleId}");
                Assert(BotSeatProfileCatalog.FormatSummary(normHard).Contains(expectedLabel),
                    $"Hard summary for {styleId} must contain '{expectedLabel}', got '{BotSeatProfileCatalog.FormatSummary(normHard)}'");
                Assert(BotDifficultyCatalog.MapHardPresetFromRoomStyle(styleId) == expectedPreset &&
                       BotDifficultyCatalog.RoomStyleFromHardPreset(expectedPreset) == styleId,
                    $"Hard preset <-> room style mapping mismatch for {styleId}");
            }
            foreach (string nonHard in new[] { "easy", "normal" })
            {
                Assert(BotSeatProfileCatalog.TryNormalize(new BotSeatProfile
                {
                    DifficultyId = nonHard,
                    RelationStyleId = "vindictive"
                }, 1, out var normOther, out _), $"{nonHard} normalize failed");
                Assert(normOther.RelationStyleId == BotSeatProfileCatalog.DefaultRelationStyleId,
                    $"{nonHard} difficulty must reset RelationStyleId to balanced, got {normOther.RelationStyleId}");
                Assert(!BotSeatProfileCatalog.FormatSummary(normOther).Contains("强压对抗") &&
                       !BotSeatProfileCatalog.FormatSummary(normOther).Contains("均衡稳健"),
                    $"{nonHard} summary must not append hard style label: {BotSeatProfileCatalog.FormatSummary(normOther)}");
            }

            // 3) 1 真人 + 3 困难不同风格人机同桌存读档无损往返（含 ConfigFingerprint 精确命中不误标 Dirty）
            var hostCtrl = new BotMatchController(LaunchMode.Host, session.MapQuery);
            var seatSpecs = new[]
            {
                (Pid: 2, Preset: BotHardModelPresetId.Balanced, Ver: ValueProfileFactory.EnterpriseBalancedVersion),
                (Pid: 3, Preset: BotHardModelPresetId.Aggressive, Ver: ValueProfileFactory.EnterpriseAggressiveVersion),
                (Pid: 4, Preset: BotHardModelPresetId.Farming, Ver: ValueProfileFactory.EnterpriseFarmingVersion)
            };
            foreach (var sp in seatSpecs)
            {
                hostCtrl.ConfigureBotSeat(new BotSeatConfiguration
                {
                    PlayerId = sp.Pid,
                    Difficulty = BotDifficultyId.Hard,
                    Style = BotRelationStyleId.Balanced,
                    UseHardPreset = true,
                    HardPreset = sp.Preset,
                    RouteStrategy = BotRouteStrategyId.Auto,
                    BotRngSeed = 9000 + sp.Pid,
                    DisplayName = "测试人机" + sp.Pid
                }, session.MapQuery, "reg17-save-game");
                hostCtrl.Coordinator.Seats[sp.Pid].StrategicContext = new StrategicContext
                {
                    SeatPlayerId = sp.Pid,
                    LastUpdatedRevision = 12,
                    Dirty = false
                };
            }

            string savedJson = hostCtrl.ExportBotStateJson("reg17-save-game");
            Assert(!string.IsNullOrEmpty(savedJson), "ExportBotStateJson returned empty JSON");

            var restoredCtrl = new BotMatchController(LaunchMode.Host, session.MapQuery);
            Assert(restoredCtrl.RestoreFromBotStateJson(savedJson, session.MapQuery, restoredStateRevision: 15, maxEventSequence: 30),
                "RestoreFromBotStateJson failed for 3 Hard style presets");

            foreach (var sp in seatSpecs)
            {
                Assert(restoredCtrl.TryGetSeatConfiguration(sp.Pid, out var recCfg) &&
                       recCfg.UseHardPreset &&
                       recCfg.HardPreset == sp.Preset &&
                       recCfg.Style == BotRelationStyleId.Balanced,
                    $"Seat {sp.Pid} failed to roundtrip UseHardPreset/HardPreset/Balanced style");
                var recTac = restoredCtrl.Coordinator.Seats[sp.Pid].Policy as TacticalDecisionService;
                Assert(recTac != null && recTac.ValueProfile.Profile.ProfileVersion == sp.Ver,
                    $"Seat {sp.Pid} restored wrong ProfileVersion: {recTac?.ValueProfile?.Profile?.ProfileVersion} (expected {sp.Ver})");
                Assert(!restoredCtrl.Coordinator.Seats[sp.Pid].StrategicContext.Dirty,
                    $"Seat {sp.Pid} StrategicContext was unexpectedly marked Dirty on identical preset restore (fingerprint mismatch)");
            }
        }
    }
}
