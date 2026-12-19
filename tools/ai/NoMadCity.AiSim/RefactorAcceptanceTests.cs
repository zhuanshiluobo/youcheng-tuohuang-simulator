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
            double compMainRef = pol.ValueProfile.Profile.EffectReferenceValues.TryGetValue("action.main", out var compMainRefEntry) && compMainRefEntry != null
                ? compMainRefEntry.DefaultValue
                : 20.0;
            double compSpecialScale = compSpecialNoFloor.Sources.Contains("profile:special_action_scale")
                ? pol.ResolveProfileForObservation(compObs, compCtx).Profile.SpecialActionScale
                : 1.0;
            double expectedCompUplift = Math.Max(0.0, compBestAllowedGross - compMainRef * compSpecialScale);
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
    }
}
