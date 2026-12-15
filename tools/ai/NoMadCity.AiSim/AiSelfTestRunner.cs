using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YC.AI.Adapters;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Ledger;
using YC.AI.Observation;
using YC.AI.Persistence;
using YC.AI.Strategic;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace NoMadCity.AiSim
{
    internal static class AiSelfTestRunner
    {
        public static int Run(Dictionary<string, string> opts)
        {
            var results = new List<object>();
            int passed = 0;
            int failed = 0;

            void RunCase(string name, Action body)
            {
                try
                {
                    body();
                    passed++;
                    results.Add(new { Name = name, Passed = true, Error = string.Empty });
                }
                catch (Exception ex)
                {
                    failed++;
                    results.Add(new { Name = name, Passed = false, Error = ex.Message });
                }
            }

            RunCase("serializable_bot_random_roundtrip", TestSerializableBotRandomRoundTrip);
            RunCase("persistence_overrides_and_checkpoint_clamping", TestPersistenceOverridesAndCheckpointClamping);
            RunCase("open_request_rejection_backoff", TestOpenRequestRejectionBackoff);
            RunCase("zero_chinese_nested_diy_effect_spec_valuation", TestZeroChineseNestedDiySpecValuation);
            RunCase("ledger_replace_lose_score_and_unknown_guard", TestLedgerReplaceAndLoseScoreAndUnknownGuard);
            RunCase("two_stage_stratified_softmax_anti_dilution", TestTwoStageStratifiedSoftmaxAntiDilution);
            RunCase("cleanup_source_command_construction", TestCleanupSourceCommandConstruction);
            RunCase("supply_exhausted_and_mandatory_self_removal", TestSupplyExhaustedAndMandatorySelfRemoval);
            RunCase("condition_no_blind_uplift_and_temp_negative_prune", TestConditionNoBlindUpliftAndTempNegativePrune);
            RunCase("public_marker_filter_registry_and_config_preservation", TestPublicMarkerFilterRegistryAndConfigPreservation);
            RunCase("cleanup_order_deferred_response_barrier", TestCleanupOrderDeferredResponseBarrier);
            RunCase("second_pass_audit_regressions", TestSecondPassAuditRegressions);
            RunCase("valuation_hard_defects_and_board_harvest", TestValuationHardDefectsAndBoardHarvest);
            RunCase("bonus_action_overflow_and_pioneer_outpost_physics", TestBonusActionOverflowAndPioneerOutpostPhysics);
            RunCase("payment_substitution_and_d09_carrier_t0_score", TestPaymentSubstitutionAndD09CarrierT0Score);
            RunCase("rhodes_office_single_upgradable_enterprise", TestRhodesOfficeSingleUpgradableEnterprise);
            RunCase("structured_valuation_preview_dice_and_continuations", TestStructuredValuationPreviewDiceAndContinuations);
            RunCase("structured_valuation_preview_diy_and_edge_guards", TestStructuredValuationPreviewDiyAndEdgeGuards);
            RunCase("structured_valuation_preview_diy_pack_and_regression_guards", TestStructuredValuationPreviewDiyPackAndRegressionGuards);
            RunCase("layer2_unified_core_and_spatial_invariants", TestLayer2UnifiedCoreAndSpatialInvariants);
            RunCase("layer2_city_style_and_enterprise_overflow_invariants", TestLayer2CityStyleAndEnterpriseOverflowInvariants);
            RunCase("layer3_tempo_variations_and_city_style_board_plan", TestLayer3TempoVariationsAndCityStyleBoardPlan);
            RunCase("layer3_all_entrepreneurs_independent_rhythm_plans", TestLayer3AllEntrepreneursIndependentRhythmPlans);
            RunCase("layer2_facility_entry_valuation_fixes", TestLayer2FacilityEntryValuationFixes);
            RunCase("entrepreneur_layer2_valuation_and_guards", TestEntrepreneurLayer2ValuationAndGuards);
            RunCase("pure_originium_city_occupation_and_entry_unavailability_guards", TestPureOriginiumCityOccupationAndEntryUnavailabilityGuards);
            RunCase("dynamic_marginal_pricing_and_persistent_value_modifiers", TestDynamicMarginalPricingAndPersistentValueModifiers);

            var payload = new
            {
                Total = passed + failed,
                Passed = passed,
                Failed = failed,
                Cases = results
            };
            Console.WriteLine(JsonConvert.SerializeObject(payload, Formatting.Indented));
            return failed == 0 ? 0 : 1;
        }

        private static void AssertTrue(bool cond, string message)
        {
            if (!cond) throw new InvalidOperationException(message);
        }

        private static void TestSerializableBotRandomRoundTrip()
        {
            var rng1 = new SerializableBotRandom(202604);
            for (int i = 0; i < 37; i++)
            {
                rng1.NextDouble();
                rng1.Next(1, 1000);
            }

            ulong savedState = rng1.State;
            var expectedDoubles = new double[100];
            var expectedInts = new int[100];
            for (int i = 0; i < 100; i++)
            {
                expectedDoubles[i] = rng1.NextDouble();
                expectedInts[i] = rng1.Next(1, 1000);
            }

            var rng2 = SerializableBotRandom.FromRawState(savedState, 999);
            for (int i = 0; i < 100; i++)
            {
                double d = rng2.NextDouble();
                int n = rng2.Next(1, 1000);
                AssertTrue(BitConverter.DoubleToInt64Bits(d) == BitConverter.DoubleToInt64Bits(expectedDoubles[i]),
                    $"NextDouble mismatch at step {i}: {d} != {expectedDoubles[i]}");
                AssertTrue(n == expectedInts[i], $"Next mismatch at step {i}: {n} != {expectedInts[i]}");
            }
        }

        private static void TestPersistenceOverridesAndCheckpointClamping()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var host = new BotMatchController(LaunchMode.Host, mapQuery);
            host.ConfigureBotSeat(new BotSeatConfiguration
            {
                PlayerId = 2,
                Difficulty = BotDifficultyId.Normal,
                Style = BotRelationStyleId.Vindictive,
                RouteStrategy = BotRouteStrategyId.Camp,
                BotRngSeed = 777,
                DisplayName = "Bot-2",
                EffectValueOverrides = new Dictionary<string, double>(StringComparer.Ordinal)
                {
                    ["influence.place"] = 14.5
                }
            }, mapQuery, "self-test-save");

            var rt = host.Coordinator.Seats[2];
            rt.StrategicContext = new StrategicContext
            {
                SeatPlayerId = 2,
                LastUpdatedRevision = 99,
                Dirty = false
            };
            rt.OperationIntent.OperationId = "op-ahead";
            rt.OperationIntent.StartedRevision = 99;
            rt.Ledger.LastProcessedEventSequence = 120;

            string json = host.ExportBotStateJson("self-test-save");
            AssertTrue(!string.IsNullOrEmpty(json), "ExportBotStateJson should not be empty.");

            var recovered = new BotMatchController(LaunchMode.Host, mapQuery);
            AssertTrue(recovered.RestoreFromBotStateJson(json, mapQuery, restoredStateRevision: 50, maxEventSequence: 40),
                "RestoreFromBotStateJson failed.");

            AssertTrue(recovered.TryGetSeatConfiguration(2, out var cfg), "Missing restored config.");
            AssertTrue(cfg.EffectValueOverrides.TryGetValue("influence.place", out double val) && Math.Abs(val - 14.5) < 1e-6,
                "Custom EffectValueOverrides did not round-trip.");

            var recRt = recovered.Coordinator.Seats[2];
            AssertTrue(recRt.StrategicContext != null && recRt.StrategicContext.Dirty && recRt.StrategicContext.LastUpdatedRevision == 0,
                "StrategicContext ahead of checkpoint was not clamped/dirtied.");
            AssertTrue(!recRt.OperationIntent.IsActive, "OperationIntent ahead of checkpoint should be cleared.");
            AssertTrue(recRt.Ledger.LastProcessedEventSequence <= 40, "Ledger LastProcessedEventSequence exceeded maxEventSequence.");
        }

        private static void TestOpenRequestRejectionBackoff()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var coord = new BotSeatCoordinator(mapQuery);
            var policy = BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Neutral, BotRouteStrategyId.RedZone, mapQuery);
            coord.RegisterBotSeat(1, policy, botRngSeed: 123, gameId: "self-test-open-backoff");

            var view = new GameStateView
            {
                GameId = "self-test-open-backoff",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                CurrentPlayerId = 1,
                StateRevision = 5,
                Round = 2,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req-backoff-1",
                        Kind = "diy.custom.unknown_choice",
                        AnsweringPlayerId = 1,
                        Status = "open",
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        AllowDecline = true,
                        CandidateIds = new List<string> { "opt_a", "opt_b" },
                        StateRevision = 5
                    }
                }
            };

            AssertTrue(coord.TryPrepareDecision(view, 1, out var p1, out _), "First attempt should prepare a candidate.");
            coord.RecordSubmissionOutcome(1, p1, accepted: false, errorCode: CommandErrorCode.InsufficientResource, reason: "test_reject", needsRefresh: false);

            AssertTrue(coord.TryPrepareDecision(view, 1, out var p2, out _), "Second attempt should prepare another candidate.");
            AssertTrue(p2.SelectedCandidate.CandidateId != p1.SelectedCandidate.CandidateId,
                $"Backoff failed: repeated rejected candidate {p1.SelectedCandidate.CandidateId}");
            coord.RecordSubmissionOutcome(1, p2, accepted: false, errorCode: CommandErrorCode.InsufficientResource, reason: "test_reject", needsRefresh: false);

            AssertTrue(coord.TryPrepareDecision(view, 1, out var p3, out _), "Third attempt should prepare decline candidate.");
            coord.RecordSubmissionOutcome(1, p3, accepted: false, errorCode: CommandErrorCode.InsufficientResource, reason: "test_reject", needsRefresh: false);

            AssertTrue(!coord.TryPrepareDecision(view, 1, out _, out string skipReason), "Should exhaust all candidates after rejecting all 3.");
            AssertTrue(skipReason == "all_candidates_rejected_at_revision", $"Unexpected skipReason: {skipReason}");
        }

        private static void TestZeroChineseNestedDiySpecValuation()
        {
            var view = new GameStateView
            {
                GameId = "self-test-diy-spec",
                Round = 3,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { Iron = 3 } }
                }
            };

            var allocSpec = EffectSpec.Create(
                AllocationEffects.TypeId,
                ItemTransferEffectExecutor.Object(
                    "apiVersion", NormalizedValue.CreateInteger(1),
                    "player", NormalizedValue.CreateString("1"),
                    "totalExecutions", NormalizedValue.CreateInteger(2),
                    "allowEndAction", NormalizedValue.CreateBoolean(false)),
                playerId: 1);
            allocSpec.AllocationOptions = new List<AllocationOptionV1>
            {
                new AllocationOptionV1 { Id = "score_branch", MaxExecutions = 2 }
            };
            allocSpec.NestedEffectGroups = new List<List<EffectSpec>>
            {
                new List<EffectSpec> { ResourceEffectSpecFactory.GainScore(1, 5, "diy.custom.token") }
            };

            var condSpec = EffectSpec.Condition(
                new[] { ResourceEffectSpecFactory.Pay(1, ResourceType.Iron, 1, "diy.custom.token") },
                new[] { allocSpec },
                allowDecline: true,
                decisionPlayerId: 1);

            var choiceSpec = EffectSpec.Create(
                LuaDomainEffectTypeIds.Choice,
                ItemTransferEffectExecutor.Object(
                    "minSelections", NormalizedValue.CreateInteger(1),
                    "maxSelections", NormalizedValue.CreateInteger(1)),
                playerId: 1);
            choiceSpec.NestedEffectGroups = new List<List<EffectSpec>>
            {
                new List<EffectSpec>(),
                new List<EffectSpec> { condSpec }
            };

            var analyzer = new EffectSpecValuationAnalyzer();
            var vp = new ValueProfileService();
            var summary = analyzer.AnalyzeSpecs(new[] { choiceSpec }, view, 1, round: 3, vp);

            AssertTrue(summary.CoverageLevel == ValuationCoverageLevel.Full, $"Expected Full coverage, got {summary.CoverageLevel}");
            AssertTrue(summary.SelfDelta.Iron == -1, $"Expected Iron -1, got {summary.SelfDelta.Iron}");
            AssertTrue(summary.SelfDelta.Score == 10, $"Expected Score +10, got {summary.SelfDelta.Score}");
            double net = vp.EvaluateDelta(summary.SelfDelta, 3, summary.IsExchange).TotalValue;
            AssertTrue(net > 50.0, $"Expected large positive net value from +10 score - 1 iron, got {net}");
        }

        private static void TestLedgerReplaceAndLoseScoreAndUnknownGuard()
        {
            var svc = new InteractionLedgerService();
            var vp = new ValueProfileService();
            var ledger = new InteractionLedger { GameId = "self-test-ledger", ObserverPlayerId = 1 };

            var view = new GameStateView
            {
                GameId = "self-test-ledger",
                Round = 3,
                Effects = new List<EffectNodeView>
                {
                    new EffectNodeView
                    {
                        EffectId = "node-replace-1",
                        EffectTypeId = InfluenceEffectTypeIds.ReplaceInfluence,
                        PlayerId = 2,
                        Status = EffectNodeStatus.Completed,
                        NormalizedArguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "executingPlayer", Value = NormalizedValue.CreateStableReference("player", "2") },
                            new NormalizedValueEntry { Name = "replacementOwner", Value = NormalizedValue.CreateStableReference("player", "2") }
                        }),
                        NormalizedResult = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "outcome", Value = NormalizedValue.CreateString("replaced") },
                            new NormalizedValueEntry { Name = "originalSubjectKeys", Value = NormalizedValue.CreateArray(new List<NormalizedValue> { NormalizedValue.CreateString("player:1") }) }
                        })
                    },
                    new EffectNodeView
                    {
                        EffectId = "node-remove-child-1",
                        EffectTypeId = InfluenceEffectTypeIds.RemoveInfluence,
                        PlayerId = 2,
                        Status = EffectNodeStatus.Completed,
                        NormalizedArguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "executingPlayer", Value = NormalizedValue.CreateStableReference("player", "2") },
                            new NormalizedValueEntry { Name = "replaceEffectId", Value = NormalizedValue.CreateString("node-replace-1") }
                        }),
                        NormalizedResult = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "originalSubjectKeys", Value = NormalizedValue.CreateArray(new List<NormalizedValue> { NormalizedValue.CreateString("player:1") }) }
                        })
                    },
                    new EffectNodeView
                    {
                        EffectId = "node-lose-score-1",
                        EffectTypeId = LuaDomainEffectTypeIds.LoseScore,
                        PlayerId = 2,
                        Status = EffectNodeStatus.Completed,
                        NormalizedArguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "executingPlayer", Value = NormalizedValue.CreateStableReference("player", "2") },
                            new NormalizedValueEntry { Name = "player", Value = NormalizedValue.CreateInteger(1) },
                            new NormalizedValueEntry { Name = "amount", Value = NormalizedValue.CreateInteger(2) }
                        }),
                        NormalizedResult = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                        {
                            new NormalizedValueEntry { Name = "playerId", Value = NormalizedValue.CreateInteger(1) },
                            new NormalizedValueEntry { Name = "amount", Value = NormalizedValue.CreateInteger(2) },
                            new NormalizedValueEntry { Name = "previousScore", Value = NormalizedValue.CreateInteger(10) },
                            new NormalizedValueEntry { Name = "nextScore", Value = NormalizedValue.CreateInteger(8) }
                        })
                    }
                }
            };

            int applied = svc.SyncFromView(ledger, view, vp);
            AssertTrue(applied == 2, $"Expected 2 updates (ReplaceInfluence + LoseScore without child RemoveInfluence double-count), got {applied}");
            AssertTrue(ledger.GetRelation(2) < -30.0, $"Expected significant negative relation for replace + -2 score, got {ledger.GetRelation(2)}");

            double unknownBonus = InteractionLedgerService.ComputeRelationBonus(
                ledger,
                1,
                new List<DirectPlayerImpact>
                {
                    new DirectPlayerImpact
                    {
                        TargetPlayerId = 2,
                        TargetDelta = new AssetDelta { Score = -5 },
                        IsUnknownAmount = true
                    }
                },
                vp,
                3,
                lambda: 5.0,
                halfScale: 30.0,
                clampLimit: 12.0);
            AssertTrue(Math.Abs(unknownBonus) < 1e-9, $"IsUnknownAmount=true must yield 0 relation bonus, got {unknownBonus}");
        }

        private static void TestTwoStageStratifiedSoftmaxAntiDilution()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var tactical = new TacticalDecisionService(
                mapQuery,
                options: new TacticalScoringOptions
                {
                    Temperature = 1.0,
                    EnableStrategicBonus = false,
                    EnableLocalSpatialEval = false,
                    EnableOneStepStyleEval = false,
                    EnableRelationBonus = false,
                    EnableConditionPairEval = false,
                    EnableEndgameRoundingEval = false,
                    EnableConversionCurve = false
                });

            var obs = new BotObservation
            {
                GameId = "self-test-softmax",
                SeatPlayerId = 1,
                Round = 3,
                Phase = GamePhase.ActionRound1,
                Self = new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() }
            };

            var candidates = new List<BotCandidate>
            {
                new BotCandidate
                {
                    CandidateId = "a_0",
                    Category = "cat_a",
                    CommandKind = GameCommandKind.ExploreLocation,
                    EffectSummary = new CandidateEffectSummary { MechanismScoreBonus = 10.0 }
                }
            };
            for (int i = 0; i < 15; i++)
            {
                candidates.Add(new BotCandidate
                {
                    CandidateId = "b_" + i,
                    Category = "cat_b",
                    CommandKind = GameCommandKind.MoveCity,
                    EffectSummary = new CandidateEffectSummary { MechanismScoreBonus = 10.0 }
                });
            }

            var rng = new SerializableBotRandom(424242);
            int catACount = 0;
            const int samples = 1000;
            for (int i = 0; i < samples; i++)
            {
                var decision = tactical.SelectDecision(obs, candidates, null, null, null, rng);
                if (decision.SelectedCandidateId == "a_0") catACount++;
            }

            double rate = (double)catACount / samples;
            AssertTrue(rate >= 0.42 && rate <= 0.58,
                $"Expected 2-stage stratified Softmax rate in [0.42, 0.58], got {rate:F3} ({catACount}/{samples})");
        }

        private static void TestCleanupSourceCommandConstruction()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var coord = new BotSeatCoordinator(mapQuery);
            var policy = BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Neutral, BotRouteStrategyId.RedZone, mapQuery);
            coord.RegisterBotSeat(1, policy, botRngSeed: 777, gameId: "self-test-cleanup-src");

            var cleanupReq = new CleanupSourceRequestRef
            {
                WindowId = "settlement_window_test_1",
                OwnerEffectId = "effect_cleanup_owner_1",
                OptionId = "cleanup-source_opt_1",
                InteractionId = "interaction_cleanup_src_1",
                RequestGeneration = 1,
                CandidateSetVersion = 1,
                FactsDigest = new string('a', 64),
                AnsweringPlayerId = 1
            };

            var view = new GameStateView
            {
                GameId = "self-test-cleanup-src",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                CurrentPlayerId = 1,
                StateRevision = 12,
                Round = 4,
                Phase = GamePhase.Cleanup,
                ActiveSettlementWindowId = cleanupReq.WindowId,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } },
                CharacterSettlementOptions = new List<YC.Domain.Cards.CharacterSettlementOption>
                {
                    new YC.Domain.Cards.CharacterSettlementOption
                    {
                        WindowId = cleanupReq.WindowId,
                        OwnerEffectId = cleanupReq.OwnerEffectId,
                        OptionId = cleanupReq.OptionId,
                        InteractionId = cleanupReq.InteractionId,
                        LocalId = "entrepreneur.T09.cleanup.cleanup_order",
                        EntryKind = YC.Domain.Effects.SettlementEntryService.CleanupOrder,
                        SourceDefinitionId = "entrepreneur.ability.T09",
                        AnsweringPlayerId = 1,
                        StateRevision = 12,
                        CandidateSetVersion = 1,
                        CanDeclineWholeEffect = true,
                        IsEnabled = true,
                        VisibleToViewer = true,
                        CleanupRequest = cleanupReq
                    }
                }
            };

            AssertTrue(coord.TryPrepareDecision(view, 1, out var prepared, out string skipReason),
                "Expected TryPrepareDecision to succeed for CleanupRequest option, skipReason=" + skipReason);
            AssertTrue(prepared.SelectedCandidate.CommandKind == GameCommandKind.InvokeSettlementOption,
                "Expected InvokeSettlementOption, got " + prepared.SelectedCandidate.CommandKind);
            AssertTrue(CleanupSourceCommand.TryRead(prepared.MintedCommand, out var parsedReq, out string readErr),
                "CleanupSourceCommand.TryRead failed: " + readErr);
            AssertTrue(parsedReq != null && parsedReq.OptionId == cleanupReq.OptionId && parsedReq.FactsDigest == cleanupReq.FactsDigest,
                "Parsed CleanupSourceRequestRef did not match original request");
        }

        private static void TestSupplyExhaustedAndMandatorySelfRemoval()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var analyzer = new EffectSpecValuationAnalyzer();
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());

            var viewNoSupply = new GameStateView
            {
                GameId = "self-test-supply-zero",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 5,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 0, CityLocationId = "A-01", Resources = new ResourceSet { OriginiumShard = 4 } },
                    new PlayerStateView { PlayerId = 2, InfluenceSupply = 4, CityLocationId = "B-01" }
                },
                Map = new PublicMapStateView
                {
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "inf_own_1", PlayerId = 1, LocationId = "A-02", SlotId = "location:A-02:0" }
                    }
                }
            };

            var remAnySpec = EffectSpec.Create(InfluenceEffectTypeIds.RemoveInfluence, ItemTransferEffectExecutor.Object(
                "executingPlayer", NormalizedValue.CreateStableReference("player", "1"),
                "subjectFilter", NormalizedValue.CreateString("any"),
                "count", NormalizedValue.CreateInteger(1)), 1);
            remAnySpec.AllowDecline = false;

            var replaceAnySpec = EffectSpec.Create(InfluenceEffectTypeIds.ReplaceInfluence, ItemTransferEffectExecutor.Object(
                "executingPlayer", NormalizedValue.CreateStableReference("player", "1"),
                "subjectFilter", NormalizedValue.CreateString("any"),
                "count", NormalizedValue.CreateInteger(1)), 1);
            var specs = new List<EffectSpec>
            {
                CityMoveEffectSpecFactory.Move(1, "A-02", waiveBaseCost: true, consumeMainAction: false),
                replaceAnySpec,
                remAnySpec
            };
            var sum = analyzer.AnalyzeSpecs(specs, viewNoSupply, 1, 5, vp);
            AssertTrue(sum.SelfDelta.PlaceInfluenceCount == 0, $"Supply=0 MoveCity PlaceInfluenceCount expected 0, got {sum.SelfDelta.PlaceInfluenceCount}");
            AssertTrue(sum.SelfDelta.ReplaceInfluenceCount == 0, $"Supply=0 ReplaceInfluenceCount expected 0, got {sum.SelfDelta.ReplaceInfluenceCount}");
            AssertTrue(sum.SelfDelta.RemoveInfluenceCount == 1, $"Supply=0 Replace should still RemoveInfluence=1, got {sum.SelfDelta.RemoveInfluenceCount}");
            AssertTrue(sum.SelfDelta.RemoveOwnInfluenceCount == 1, $"No opponents & !AllowDecline should mark RemoveOwnInfluenceCount=1, got {sum.SelfDelta.RemoveOwnInfluenceCount}");

            // StoreRemoved + TransferCountChoiceFlow + CleanupObligation.ScheduleType 必须全量化（非 Uncovered）
            var schedSpec = EffectSpec.Create(CleanupObligation.ScheduleType, ItemTransferEffectExecutor.Object(
                "apiVersion", NormalizedValue.CreateInteger(1),
                "player", NormalizedValue.CreateString("1"),
                "handlerRef", NormalizedValue.CreateString("missing.handler"),
                "dueRound", NormalizedValue.CreateInteger(5),
                "context", ItemTransferEffectExecutor.Object()), 1);
            var storeSpec = EffectSpec.Create(ContentPrimitiveEffectExecutor.StoreRemoved, ItemTransferEffectExecutor.Object(
                "apiVersion", NormalizedValue.CreateInteger(1),
                "player", NormalizedValue.CreateString("1"),
                "cardInstanceId", NormalizedValue.CreateString("char_t09"),
                "localZoneId", NormalizedValue.CreateString("ability_storage")), 1);
            var xferSpec = EffectSpec.Create(TransferCountChoiceFlow.TypeId, ItemTransferEffectExecutor.Object(
                "apiVersion", NormalizedValue.CreateInteger(1),
                "player", NormalizedValue.CreateString("1"),
                "itemIds", ItemTransferEffectExecutor.Strings(new[] { "cmd_1", "cmd_2" }),
                "sourceZoneId", NormalizedValue.CreateString("z_box"),
                "destinationZoneId", NormalizedValue.CreateString("z_hand"),
                "maximumCount", NormalizedValue.CreateInteger(2),
                "operationProfileId", NormalizedValue.CreateString("core.cube_storage")), 1);
            var advSum = analyzer.AnalyzeSpecs(new List<EffectSpec> { schedSpec, storeSpec, xferSpec }, viewNoSupply, 1, 5, vp);
            AssertTrue(advSum.CoverageLevel == ValuationCoverageLevel.Full, $"Expected Full coverage, got {advSum.CoverageLevel} gaps={string.Join(",", advSum.CoverageGaps)}");
            AssertTrue(advSum.SelfDelta.DelayedRemoveOwnInfluenceCount >= 1, "Expected CleanupObligation fallback DelayedRemoveOwnInfluenceCount >= 1");
        }

        private static void TestConditionNoBlindUpliftAndTempNegativePrune()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());

            // 1. ConditionPairEvaluator 不应将昂贵未知条件式按 *1.15 硬算正期望
            var view = new GameStateView
            {
                GameId = "self-test-cond-nobias",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { GoldVoucher = 30 }, InfluenceSupply = 4 }
                },
                Effects = new List<EffectNodeView>
                {
                    new EffectNodeView { EffectId = "eff_cond_owner_1", EffectTypeId = EffectTypeIds.Condition, PlayerId = 1 }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "cond_req_1",
                        OwnerEffectId = "eff_cond_owner_1",
                        Kind = "effect.resource.payment_confirmation",
                        Status = "open",
                        AnsweringPlayerId = 1,
                        AllowDecline = true,
                        PromptParameters = ItemTransferEffectExecutor.Object(
                            "sourceKind", NormalizedValue.CreateString("condition"),
                            "remainingCost", ItemTransferEffectExecutor.Object("GoldVoucher", NormalizedValue.CreateInteger(30)))
                    }
                }
            };
            var obs = BotObservationBuilder.Build(view, 1);
            var acceptCand = new BotCandidate
            {
                CandidateId = "accept:cond_req_1",
                RequestId = "cond_req_1",
                RequestKind = "effect.resource.payment_confirmation",
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "payment",
                    CoverageLevel = ValuationCoverageLevel.Partial
                }
            };
            var condEval = ConditionPairEvaluator.Evaluate(obs, acceptCand, vp);
            AssertTrue(condEval.IsConditionEntry, "Expected IsConditionEntry=true");
            AssertTrue(condEval.NetPairedValue < 0.0, $"Expected expensive unknown condition to evaluate negative, got {condEval.NetPairedValue}");

            // 2. Non-zero Temperature 采样前应过滤显著劣于 EndAction(0) 的负分可选动作
            var softPolicy = new TacticalDecisionService(mapQuery, ValueProfileFactory.CreateDefault(), new TacticalScoringOptions
            {
                EnableConversionCurve = false,
                EnableLocalSpatialEval = false,
                EnableOneStepStyleEval = false,
                EnableConditionPairEval = false,
                EnableEndgameRoundingEval = false,
                EnableStrategicBonus = false,
                EnableRelationBonus = false,
                Temperature = 8.0
            }, "temp_prune_test");
            var softCands = new List<BotCandidate>
            {
                new BotCandidate
                {
                    CandidateId = "end_0",
                    Category = "end_action",
                    CommandKind = GameCommandKind.EndAction,
                    EffectSummary = new CandidateEffectSummary { IsDeclineOrEnd = true }
                },
                new BotCandidate
                {
                    CandidateId = "self_harm_opt",
                    Category = "settlement_option",
                    CommandKind = GameCommandKind.InvokeSettlementOption,
                    EffectSummary = new CandidateEffectSummary { IsOptional = true, MechanismScoreBonus = -12.0 }
                }
            };
            var rng = new SerializableBotRandom(12345);
            for (int i = 0; i < 100; i++)
            {
                var dec = softPolicy.SelectDecision(obs, softCands, null, null, null, rng);
                AssertTrue(dec.SelectedCandidateId == "end_0", $"Temperature sampling picked negative candidate {dec.SelectedCandidateId}");
            }
        }

        private static void TestPublicMarkerFilterRegistryAndConfigPreservation()
        {
            // 1. BotRequestRegistry 必须包含新增正式交互类型
            foreach (string kind in new[]
            {
                "operator.replace.choose", "operator.replace.hand", "character.card.destination",
                "effect.map.location.target", "effect.influence.replace.target",
                "enterprise.department", "setup.department.choose", "enterprise.special.group", "enterprise.special.order"
            })
            {
                AssertTrue(BotRequestRegistry.TryGet(kind, out _), $"BotRequestRegistry missing {kind}");
            }

            // 2. BotDifficultyCatalog 双参创建应开启 EnableDynamicRouteStance（与线上一致）
            var bundle = BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Balanced);
            AssertTrue(bundle.ScoringOptions.EnableDynamicRouteStance, "Expected Hard CreateBundle(2-arg) to enable dynamic route stance");

            // 3. SpatialValuationService 不得将 PlayerId <= 0 的公共标记（如岩蹄安保）当作竞争对手
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var spatial = new SpatialValuationService(mapQuery);
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var reg = map.Regions.First(r => r.LocationIds != null && r.LocationIds.Count > 0 && r.ScoreValue > 0);
            string locInReg = reg.LocationIds[0];

            var viewWithPublicMarker = new GameStateView
            {
                GameId = "self-test-public-marker",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 8,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 3 },
                    new PlayerStateView { PlayerId = 2, InfluenceSupply = 3 }
                },
                Map = new PublicMapStateView
                {
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "sec_1", PlayerId = -1, LocationId = locInReg, SlotId = $"location:{locInReg}:0" },
                        new InfluencePlacementView { InfluenceId = "sec_2", PlayerId = -1, LocationId = locInReg, SlotId = $"location:{locInReg}:1" },
                        new InfluencePlacementView { InfluenceId = "sec_3", PlayerId = -1, LocationId = locInReg, SlotId = $"location:{locInReg}:2" }
                    }
                }
            };
            var viewEmpty = new GameStateView
            {
                GameId = "self-test-public-marker-empty",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 8,
                Phase = GamePhase.ActionRound1,
                Players = viewWithPublicMarker.Players,
                Map = new PublicMapStateView()
            };
            var deployCand = new BotCandidate
            {
                CandidateId = "deploy:location:" + locInReg + ":3",
                Category = "deploy_influence",
                TargetId = "location:" + locInReg + ":3"
            };
            double sPublic = spatial.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(viewWithPublicMarker, 1), deployCand, vp);
            double sEmpty = spatial.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(viewEmpty, 1), deployCand, vp);
            AssertTrue(Math.Abs(sPublic - sEmpty) < 1e-6, $"PlayerId=-1 public markers altered spatial region score: {sPublic} vs {sEmpty}");

            var viewWithCompany = new GameStateView
            {
                GameId = "self-test-company-control",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 8,
                Phase = GamePhase.ActionRound1,
                Players = viewWithPublicMarker.Players,
                Map = new PublicMapStateView(),
                CompanyControl = new List<CompanyControlView>
                {
                    new CompanyControlView
                    {
                        RegionId = reg.RegionId,
                        PlayerId = 2,
                        CompanyMarkerCount = 4,
                        Contribution = 2
                    }
                }
            };
            var obsCompany = BotObservationBuilder.Build(viewWithCompany, 1);
            AssertTrue(obsCompany.RegionControlById == null, "Expected CompanyControl fast path without RegionControlById");
            double sCompany = spatial.EvaluateCandidateSpatialDelta(obsCompany, deployCand, vp);
            AssertTrue(sCompany < sEmpty - 1.0, $"Expected view.CompanyControl for rival to lower deploy region control delta ({sCompany} vs {sEmpty})");

            // 4. Program.CreatePolicy 加载局部调参 JSON 必须保留 EnvironmentProfiles 且默认开启 EnableDynamicRouteStance
            string tmpCfg = Path.Combine(Path.GetTempPath(), "yc_test_cfg_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                File.WriteAllText(tmpCfg, "{\"ValueProfile\":{\"ActionOpportunityCostScale\":1.1}}");
                var loadedPolicy = Program.CreatePolicy("tuned_test", mapQuery, tmpCfg) as TacticalDecisionService;
                AssertTrue(loadedPolicy != null, "Expected TacticalDecisionService from CreatePolicy");
                AssertTrue(loadedPolicy.ValueProfile.Profile.EnvironmentProfiles.Count > 0, "Expected EnvironmentProfiles preserved when omitted from config");
                AssertTrue(loadedPolicy.Options.EnableDynamicRouteStance, "Expected EnableDynamicRouteStance=true by default for tuned config");
                AssertTrue(loadedPolicy.Options.EnableRelationBonus, "Expected EnableRelationBonus=true preserved for tuned config");
            }
            finally
            {
                try { if (File.Exists(tmpCfg)) File.Delete(tmpCfg); } catch { }
            }
        }

        private static void TestCleanupOrderDeferredResponseBarrier()
        {
            var registry = new EffectRegistry();
            SettlementEntryService.Register(registry);
            UsageTracks.Register(registry, Array.Empty<UsageTrackDeclaration>());

            const string ownerType = "test.cleanup.window_owner";
            const string cleanupChildType = "test.cleanup.order_child";
            const string waitBodyType = "test.deferred.wait_body";
            const string subId = "sub_test_cleanup_dep";

            registry.Register(ownerType, ctx =>
            {
                if (ctx.Node.SettlementWindow != null && !ctx.Node.SettlementWindow.IsClosed &&
                    ctx.TryAttachDeferredResponseDependenciesOnWorking(CleanupSourceDependencies.Instance.GetPendingResponses(ctx.State, ctx.Node.EffectId)))
                    return EffectStepResult.Continue(ctx.Node.FlowStage);
                if (ctx.ChildNodes.Any(c => c.Status != EffectNodeStatus.Completed && c.Status != EffectNodeStatus.Failed))
                    return EffectStepResult.NoProgress("waiting_cleanup_child");
                return EffectStepResult.Completed();
            }, EffectExecutorKind.IntrinsicFlow);

            registry.Register(cleanupChildType, ctx => EffectStepResult.Completed(), EffectExecutorKind.IntrinsicFlow);
            registry.Register(waitBodyType, ctx =>
            {
                if (ctx.Node.FlowStage == string.Empty)
                {
                    return EffectStepResult.Continue("awaiting").AddInteraction(new EffectInteractionSpec
                    {
                        InteractionTypeId = "test.deferred.confirm",
                        AnsweringPlayerId = ctx.Node.PlayerId,
                        Visibility = "owner",
                        AnswerSchema = "boolean",
                        AllowDecline = true
                    });
                }
                return EffectStepResult.Completed();
            }, EffectExecutorKind.IntrinsicFlow);

            var handler = new EffectEventHandlerRegistration(
                subId, InfluenceEventTypeIds.InfluenceRemoved, "*", "handler.test.cleanup_dep",
                _ => Array.Empty<EffectSpec>(),
                abilityId: "test.ability.dep",
                definitionVersion: "v1",
                contentHash: "h1")
            {
                AttachmentKind = EventResponseAttachmentKind.DeferredPlayerResponse
            };
            registry.RegisterEventHandler(handler);

            string triggerEventId = "evt_cleanup_start_1";
            string ownerId = "eff_cleanup_owner_1";
            string childId = "eff_cleanup_child_1";
            string opId = "eff_cleanup_op_1";
            string depEventId = "evt_dep_removed_1";
            string departureId = StableIdFactory.Create("departure", opId, "0");
            string depId = StableIdFactory.Create("departure_response", departureId, "card_test_1", "test.ability.dep", "");
            string depRootId = StableIdFactory.Create("departure_response_root", depId);
            string depBodyId = "eff_dep_body_1";
            string roundEndId = "eff_round_end_1";
            string resetId = "eff_usage_reset_1";

            var map = StaticMapDefinitions.CreateFourPlayerMap();
            var sourceState = new GameState
            {
                GameId = "self-test-cleanup-barrier",
                MapId = map.MapId,
                Round = 4,
                MaxRounds = 8,
                Phase = GamePhase.Cleanup,
                CurrentPlayerId = 1,
                StartPlayerId = 1,
                RuleConfiguration = new GameRuleConfiguration { MapId = map.MapId, PlayerCount = 2 },
                Players = new List<PlayerState>
                {
                    new PlayerState { PlayerId = 1 },
                    new PlayerState { PlayerId = 2 }
                }
            };
            var state = new YC.Domain.Items.ItemZoneStateFactory().CreateForSetup(sourceState, map, new List<YC.Domain.Items.ItemRecipeEntry>
            {
                new YC.Domain.Items.ItemRecipeEntry { EntryId = "markers", DefinitionId = "core.component.marker", TypeId = "core.player_marker", Quantity = 2, PerPlayer = true, InitialZoneRole = "supply" }
            });
            state.EffectRuntime.SchemaVersion = EffectRuntimeState.CurrentSchemaVersion;
            state.EffectRuntime.UsageTrackProtocolVersion = 2;
            state.EffectRuntime.Status = EffectRuntimeStatus.Active;
            state.EffectRuntime.PlayerOrderSnapshot = new List<int> { 1, 2 };
            var markerItem = state.ItemZones.Items.First(i => i.TypeId == "core.player_marker" && i.OwnerSubject.PlayerId == 2);
            var boardZone = state.ItemZones.Zones.First(z => z.TemplateId == "core.zone.map_location" || z.TemplateId == "core.zone.player_supply");

            var rt = state.EffectRuntime;
            var ownerNode = new EffectNodeRuntimeState
            {
                EffectId = ownerId,
                EffectTypeId = ownerType,
                PlayerId = 1,
                RoundId = "round_4",
                Status = EffectNodeStatus.Blocked,
                ChildEffectIds = new List<string> { childId },
                BlockerIds = new List<string> { "b_owner_child" },
                SettlementWindow = new SettlementWindowRuntimeState
                {
                    Context = new SettlementWindowContext
                    {
                        Id = StableIdFactory.Create("settlement_window", state.GameId, ownerId, SettlementEntryService.PlayerCleanup, "1", "", triggerEventId),
                        Kind = SettlementEntryService.PlayerCleanup,
                        OwnerEffectId = ownerId,
                        PlayerId = 1,
                        TriggerId = triggerEventId
                    },
                    NextRegistrationSequence = 1,
                    ActiveTargetEffectId = childId
                }
            };
            ownerNode.SettlementWindow.Entries.Add(new SettlementEntryRuntimeState
            {
                OptionId = StableIdFactory.Create("settlement_order", ownerNode.SettlementWindow.Context.Id, childId),
                LocalId = "test.cleanup",
                EntryKind = SettlementEntryService.CleanupOrder,
                AbilityId = "test.ability.cleanup",
                TargetEffectId = childId,
                TriggerId = triggerEventId,
                WholeEffectPolicy = SettlementWholeEffectPolicy.Required,
                SettlementState = "executing",
                AcceptedUseCount = 1,
                MaxUses = 1,
                Presentation = new YC.Domain.Presentation.SettlementPresentationDefinition
                {
                    Label = new YC.Domain.Presentation.GameplayTextRef("core:test.label"),
                    Description = new YC.Domain.Presentation.GameplayTextRef("core:test.desc"),
                    AriaLabel = new YC.Domain.Presentation.GameplayTextRef("core:test.aria")
                }
            });

            var cleanupChild = new EffectNodeRuntimeState
            {
                EffectId = childId,
                EffectTypeId = cleanupChildType,
                ParentEffectId = ownerId,
                PlayerId = 1,
                RoundId = "round_4",
                Status = EffectNodeStatus.Ready,
                ChildEffectIds = new List<string> { opId }
            };
            var opNode = new EffectNodeRuntimeState
            {
                EffectId = opId,
                EffectTypeId = InfluenceEffectTypeIds.RemoveInfluence,
                ParentEffectId = childId,
                PlayerId = 1,
                RoundId = "round_4",
                Status = EffectNodeStatus.Completed,
                PendingOutcome = EffectPendingOutcome.Completed,
                PositionChanges = new List<YC.Domain.Items.ItemPositionChange>
                {
                    new YC.Domain.Items.ItemPositionChange
                    {
                        ItemId = markerItem.ItemId,
                        From = new YC.Domain.Items.ItemPositionRef { ZoneId = boardZone.ZoneId, SlotId = "loc:0" },
                        To = new YC.Domain.Items.ItemPositionRef { ZoneId = markerItem.OriginalSupplyZoneId, SlotId = markerItem.SlotId }
                    }
                }
            };

            var depRoot = new EffectNodeRuntimeState
            {
                EffectId = depRootId,
                EffectTypeId = SettlementEntryService.SegmentTypeId,
                PlayerId = 2,
                RoundId = "round_4",
                FlowStage = "settling",
                Status = EffectNodeStatus.Blocked,
                ChildEffectIds = new List<string> { depBodyId },
                BlockerIds = new List<string> { "b_dep_root_body" }
            };
            var depBody = new EffectNodeRuntimeState
            {
                EffectId = depBodyId,
                EffectTypeId = waitBodyType,
                ParentEffectId = depRootId,
                PlayerId = 2,
                RoundId = "round_4",
                Status = EffectNodeStatus.Ready
            };

            var roundEndNode = new EffectNodeRuntimeState
            {
                EffectId = roundEndId,
                EffectTypeId = ownerType,
                PlayerId = 1,
                RoundId = "round_4",
                Status = EffectNodeStatus.Blocked,
                ChildEffectIds = new List<string> { resetId },
                BlockerIds = new List<string> { "b_round_end_reset" }
            };
            var resetNode = new EffectNodeRuntimeState
            {
                EffectId = resetId,
                EffectTypeId = UsageTracks.ResetTypeId,
                ParentEffectId = roundEndId,
                PlayerId = 1,
                RoundId = "round_4",
                Status = EffectNodeStatus.Ready
            };
            var cleanMain = new MainlineNodeRuntimeState
            {
                NodeId = "main_cleanup_1",
                RoundExecutionId = "round_4",
                RoundNumber = 4,
                NodeTypeId = RoundMainlineNodeTypeIds.PlayerCleanupWindow,
                PlayerId = 1,
                ExecutionEffectId = ownerId,
                Status = EffectNodeStatus.Completed
            };
            var cleanMain2 = new MainlineNodeRuntimeState
            {
                NodeId = "main_cleanup_2",
                RoundExecutionId = "round_4",
                RoundNumber = 4,
                NodeTypeId = RoundMainlineNodeTypeIds.PlayerCleanupWindow,
                PlayerId = 2,
                ExecutionEffectId = ownerId,
                Status = EffectNodeStatus.Completed
            };
            var roundEndMain = new MainlineNodeRuntimeState
            {
                NodeId = "main_round_end_4",
                RoundExecutionId = "round_4",
                RoundNumber = 4,
                NodeTypeId = RoundMainlineNodeTypeIds.RoundEnded,
                PlayerId = 1,
                ExecutionEffectId = roundEndId,
                Status = EffectNodeStatus.Blocked
            };

            rt.EffectNodes.AddRange(new[] { ownerNode, cleanupChild, opNode, roundEndNode, resetNode, depRoot, depBody });
            rt.MainNodes.AddRange(new[] { cleanMain, cleanMain2, roundEndMain });
            rt.Blockers.AddRange(new[]
            {
                new EffectBlockerRuntimeState
                {
                    BlockerId = "b_owner_child",
                    OwnerEffectId = ownerId,
                    TargetEffectId = childId,
                    BlockerKind = "child",
                    Reason = "child_cleanup"
                },
                new EffectBlockerRuntimeState
                {
                    BlockerId = "b_round_end_reset",
                    OwnerEffectId = roundEndId,
                    TargetEffectId = resetId,
                    BlockerKind = "child",
                    Reason = "child_round_end_reset"
                },
                new EffectBlockerRuntimeState
                {
                    BlockerId = "b_dep_root_body",
                    OwnerEffectId = depRootId,
                    TargetEffectId = depBodyId,
                    BlockerKind = "child",
                    Reason = "child_dep_body"
                }
            });
            rt.ActiveSettlementWindowId = ownerNode.SettlementWindow.Context.Id;
            rt.InfluenceDepartures.Add(new InfluenceDepartureRecord
            {
                ProtocolVersion = 1,
                OperationIndex = 0,
                DepartureId = departureId,
                SourceEffectId = opId,
                ItemId = markerItem.ItemId,
                CauseKind = "remove",
                OriginalSupplyZoneId = markerItem.OriginalSupplyZoneId,
                OriginalSubject = new YC.Domain.Items.ItemSubjectRef { Kind = YC.Domain.Items.ItemSubjectKind.Player, PlayerId = 2 },
                OriginalPosition = new YC.Domain.Items.ItemPositionRef { ZoneId = boardZone.ZoneId, SlotId = "loc:0" },
                CustodyRootId = opId,
                CustodyZoneId = boardZone.ZoneId,
                Status = "returned",
                DestinationZoneId = markerItem.OriginalSupplyZoneId,
                EventIds = new List<string> { depEventId }
            });
            rt.RuleEvents.Add(new RuleEvent
            {
                EventId = depEventId,
                EventType = InfluenceEventTypeIds.InfluenceRemoved,
                SourceEffectId = opId,
                OwnerNodeId = opId,
                PlayerId = 1,
                Payload = ItemTransferEffectExecutor.Object(
                    "departureId", NormalizedValue.CreateString(departureId),
                    "eventProtocolVersion", NormalizedValue.CreateInteger(2))
            });
            rt.DispatchReceipts.Add(new DispatchReceipt
            {
                ReceiptId = "rec_dep_1",
                EventId = depEventId,
                SubscriptionId = subId,
                HandlerId = "handler.test.cleanup_dep",
                Succeeded = true,
                ActualAttachmentKind = EventResponseAttachmentKind.DeferredPlayerResponse,
                AttachedEffectIds = new List<string> { depRootId },
                DeferredResponseIds = new List<string> { depId }
            });
            rt.DeferredResponses.Add(new DeferredResponseState
            {
                ProtocolVersion = 1,
                Kind = "optional_effect",
                DeferredResponseId = depId,
                ResponseRootEffectId = depRootId,
                SourceOperationEffectId = opId,
                SourceEventId = depEventId,
                SourceEventIds = new List<string> { depEventId },
                SourceCardInstanceId = "card_test_1",
                AbilityId = "test.ability.dep",
                AnsweringPlayerId = 2,
                OriginMainOperationWindowId = "",
                MainWindowPlayerIdAtCreation = -1,
                IsBypass = false,
                RequiresProducerCompletion = true,
                SubscriptionId = subId,
                DefinitionVersion = "v1",
                HandlerHash = "h1",
                Status = DeferredResponseStatus.Pending,
                PendingBody = new List<EffectSpecRuntimeState> { EffectSpec.Create(waitBodyType, playerId: 2).ToRuntimeState() },
                VersionRef = new AbilityVersionRef { ContentPackHash = registry.ContentPackHash, ExecutorVersion = InfluenceDepartureProtocol.Version }
            });

            EffectNodeRuntimeState LiveNode(string id) => rt.EffectNodes.Single(n => n.EffectId == id);
            var exec1 = new EffectTreeExecutor(state, registry);
            var run1 = exec1.RunUntilQuiescent();
            AssertTrue(!run1.Faulted && rt.Status == EffectRuntimeStatus.Active,
                $"Expected Active runtime while deferred cleanup response pending, got status={rt.Status} fault={run1.FaultCode}:{rt.LastFaultMessage}");
            AssertTrue(LiveNode(childId).Status == EffectNodeStatus.Blocked,
                $"Expected cleanup child Blocked on deferred response, got {LiveNode(childId).Status}");
            AssertTrue(!LiveNode(ownerId).SettlementWindow.IsClosed, "Expected cleanup window to stay open while deferred response is pending");
            AssertTrue(rt.Blockers.Any(b => b.OwnerEffectId == childId && b.BlockerKind == "deferred_response_dependency" && !b.IsResolved),
                "Expected deferred_response_dependency blocker on cleanup child");
            AssertTrue(LiveNode(resetId).Status == EffectNodeStatus.Blocked,
                $"Expected UsageTracks.Reset Blocked on pending deferred response, got {LiveNode(resetId).Status}");
            AssertTrue(rt.Blockers.Any(b => b.OwnerEffectId == resetId && b.BlockerKind == "deferred_response_dependency" && !b.IsResolved),
                "Expected deferred_response_dependency blocker on UsageTracks.Reset");

            // 回答旁路响应后，cleanup child 与 UsageTracks.Reset 均应恢复并正常完成
            var openReq = rt.InteractionRequests.Single(r => r.Status == "open" && r.InteractionTypeId == "test.deferred.confirm");
            AssertTrue(exec1.TrySubmitInteraction(openReq.GetStableInteractionId(), 2, NormalizedValue.CreateBoolean(true), out string subErr),
                "Failed to answer deferred interaction: " + subErr);
            var run2 = exec1.RunUntilQuiescent();
            var liveChild = LiveNode(childId);
            var liveOwner = LiveNode(ownerId);
            var liveReset = LiveNode(resetId);
            AssertTrue(!run2.Faulted && (run2.Completed || (liveChild.Status == EffectNodeStatus.Completed && liveReset.Status == EffectNodeStatus.Completed)),
                $"Expected cleanup child and usage reset to complete after deferred answer, status={rt.Status} fault={run2.FaultCode}:{rt.LastFaultMessage} child={liveChild.Status} reset={liveReset.Status}");
            AssertTrue(liveChild.Status == EffectNodeStatus.Completed && liveOwner.SettlementWindow.IsClosed && liveReset.Status == EffectNodeStatus.Completed,
                $"Expected cleanupChild=Completed, windowClosed=true, resetNode=Completed, got child={liveChild.Status} closed={liveOwner.SettlementWindow.IsClosed} reset={liveReset.Status}");
        }

        private static void TestSecondPassAuditRegressions()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var analyzer = new EffectSpecValuationAnalyzer();
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());

            // 1. VirtualSupplyRemaining 隔离：跳过条件式与互斥 Choice 不串扰兄弟放置节点
            var sup1View = new GameStateView
            {
                GameId = "self-test-supply-branch",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 3,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 1, Resources = new ResourceSet() }
                }
            };
            var placeSpec = EffectSpec.Create(InfluenceEffectTypeIds.PlaceInfluence, ItemTransferEffectExecutor.Object(
                "executingPlayer", NormalizedValue.CreateStableReference("player", "1"),
                "count", NormalizedValue.CreateInteger(1)), 1);
            var unpayableLeft = EffectSpec.Create(ResourceEffectTypeIds.Pay, ItemTransferEffectExecutor.Object(
                "executingPlayer", NormalizedValue.CreateStableReference("player", "1"),
                "resourceType", NormalizedValue.CreateString("Originium"),
                "amount", NormalizedValue.CreateInteger(10)), 1);
            var skippedCond = EffectSpec.Create(EffectTypeIds.Condition, ItemTransferEffectExecutor.Object(
                "executingPlayer", NormalizedValue.CreateStableReference("player", "1"),
                "allowDecline", NormalizedValue.CreateBoolean(true)), 1);
            skippedCond.AllowDecline = true;
            skippedCond.NestedEffectGroups.Add(new List<EffectSpec> { unpayableLeft });
            skippedCond.NestedEffectGroups.Add(new List<EffectSpec> { placeSpec });

            var condPlusPlace = analyzer.AnalyzeSpecs(new List<EffectSpec> { skippedCond, placeSpec }, sup1View, 1, 3, vp);
            AssertTrue(condPlusPlace.SelfDelta.PlaceInfluenceCount == 1,
                $"Skipped optional Condition must preserve VirtualSupplyRemaining for sibling PlaceInfluence, got {condPlusPlace.SelfDelta.PlaceInfluenceCount}");

            var choiceSpec = EffectSpec.Create(LuaDomainEffectTypeIds.Choice, ItemTransferEffectExecutor.Object(
                "minSelections", NormalizedValue.CreateInteger(1),
                "maxSelections", NormalizedValue.CreateInteger(1)), 1);
            choiceSpec.NestedEffectGroups.Add(new List<EffectSpec> { placeSpec });
            choiceSpec.NestedEffectGroups.Add(new List<EffectSpec> { placeSpec });

            var choiceSup1 = analyzer.AnalyzeSpecs(new List<EffectSpec> { choiceSpec, placeSpec }, sup1View, 1, 3, vp);
            AssertTrue(choiceSup1.SelfDelta.PlaceInfluenceCount == 1,
                $"Mutually exclusive Choice at supply=1 should consume 1 total supply, got {choiceSup1.SelfDelta.PlaceInfluenceCount}");

            var sup2View = new GameStateView
            {
                GameId = "self-test-supply-branch-2",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 3,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 2, Resources = new ResourceSet() }
                }
            };
            var choiceSup2 = analyzer.AnalyzeSpecs(new List<EffectSpec> { choiceSpec, placeSpec }, sup2View, 1, 3, vp);
            AssertTrue(choiceSup2.SelfDelta.PlaceInfluenceCount == 2,
                $"Mutually exclusive Choice at supply=2 plus sibling should allow 2 placements (1+1), got {choiceSup2.SelfDelta.PlaceInfluenceCount}");

            // 2. DIY 设施/城市样式解析 & 9 格满盘叠放样式评估
            var diyFacDef = new YC.Domain.Facilities.FacilityCardDefinition
            {
                FacilityId = "diy_fac_blue_test",
                Color = "blue",
                Score = 3,
                ResourceCost = new ResourceSet { Originium = 1 }
            };
            var diyOtherDef = new YC.Domain.Facilities.FacilityCardDefinition
            {
                FacilityId = "diy_fac_red_test",
                Color = "red",
                Score = 1
            };
            var diyStyleDef = new YC.Domain.CityStyles.CityStyleDefinition
            {
                CityStyleId = "diy_style_row_blue",
                Score = 5,
                DeclarationRequirement = new YC.Domain.CityStyles.CityStyleRequirement
                {
                    RequiredFacilityCount = 2,
                    RequiredPatternCells = new List<YC.Domain.CityStyles.CityStylePatternCell>
                    {
                        new YC.Domain.CityStyles.CityStylePatternCell { RowOffset = 0, ColumnOffset = 0, AllowedFacilityColors = new List<string> { "blue" } },
                        new YC.Domain.CityStyles.CityStylePatternCell { RowOffset = 0, ColumnOffset = 1, AllowedFacilityColors = new List<string> { "blue" } }
                    }
                }
            };
            var diyDefs = new GameContentDefinitions
            {
                Facilities = new List<YC.Domain.Facilities.FacilityCardDefinition> { diyFacDef, diyOtherDef },
                CityStyles = new List<YC.Domain.CityStyles.CityStyleDefinition> { diyStyleDef }
            };
            var diyView = new GameStateView
            {
                GameId = "self-test-diy-style",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 5,
                Phase = GamePhase.ActionRound1,
                Decks = new PublicDeckStateView { PublicCityStyleSupplyIds = new List<string> { diyStyleDef.CityStyleId } },
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } },
                Map = new PublicMapStateView
                {
                    Facilities = Enumerable.Range(0, BuildFacilityService.CityBoardSlotCount).Select(slot => new FacilityPlacementView
                    {
                        PlayerId = 1,
                        FacilityCardId = slot == 0 ? diyFacDef.FacilityId : diyOtherDef.FacilityId,
                        CityBoardSlotIndex = slot
                    }).ToList()
                }
            };
            var styleEval = new OneStepCityStyleEvaluator(diyDefs).EvaluateBestSlotForFacility(diyView, 1, diyFacDef.FacilityId);
            AssertTrue(styleEval.ImmediateDeclarationReady && styleEval.BonusScore > 1.0,
                $"Expected full-board overlay + DIY content definitions to match style, got ready={styleEval.ImmediateDeclarationReady} bonus={styleEval.BonusScore}");

            // 3. facility.build.normal 限定 paymentMode = "gold" 时不应发射 :resources 候选
            var buildDefs = new GameContentDefinitions
            {
                Facilities = new List<YC.Domain.Facilities.FacilityCardDefinition>
                {
                    new YC.Domain.Facilities.FacilityCardDefinition
                    {
                        FacilityId = diyFacDef.FacilityId,
                        Color = "blue",
                        Score = 3,
                        GoldVoucherCost = 2,
                        ResourceCost = new ResourceSet { Originium = 1 }
                    }
                }
            };
            var buildView = new GameStateView
            {
                GameId = "self-test-build-mode",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { Originium = 5, GoldVoucher = 5 } }
                },
                Effects = new List<EffectNodeView>
                {
                    new EffectNodeView
                    {
                        EffectId = "eff_build_gold_only",
                        EffectTypeId = FacilityEntryEffectTypeIds.Build,
                        PlayerId = 1,
                        NormalizedArguments = ItemTransferEffectExecutor.Object(
                            "paymentMode", NormalizedValue.CreateString("gold"),
                            "sourceKind", NormalizedValue.CreateString("supply"))
                    }
                },
                ItemZones = new ItemZoneStateView
                {
                    Items = new List<ItemInstanceState>
                    {
                        new ItemInstanceState { ItemId = "fac_inst_1", DefinitionId = diyFacDef.FacilityId, ZoneId = "z_fac_sup" }
                    }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_build_gold_only",
                        OwnerEffectId = "eff_build_gold_only",
                        Kind = FacilitySelectionEffectExecutor.NormalBuildInteractionType,
                        Status = "open",
                        AnsweringPlayerId = 1,
                        AllowDecline = true,
                        CandidateIds = new List<string> { "fac_inst_1" },
                        PromptParameters = ItemTransferEffectExecutor.Object("expectedSourceZoneId", NormalizedValue.CreateString("z_fac_sup"))
                    }
                }
            };
            var buildObs = BotObservationBuilder.Build(buildView, 1);
            var buildCands = new BotCandidateAdapter(mapQuery, buildDefs).EnumerateCandidates(buildObs);
            AssertTrue(buildCands.Any(c => c.CandidateId == "effect_build:fac_inst_1:gold") &&
                       !buildCands.Any(c => c.CandidateId == "effect_build:fac_inst_1:resources"),
                "Expected gold-only normal build to emit :gold and omit :resources");

            // 4. payment_confirmation canPay == false 时不能裁掉 decline 候选，应选中 decline
            var unpayableView = new GameStateView
            {
                GameId = "self-test-unpayable-pay",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } },
                Effects = new List<EffectNodeView>
                {
                    new EffectNodeView { EffectId = "eff_pay_unpayable", EffectTypeId = ResourceEffectTypeIds.Pay, PlayerId = 1 }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_pay_unpayable",
                        OwnerEffectId = "eff_pay_unpayable",
                        Kind = "effect.resource.payment_confirmation",
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        Status = "open",
                        AnsweringPlayerId = 1,
                        AllowDecline = true,
                        CandidateIds = new List<string> { "pay", "decline" },
                        PromptParameters = ItemTransferEffectExecutor.Object(
                            "sourceKind", NormalizedValue.CreateString("main_action"),
                            "canPay", NormalizedValue.CreateBoolean(false))
                    }
                }
            };
            var unpayObs = BotObservationBuilder.Build(unpayableView, 1);
            var unpayCands = new BotCandidateAdapter(mapQuery).EnumerateCandidates(unpayObs);
            var tactical = new TacticalDecisionService(mapQuery, ValueProfileFactory.CreateDefault(), new TacticalScoringOptions
            {
                EnableStrategicBonus = false,
                EnableRelationBonus = false
            });
            var unpayDecision = tactical.SelectDecision(unpayObs, unpayCands, null, null, null, new Random(1));
            AssertTrue(unpayDecision != null && unpayDecision.SelectedCandidateId != null && unpayDecision.SelectedCandidateId.Contains("decline"),
                $"Expected unpayable payment_confirmation to select decline, got {unpayDecision?.SelectedCandidateId}");
        }

        private static void TestValuationHardDefectsAndBoardHarvest()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise" },
                ExplicitSeed = 1001,
                GameId = "self-test-valuation-defects",
                FastMode = false,
                FullValidationMode = false
            });

            var registry = headless.EffectRegistry;
            var defs = headless.ActiveCatalog.ContentDefinitions;
            var mapQuery = headless.MapQuery;
            var analyzer = new EffectSpecValuationAnalyzer(mapQuery);
            var entFac = new EnterpriseAndFacilityValuationService(registry, analyzer);
            var inspector = new ContentCapabilityInspector(defs, registry, analyzer, entFac);
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var previewState = headless.Session.State;

            // Test A: T0 空钱包状态下 mountain 固有留牌估值显著高于 elysium，且单选与多选 setup.basic_character.discard 均不会弃掉 mountain
            var t0View = new GameStateView
            {
                GameId = "self-test-t0-discard",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 1,
                Phase = GamePhase.Setup,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 18, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 2, InfluenceSupply = 18, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 3, InfluenceSupply = 18, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 4, InfluenceSupply = 18, Resources = new ResourceSet() }
                },
                Map = new PublicMapStateView(),
                ItemZones = new ItemZoneStateView
                {
                    Items = new List<ItemInstanceState>
                    {
                        new ItemInstanceState { ItemId = "ch_mountain", DefinitionId = "mountain", ZoneId = "z_hand_1" },
                        new ItemInstanceState { ItemId = "ch_elysium", DefinitionId = "elysium", ZoneId = "z_hand_1" },
                        new ItemInstanceState { ItemId = "ch_texas", DefinitionId = "texas", ZoneId = "z_hand_1" },
                        new ItemInstanceState { ItemId = "ch_cannot", DefinitionId = "cannot", ZoneId = "z_hand_1" }
                    }
                }
            };

            double mountainVal = inspector.EstimateCharacterDefinitionValue(previewState, t0View, 1, "mountain", vp, null, checkCurrentAffordability: false);
            double elysiumVal = inspector.EstimateCharacterDefinitionValue(previewState, t0View, 1, "elysium", vp, null, checkCurrentAffordability: false);
            AssertTrue(mountainVal > 24.0 && mountainVal > elysiumVal + 5.0,
                $"Expected T0 mountain intrinsic value > 24 and >> elysium, got mountain={mountainVal:F2}, elysium={elysiumVal:F2}");

            t0View.Interactions.Add(new InteractionView
            {
                InteractionId = "req_discard_single",
                Kind = ExpansionSetupFlow.BasicCharacterInteraction,
                AnswerSchema = "candidate_ids",
                MinSelections = 1,
                MaxSelections = 1,
                Status = "open",
                AnsweringPlayerId = 1,
                CandidateIds = new List<string> { "ch_mountain", "ch_elysium" }
            });
            var adapter = new BotCandidateAdapter(mapQuery, defs, headless.ActiveCatalog.TextCatalog, registry);
            var tactical = new TacticalDecisionService(mapQuery, vp.Profile, new TacticalScoringOptions
            {
                EnableStrategicBonus = false,
                EnableRelationBonus = false
            });
            var singleObs = BotObservationBuilder.Build(t0View, 1);
            var singleDecision = tactical.SelectDecision(singleObs, adapter.EnumerateCandidates(singleObs), null, null, null, new Random(1));
            AssertTrue(singleDecision != null && singleDecision.SelectedCandidateId == "answer:ch_elysium",
                $"Single discard should discard elysium and keep mountain, got {singleDecision?.SelectedCandidateId}");

            t0View.Interactions[0] = new InteractionView
            {
                InteractionId = "req_discard_multi",
                Kind = ExpansionSetupFlow.BasicCharacterInteraction,
                AnswerSchema = "candidate_ids",
                MinSelections = 2,
                MaxSelections = 2,
                Status = "open",
                AnsweringPlayerId = 1,
                CandidateIds = new List<string> { "ch_mountain", "ch_elysium", "ch_texas", "ch_cannot" }
            };
            var multiObs = BotObservationBuilder.Build(t0View, 1);
            var multiDecision = tactical.SelectDecision(multiObs, adapter.EnumerateCandidates(multiObs), null, null, null, new Random(1));
            AssertTrue(multiDecision != null && !multiDecision.SelectedCandidateId.Contains("ch_mountain"),
                $"Multi discard should not discard mountain, got {multiDecision?.SelectedCandidateId}");

            // Test B1: 企业特效条件确认溯源（含 UpgradeThenActivateTypeId + Event payload）
            var traceView = new GameStateView
            {
                GameId = "self-test-ent-trace",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, Score = 5, InfluenceSupply = 15, CityLocationId = "L1", Resources = new ResourceSet { Originium = 8 } }
                },
                Effects = new List<EffectNodeView>
                {
                    new EffectNodeView
                    {
                        EffectId = "eff_ent_parent",
                        EffectTypeId = YC.Domain.Enterprises.EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId,
                        PlayerId = 1
                    }
                },
                Events = new List<RuleEventView>
                {
                    new RuleEventView
                    {
                        EventId = StableIdFactory.Create("event", "eff_ent_parent", "special_activated"),
                        EventType = "EnterpriseSpecialEffectActivated",
                        PlayerId = 1,
                        TargetEntityId = "ent_hyde",
                        Payload = ItemTransferEffectExecutor.Object(
                            "specialId", NormalizedValue.CreateString("enterprise.hyde_brothers.level_2.special"))
                    }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_ent_cond",
                        OwnerEffectId = "eff_ent_parent",
                        Kind = "action.decline_effect",
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        Status = "open",
                        AnsweringPlayerId = 1,
                        AllowDecline = true,
                        CandidateIds = new List<string> { "continue", "decline" }
                    }
                }
            };
            bool resolvedTrace = analyzer.TryAnalyzeOpenRequest(registry, previewState, traceView, traceView.Interactions[0], 1, 4, vp, out var traceSum);
            AssertTrue(resolvedTrace && traceSum != null && traceSum.CoverageLevel == ValuationCoverageLevel.Full && traceSum.SelfDelta.GoldVoucher == 15,
                $"Expected Hyde L2 Condition trace to resolve +15 GoldVoucher, got resolved={resolvedTrace} gold={traceSum?.SelfDelta?.GoldVoucher}");

            // Test B2: 第二层实际采集收益判断 & 雷姆必拓 L4 降级选 / 雷神工业 L3 买不起降级选
            var sampleLoc = mapQuery.Map.Locations.First(l => l.LocationId != "L1");
            var supplyFacIds = defs.Facilities.Take(4).Select(f => f.FacilityId).ToList();
            var poorView = new GameStateView
            {
                GameId = "self-test-rim-poor",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView
                    {
                        PlayerId = 1,
                        Score = 5,
                        InfluenceSupply = 15,
                        CityLocationId = sampleLoc.LocationId,
                        Resources = new ResourceSet { OriginiumShard = 2, GoldVoucher = 0 }
                    }
                },
                Map = new PublicMapStateView
                {
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView
                        {
                            LocationId = sampleLoc.LocationId,
                            ResourceType = ResourceType.Originium,
                            Amount = 1
                        }
                    }
                },
                Decks = new PublicDeckStateView { PublicFacilitySupplyIds = new List<string>(supplyFacIds) },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_rim_choice_poor",
                        Kind = "enterprise.special",
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        Status = "open",
                        AnsweringPlayerId = 1,
                        CandidateIds = new List<string> { "c_l1", "c_l4" },
                        PromptParameters = ItemTransferEffectExecutor.Object(
                            "candidateSpecialIds", NormalizedValue.CreateArray(new List<NormalizedValue>
                            {
                                NormalizedValue.CreateString("enterprise.rim_billiton.level_1.special"),
                                NormalizedValue.CreateString("enterprise.rim_billiton.level_4.special")
                            }))
                    }
                }
            };
            var poorObs = BotObservationBuilder.Build(poorView, 1);
            var poorDec = tactical.SelectDecision(poorObs, adapter.EnumerateCandidates(poorObs), null, null, null, new Random(1));
            AssertTrue(poorDec != null && poorDec.SelectedCandidateId == "answer:c_l1",
                $"Poor harvest board should downgrade rim_billiton from L4 to L1, got {poorDec?.SelectedCandidateId}");

            var richView = new GameStateView
            {
                GameId = "self-test-rim-rich",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView
                    {
                        PlayerId = 1,
                        Score = 5,
                        InfluenceSupply = 15,
                        CityLocationId = sampleLoc.LocationId,
                        Resources = new ResourceSet { Originium = 4, OriginiumShard = 2, GoldVoucher = 0 }
                    }
                },
                Map = new PublicMapStateView
                {
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView
                        {
                            LocationId = sampleLoc.LocationId,
                            ResourceType = ResourceType.PureOriginium,
                            Amount = 2
                        }
                    }
                },
                Decks = new PublicDeckStateView { PublicFacilitySupplyIds = new List<string>(supplyFacIds) },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_rim_choice_rich",
                        Kind = "enterprise.special",
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        Status = "open",
                        AnsweringPlayerId = 1,
                        CandidateIds = new List<string> { "c_l1", "c_l4" },
                        PromptParameters = ItemTransferEffectExecutor.Object(
                            "candidateSpecialIds", NormalizedValue.CreateArray(new List<NormalizedValue>
                            {
                                NormalizedValue.CreateString("enterprise.rim_billiton.level_1.special"),
                                NormalizedValue.CreateString("enterprise.rim_billiton.level_4.special")
                            }))
                    }
                }
            };
            var richObs = BotObservationBuilder.Build(richView, 1);
            var richDec = tactical.SelectDecision(richObs, adapter.EnumerateCandidates(richObs), null, null, null, new Random(1));
            AssertTrue(richDec != null && richDec.SelectedCandidateId == "answer:c_l4",
                $"Rich 2-PureOriginium harvest board should prefer rim_billiton L4, got {richDec?.SelectedCandidateId}");

            // Test B3: Raythean L3 (Pay 2 OriginiumShard -> Build auto) 扣完 2 源岩后买不起任何供应区设施，应降级选 L1 (+3 Iron)
            var rayView = new GameStateView
            {
                GameId = "self-test-ray-downgrade",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView
                    {
                        PlayerId = 1,
                        Score = 5,
                        InfluenceSupply = 15,
                        CityLocationId = sampleLoc.LocationId,
                        Resources = new ResourceSet { OriginiumShard = 2, Originium = 0, Iron = 0, PureOriginium = 0, GoldVoucher = 0 }
                    }
                },
                Map = new PublicMapStateView(),
                Decks = new PublicDeckStateView { PublicFacilitySupplyIds = new List<string>(supplyFacIds) },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_ray_choice",
                        Kind = "enterprise.special",
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        Status = "open",
                        AnsweringPlayerId = 1,
                        CandidateIds = new List<string> { "c_ray1", "c_ray3" },
                        PromptParameters = ItemTransferEffectExecutor.Object(
                            "candidateSpecialIds", NormalizedValue.CreateArray(new List<NormalizedValue>
                            {
                                NormalizedValue.CreateString("enterprise.raythean.level_1.special"),
                                NormalizedValue.CreateString("enterprise.raythean.level_3.special")
                            }))
                    }
                }
            };
            var rayObs = BotObservationBuilder.Build(rayView, 1);
            var rayDec = tactical.SelectDecision(rayObs, adapter.EnumerateCandidates(rayObs), null, null, null, new Random(1));
            AssertTrue(rayDec != null && rayDec.SelectedCandidateId == "answer:c_ray1",
                $"Raythean with only 2 OriginiumShard cannot afford facility after paying 2 shards and should pick L1, got {rayDec?.SelectedCandidateId}");

            // Test C: 复合动力系统 EffectCompleted 续接预览 + 军工区未定落点空间估值
            AssertTrue(registry.TryPreviewAbilityActionSpecs(
                    previewState,
                    new AbilitySourceRef { AbilityId = "city_styles.composite", DefinitionId = "city_style_composite_power_system", AuthorizedPlayerId = 1 },
                    "special_action.city_style.composite_power_system",
                    null, out _, out var compBody, out _),
                "Failed to preview composite_power_system body specs");
            var compSum = analyzer.AnalyzeSpecs(compBody, richView, 1, 4, vp, effectRegistry: registry, previewState: previewState, preserveDirectConditionNetValue: true);
            AssertTrue(compSum.CoverageLevel == ValuationCoverageLevel.Full && compSum.SelfDelta.PlaceInfluenceCount >= 2 && compSum.UnboundCityMoveCount == 1,
                $"Expected composite_power_system continuation to resolve full coverage + route placement (>=2 total placements), got cov={compSum.CoverageLevel} place={compSum.SelfDelta.PlaceInfluenceCount} move={compSum.UnboundCityMoveCount}");

            var spatial = new SpatialValuationService(mapQuery);
            var compObs = BotObservationBuilder.Build(richView, 1);
            var compAbilityCand = new BotCandidate
            {
                CandidateId = "ability:composite",
                Category = "ability_action",
                EffectSummary = compSum
            };
            var compDeclineContinueCand = new BotCandidate
            {
                CandidateId = "answer:continue",
                Category = "interaction.action.decline_effect",
                RequestKind = "action.decline_effect",
                TargetId = "continue",
                EffectSummary = compSum
            };
            var compConfirmAcceptCand = new BotCandidate
            {
                CandidateId = "accept:req_comp",
                Category = "interaction.accept",
                RequestKind = "effect.condition.confirm",
                EffectSummary = compSum
            };
            double compAbSpatial = spatial.EvaluateCandidateSpatialDelta(compObs, compAbilityCand, vp);
            double compContSpatial = spatial.EvaluateCandidateSpatialDelta(compObs, compDeclineContinueCand, vp);
            double compAccSpatial = spatial.EvaluateCandidateSpatialDelta(compObs, compConfirmAcceptCand, vp);
            AssertTrue(compAbSpatial > 0.0 && Math.Abs(compContSpatial - compAbSpatial) < 1e-6 && Math.Abs(compAccSpatial - compAbSpatial) < 1e-6,
                $"Expected composite_power_system confirm/continue spatial delta to match ability_action (>0), got ab={compAbSpatial:F2}, cont={compContSpatial:F2}, acc={compAccSpatial:F2}");

            var compPoorView = new GameStateView
            {
                GameId = "self-test-comp-poor",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView
                    {
                        PlayerId = 1,
                        Score = 5,
                        InfluenceSupply = 15,
                        CityLocationId = sampleLoc.LocationId,
                        Resources = new ResourceSet()
                    }
                },
                Map = new PublicMapStateView()
            };
            var compPoorSum = analyzer.AnalyzeSpecs(compBody, compPoorView, 1, 4, vp, effectRegistry: registry, previewState: previewState, preserveDirectConditionNetValue: true);
            var compPoorCand = new BotCandidate
            {
                CandidateId = "ability:composite_poor",
                Category = "ability_action",
                EffectSummary = compPoorSum
            };
            double compPoorTotal = tactical.ScoreCandidate(BotObservationBuilder.Build(compPoorView, 1), compPoorCand, null, null, null).FinalScore;
            AssertTrue(compPoorTotal < 0.0,
                $"Expected composite_power_system with empty wallet to score < 0, got {compPoorTotal:F2}");

            var milCand = new BotCandidate
            {
                CandidateId = "ability:military_2",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "ability_action",
                    ConsumesMainAction = true,
                    SelfDelta = new AssetDelta { PlaceInfluenceCount = 2 },
                    CoverageLevel = ValuationCoverageLevel.Full
                }
            };
            double milSpatial = spatial.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(richView, 1), milCand, vp);
            AssertTrue(milSpatial > 3.0, $"Expected unbound military 2-placement spatial bonus > 3.0, got {milSpatial:F2}");
        }

        private static void TestBonusActionOverflowAndPioneerOutpostPhysics()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 202612099,
                GameId = "self-test-bonus-overflow",
                FastMode = true,
                FullValidationMode = false
            });
            var registry = headless.EffectRegistry;
            var mapQuery = headless.MapQuery;
            var vp = new ValueProfileService();
            var analyzer = new EffectSpecValuationAnalyzer(mapQuery);
            var entFac = new EnterpriseAndFacilityValuationService(registry, analyzer);
            var tactical = new TacticalDecisionService(mapQuery, vp.Profile);
            var previewState = GameStateCloneService.DeepClone(headless.Session.State);
            if (previewState.ContentDefinitions == null) previewState.ContentDefinitions = headless.ActiveCatalog.ContentDefinitions;
            if (previewState.EffectRuntime == null) previewState.EffectRuntime = new EffectRuntimeState();

            var twoSlotLoc = mapQuery.Map.Locations.First(l => l.InfluenceSlotCount >= 2);

            // 1. 拓荒者据点：脚下无空位时不应计入 2 次放子；X=1 有 1 枚滞留扣分且不与移走重复加分
            var fullFootBody = new List<EffectSpec>
            {
                EffectSpec.Create(InfluenceEffectTypeIds.PlaceInfluence, ItemTransferEffectExecutor.Object(
                    "targetLocationId", NormalizedValue.CreateString(twoSlotLoc.LocationId)), 1),
                EffectSpec.Create(InfluenceEffectTypeIds.PlaceInfluence, ItemTransferEffectExecutor.Object(
                    "targetLocationId", NormalizedValue.CreateString(twoSlotLoc.LocationId)), 1),
                EffectSpec.Create(InfluenceEffectTypeIds.MoveInfluence, ItemTransferEffectExecutor.Object(
                    "subjectFilter", NormalizedValue.CreateString("self"),
                    "count", NormalizedValue.CreateInteger(1)), 1)
            };
            var fullFootView = new GameStateView
            {
                GameId = "st-pioneer-full",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 15, CityLocationId = twoSlotLoc.LocationId, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 2, Score = 5 }
                },
                Map = new PublicMapStateView
                {
                    Influences = Enumerable.Range(0, twoSlotLoc.InfluenceSlotCount)
                        .Select(i => new InfluencePlacementView
                        {
                            InfluenceId = "inf_opp_" + i,
                            PlayerId = 2,
                            LocationId = twoSlotLoc.LocationId
                        }).ToList()
                }
            };
            var fullFootSum = analyzer.AnalyzeSpecs(fullFootBody, fullFootView, 1, 4, vp, effectRegistry: registry, previewState: previewState);
            AssertTrue(fullFootSum.SelfDelta.PlaceInfluenceCount == 0 && fullFootSum.SelfDelta.MoveInfluenceCount == 0,
                $"Expected full-foot pioneer_outpost to place 0 and move 0 (no own inf on board), got place={fullFootSum.SelfDelta.PlaceInfluenceCount} move={fullFootSum.SelfDelta.MoveInfluenceCount}");

            var openFootView = new GameStateView
            {
                GameId = "st-pioneer-open",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 15, CityLocationId = twoSlotLoc.LocationId, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 2, Score = 5 }
                },
                Map = new PublicMapStateView()
            };
            var openOneMarkerSum = analyzer.AnalyzeSpecs(fullFootBody, openFootView, 1, 4, vp, effectRegistry: registry, previewState: previewState);
            double openOneVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(openOneMarkerSum, vp, openFootView, 1, 4);
            AssertTrue(openOneMarkerSum.SelfDelta.PlaceInfluenceCount == 2 && openOneMarkerSum.SelfDelta.MoveInfluenceCount == 0 && openOneVal < 15.0,
                $"Expected X=1 pioneer_outpost to rescue 1 move and discount 1 stranded token (<15), got place={openOneMarkerSum.SelfDelta.PlaceInfluenceCount}, move={openOneMarkerSum.SelfDelta.MoveInfluenceCount}, val={openOneVal:F2}");

            // 2. 核心商业区 1 换 1 包装不设 18 分封顶：裸建房打 48 分时核心商业区必须胜出
            var stratCtx = new StrategicContext
            {
                SeatPlayerId = 1,
                OverflowAction = new OverflowActionPlan { MarginalActionValue = 16.0, BestOverflowPurpose = "special_action.city_style.military_industrial_area" }
            };
            var commercialObs = BotObservationBuilder.Build(openFootView, 1);
            var buildCand = new BotCandidate
            {
                CandidateId = "build:fac_test:0",
                Category = "build_facility",
                CommandKind = GameCommandKind.BuildFacility,
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "build_facility",
                    ConsumesMainAction = true,
                    SelfDelta = new AssetDelta { Score = 3 },
                    MechanismScoreBonus = 10.0,
                    CoverageLevel = ValuationCoverageLevel.Full
                }
            };
            var commCand = new BotCandidate
            {
                CandidateId = "ability:commercial",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "ability_action",
                    ConsumesMainAction = true,
                    IncludesWholeActionBudget = true,
                    SelfDelta = new AssetDelta { GoldVoucher = 4, MainActionCount = 1 },
                    AllowedWrappedMainActions = new List<string> { "build", "explore", "move_city" },
                    CoverageLevel = ValuationCoverageLevel.Full
                }
            };
            var chosenComm = tactical.SelectDecision(commercialObs, new[] { buildCand, commCand }, stratCtx, null, null, new Random(1));
            AssertTrue(chosenComm != null && chosenComm.SelectedCandidateId == "ability:commercial",
                $"Expected core_commercial_area without 18pt cap to strictly beat 46pt build, got {chosenComm?.SelectedCandidateId}");

            // 3. 补动价值随 OverflowAction.MarginalActionValue 变化（雷神 L3）
            AssertTrue(registry.TryPreviewEnterpriseAbilitySpecs(previewState, 1, "ent_ray", "enterprise.raythean.level_3.special", out var ray3Specs) && ray3Specs.Count > 0,
                "Failed to preview enterprise.raythean.level_3.special");
            var ray3View = new GameStateView
            {
                GameId = "st-ray3",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView
                    {
                        PlayerId = 1,
                        Resources = new ResourceSet { OriginiumShard = 3, PureOriginium = 1, GoldVoucher = 20 }
                    }
                },
                Map = new PublicMapStateView(),
                Decks = new PublicDeckStateView
                {
                    PublicFacilitySupplyIds = headless.ActiveCatalog.ContentDefinitions.Facilities.Take(4).Select(f => f.FacilityId).ToList()
                }
            };
            var ray3Sum = analyzer.AnalyzeSpecs(ray3Specs, ray3View, 1, 4, vp, effectRegistry: registry, previewState: previewState, preserveDirectConditionNetValue: true);
            double vLow = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(ray3Sum, vp, ray3View, 1, 4, overflowActionValue: 8.0);
            double vHigh = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(ray3Sum, vp, ray3View, 1, 4, overflowActionValue: 16.0);
            AssertTrue(ray3Sum.ExtraActionCount >= 1 && vHigh - vLow >= 7.9,
                $"Expected raythean.level_3 extra action to track OverflowAction value (8->16 gives +8), got extra={ray3Sum.ExtraActionCount}, low={vLow:F2}, high={vHigh:F2}");

            // 4. 动员配套体系（空分支 + promptKey）正估值 + 莱茵生命科室板 Condition 兜底溯源
            var mobChoiceSpec = EffectSpec.Create(LuaDomainEffectTypeIds.Choice, ItemTransferEffectExecutor.Object(
                "player", NormalizedValue.CreateString("p1"),
                "promptKey", NormalizedValue.CreateString("effect.influence.replace.target")), 1);
            mobChoiceSpec.CompletionHandlerId = "city-styles.mobilization.after_target";
            var mobSum = analyzer.AnalyzeSpecs(new[] { mobChoiceSpec }, fullFootView, 1, 4, vp, effectRegistry: registry, previewState: previewState);
            AssertTrue(mobSum.SelfDelta.ReplaceInfluenceCount == 1,
                $"Expected mobilization_support_system with opponent influence on board to resolve ReplaceInfluenceCount=1, got {mobSum.SelfDelta.ReplaceInfluenceCount}");

            var deptReq = new InteractionView
            {
                InteractionId = "req_dept_eng5",
                Kind = "action.decline_effect",
                PromptKey = "core:condition.enterprise.department.engineering.level_5.reward",
                OwnerEffectId = "missing_owner_fallback",
                AnsweringPlayerId = 1
            };
            bool deptOk = analyzer.TryAnalyzeOpenRequest(registry, previewState, ray3View, deptReq, 1, 4, vp, out var deptSum);
            AssertTrue(deptOk && deptSum != null && deptSum.ExtraActionCount >= 1,
                $"Expected department engineering L5 condition to resolve via PromptKey with ExtraActionCount>=1, got ok={deptOk}, extra={deptSum?.ExtraActionCount}");
        }

        private static void TestPaymentSubstitutionAndD09CarrierT0Score()
        {
            string contentRoot = Program.ResolveContentRoot(new Dictionary<string, string>());
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 1001,
                GameId = "self-test-pay-sub-d09",
                FastMode = true,
                FullValidationMode = false
            });

            var vp = new ValueProfileService();
            var inspector = new ContentCapabilityInspector(
                headless.ActiveCatalog.ContentDefinitions,
                headless.EffectRegistry,
                new EffectSpecValuationAnalyzer(headless.MapQuery));
            var d09Feat = inspector.InspectEntrepreneur(
                headless.Session.State,
                headless.Session.ProjectFor(GameStateViewer.Player(1)),
                1,
                "entrepreneur.ability.D09",
                vp);
            AssertTrue(d09Feat.HasCarrierTokenEngine, "Expected D09 AllowedOperations carrier.load to mark HasCarrierTokenEngine=true.");

            var gaps = new List<string>();
            var t0Scores = new[] { "A01", "D09", "M13", "P09", "T09" }
                .ToDictionary(s => s, s => inspector.ScoreEntrepreneurT0Baseline(
                    headless.Session.State,
                    headless.Session.ProjectFor(GameStateViewer.Player(1)),
                    1,
                    "entrepreneur.ability." + s,
                    0,
                    vp,
                    gaps));
            double minScore = t0Scores.Values.Min();
            double d09Score = t0Scores["D09"];
            AssertTrue(d09Score > minScore + 0.5 && d09Score >= 33.0,
                $"Expected D09 T0 baseline score not to be strictly lowest; scores={string.Join(", ", t0Scores.Select(kv => $"{kv.Key}={kv.Value:F2}"))}");

            // 验证支付替代配比不再把被替代资源按负成本扣分
            var policy = new TacticalDecisionService(headless.MapQuery, ValueProfileFactory.CreateDefault(), new TacticalScoringOptions());
            var obs = new BotObservation
            {
                GameId = "sub-test",
                SeatPlayerId = 1,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                StateRevision = 10,
                View = headless.Session.ProjectFor(GameStateViewer.Player(1)),
                Self = new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { OriginiumShard = 1 } },
                PublicDefinitions = headless.ActiveCatalog.ContentDefinitions
            };
            var subReq = new InteractionView
            {
                InteractionId = "int_sub_test",
                OwnerEffectId = "missing_owner",
                Kind = ResourcePaymentSubstitutionEffectExecutor.InteractionTypeId,
                AnswerSchema = ResourcePaymentSubstitutionEffectExecutor.AnswerSchema,
                AnsweringPlayerId = 1,
                MinSelections = 0,
                MaxSelections = 1,
                AllowDecline = true,
                StateRevision = 10,
                CandidateIds = new List<string> { "Originium", "OriginiumShard", "Iron" },
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "minAmount", NormalizedValue.CreateInteger(0),
                    "maxAmount", NormalizedValue.CreateInteger(2),
                    "rowMaximums", ItemTransferEffectExecutor.Object(
                        "Originium", NormalizedValue.CreateInteger(0),
                        "OriginiumShard", NormalizedValue.CreateInteger(2),
                        "Iron", NormalizedValue.CreateInteger(0)))
            };
            obs.OpenRequests.Add(subReq);
            var adapter = new BotCandidateAdapter(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            var cands = adapter.EnumerateCandidates(obs, valueProfileService: vp);
            var allocZero = cands.FirstOrDefault(c => c.CandidateId == "alloc:Originium=0,OriginiumShard=0,Iron=0");
            var allocTwo = cands.FirstOrDefault(c => c.CandidateId == "alloc:Originium=0,OriginiumShard=2,Iron=0");
            AssertTrue(allocZero != null && allocTwo != null, "Expected both 0 and 2 substitution allocations to be enumerated.");
            AssertTrue(allocTwo.EffectSummary.SelfDelta.OriginiumShard == 2,
                $"Expected substitution allocTwo SelfDelta.OriginiumShard=+2, got {allocTwo.EffectSummary.SelfDelta.OriginiumShard}");
            var chosen = policy.SelectDecision(obs, cands, null, null, null, new Random(1));
            AssertTrue(chosen.SelectedCandidateId == "alloc:Originium=0,OriginiumShard=2,Iron=0",
                $"Expected substitution to pick non-zero Shard=2 over 0/decline, got {chosen.SelectedCandidateId}");

            // 验证当 View.PreparedActionPayments 暴露缺 1 源石、铁已足够时，优先覆盖真实缺口 Originium=1 而非单价更高的 Iron=1
            var deficitObs = new BotObservation
            {
                GameId = "sub-deficit-test",
                SeatPlayerId = 1,
                Round = 6,
                Phase = GamePhase.ActionRound1,
                StateRevision = 20,
                View = headless.Session.ProjectFor(GameStateViewer.Player(1)),
                Self = new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { Originium = 2, Iron = 2 } },
                PublicDefinitions = headless.ActiveCatalog.ContentDefinitions
            };
            deficitObs.View.PreparedActionPayments.Add(new PreparedActionPaymentView
            {
                PaymentId = "pay_build_node",
                PaymentOwnerEffectId = "pay_build_node",
                RemainingCost = new ResourceSet { Originium = 3, Iron = 2 },
                OriginalCost = new ResourceSet { Originium = 3, Iron = 2 }
            });
            deficitObs.OpenRequests.Add(new InteractionView
            {
                InteractionId = "int_sub_deficit_test",
                OwnerEffectId = "insert_node",
                Kind = ResourcePaymentSubstitutionEffectExecutor.InteractionTypeId,
                AnswerSchema = ResourcePaymentSubstitutionEffectExecutor.AnswerSchema,
                AnsweringPlayerId = 1,
                MinSelections = 0,
                MaxSelections = 1,
                AllowDecline = true,
                StateRevision = 20,
                CandidateIds = new List<string> { "Originium", "Iron" },
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "paymentId", NormalizedValue.CreateString("pay_build_node"),
                    "minAmount", NormalizedValue.CreateInteger(0),
                    "maxAmount", NormalizedValue.CreateInteger(1),
                    "rowMaximums", ItemTransferEffectExecutor.Object(
                        "Originium", NormalizedValue.CreateInteger(1),
                        "Iron", NormalizedValue.CreateInteger(1)))
            });
            var deficitCands = adapter.EnumerateCandidates(deficitObs, valueProfileService: vp);
            var deficitChosen = policy.SelectDecision(deficitObs, deficitCands, null, null, null, new Random(1));
            AssertTrue(deficitChosen.SelectedCandidateId == "alloc:Originium=1,Iron=0",
                $"Expected substitution to cover actual deficit Originium=1 over non-deficit Iron=1, got {deficitChosen.SelectedCandidateId}");

            // 验证当坏草稿引入玩家付不起的附加费（如 1 金券，而原有 Originium=3, Iron=2 可直接付起）时，必须选 0 撤回坏草稿而非重复选 Iron=1
            var badDraftObs = new BotObservation
            {
                GameId = "sub-bad-surcharge-draft-test",
                SeatPlayerId = 1,
                Round = 6,
                Phase = GamePhase.ActionRound1,
                StateRevision = 21,
                View = headless.Session.ProjectFor(GameStateViewer.Player(1)),
                Self = new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { Originium = 3, Iron = 2, GoldVoucher = 0 } },
                PublicDefinitions = headless.ActiveCatalog.ContentDefinitions
            };
            badDraftObs.View.PreparedActionPayments.Add(new PreparedActionPaymentView
            {
                PaymentId = "pay_surcharge_node",
                PaymentOwnerEffectId = "pay_surcharge_node",
                RemainingCost = new ResourceSet { Originium = 3, Iron = 1, GoldVoucher = 1 },
                OriginalCost = new ResourceSet { Originium = 3, Iron = 2 }
            });
            badDraftObs.OpenRequests.Add(new InteractionView
            {
                InteractionId = "int_sub_surcharge_test",
                OwnerEffectId = "insert_surcharge_node",
                Kind = ResourcePaymentSubstitutionEffectExecutor.InteractionTypeId,
                AnswerSchema = ResourcePaymentSubstitutionEffectExecutor.AnswerSchema,
                AnsweringPlayerId = 1,
                MinSelections = 0,
                MaxSelections = 1,
                AllowDecline = true,
                StateRevision = 21,
                CandidateIds = new List<string> { "Originium", "Iron" },
                PromptParameters = ItemTransferEffectExecutor.Object(
                    "paymentId", NormalizedValue.CreateString("pay_surcharge_node"),
                    "minAmount", NormalizedValue.CreateInteger(0),
                    "maxAmount", NormalizedValue.CreateInteger(1),
                    "rowMaximums", ItemTransferEffectExecutor.Object(
                        "Originium", NormalizedValue.CreateInteger(1),
                        "Iron", NormalizedValue.CreateInteger(1)))
            });
            var badDraftCands = adapter.EnumerateCandidates(badDraftObs, valueProfileService: vp);
            var badDraftChosen = policy.SelectDecision(badDraftObs, badDraftCands, null, null, null, new Random(1));
            AssertTrue(badDraftChosen.SelectedCandidateId == "alloc:Originium=0,Iron=0",
                $"Expected substitution to withdraw unaffordable-surcharge draft via alloc=0 over Iron=1, got {badDraftChosen.SelectedCandidateId}");
        }

        private static void TestRhodesOfficeSingleUpgradableEnterprise()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 1001,
                GameId = "self-test-rhodes-office",
                FastMode = true,
                FullValidationMode = false
            });

            var coord = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            var seatPolicy = new TacticalDecisionService(headless.MapQuery, ValueProfileFactory.CreateDefault(), new TacticalScoringOptions());
            for (int p = 1; p <= 4; p++)
                coord.RegisterBotSeat(p, seatPolicy, 1001 * 31 + p, headless.Session.State.GameId);
            for (int step = 0; step < 200 && headless.Session.State.Phase != GamePhase.ActionRound1; step++)
            {
                bool moved = false;
                for (int p = 1; p <= 4 && headless.Session.State.Phase != GamePhase.ActionRound1; p++)
                {
                    if (coord.TryStepSingleSeat(headless.Session, p, out _, out var stepOutcome) && stepOutcome?.Accepted == true)
                        moved = true;
                }
                if (!moved) break;
            }
            AssertTrue(headless.Session.State.Phase == GamePhase.ActionRound1,
                $"Expected session to reach ActionRound1, got {headless.Session.State.Phase}");

            var state = GameStateCloneService.DeepClone(headless.Session.State);
            if (state.ContentDefinitions == null) state.ContentDefinitions = headless.ActiveCatalog.ContentDefinitions;
            if (state.EffectRuntime == null) state.EffectRuntime = new EffectRuntimeState();
            var registry = headless.EffectRegistry;

            var displayZoneIds = state.ItemZones.Zones
                .Where(z => z.TemplateId == "core.zone.enterprise_display")
                .Select(z => z.ZoneId)
                .ToHashSet(StringComparer.Ordinal);
            var enterprises = state.ItemZones.Items
                .Where(i => displayZoneIds.Contains(i.ZoneId) && string.Equals(i.TypeId, "core.board_card", StringComparison.Ordinal))
                .ToList();
            AssertTrue(enterprises.Count >= 2, $"Expected at least 2 enterprises on display, got {enterprises.Count}");

            var p1Markers = enterprises
                .Select(ent =>
                {
                    var track = state.ItemZones.Zones.Single(z => z.ParentId == ent.ItemId && z.LocalZoneId == "cooperation_1");
                    return (Enterprise: ent, Marker: state.ItemZones.Items.Single(m => m.ZoneId == track.ZoneId));
                })
                .ToList();
            foreach (var entry in p1Markers) entry.Marker.SlotId = "level_0";

            foreach (string facId in new[]
            {
                "infected.facility.rhodes_office_blue",
                "infected.facility.rhodes_office_red",
                "infected.facility.rhodes_office_yellow"
            })
            {
                // 情况 A: >=2 家未满级 -> 提供 upgrade_two 且 count = 2
                state.EffectRuntime.StateRevision++;
                AssertTrue(registry.TryPreviewFacilityEntrySpecs(state, 1, facId, out var specsMulti) && specsMulti.Count == 1,
                    $"Expected single choice spec for {facId} when >=2 enterprises upgradable");
                var choiceMulti = specsMulti[0];
                AssertTrue(choiceMulti.EffectTypeId == LuaDomainEffectTypeIds.Choice && choiceMulti.NestedEffectGroups.Count == 2,
                    $"Expected 2 choice branches for {facId} when >=2 enterprises upgradable, got {choiceMulti.NestedEffectGroups.Count}");
                var upMulti = choiceMulti.NestedEffectGroups[1].Single();
                AssertTrue(upMulti.EffectTypeId == EnterpriseDistinctUpgradeFlow.TypeId &&
                           ItemTransferEffectExecutor.Number(upMulti.NormalizedArguments, "count") == 2,
                    $"Expected count=2 on {facId} when >=2 upgradable, got {upMulti.EffectTypeId}");
            }

            // 情况 B: 仅 1 家未满级 -> 仍提供 upgrade_two 且 count = 1，执行完升级该企业 1 级且不失败
            for (int i = 0; i < p1Markers.Count - 1; i++) p1Markers[i].Marker.SlotId = "level_5";
            var lastTarget = p1Markers[p1Markers.Count - 1];
            lastTarget.Marker.SlotId = "level_2";
            state.EffectRuntime.StateRevision++;

            foreach (string facId in new[]
            {
                "infected.facility.rhodes_office_blue",
                "infected.facility.rhodes_office_red",
                "infected.facility.rhodes_office_yellow"
            })
            {
                AssertTrue(registry.TryPreviewFacilityEntrySpecs(state, 1, facId, out var specsSingle) && specsSingle.Count == 1,
                    $"Expected single choice spec for {facId} when 1 enterprise upgradable");
                var choiceSingle = specsSingle[0];
                AssertTrue(choiceSingle.NestedEffectGroups.Count == 2,
                    $"Expected upgrade_two branch to remain available when 1 enterprise upgradable ({facId}), got {choiceSingle.NestedEffectGroups.Count}");
                var upSingle = choiceSingle.NestedEffectGroups[1].Single();
                AssertTrue(upSingle.EffectTypeId == EnterpriseDistinctUpgradeFlow.TypeId &&
                           ItemTransferEffectExecutor.Number(upSingle.NormalizedArguments, "count") == 1,
                    $"Expected count=1 when only 1 enterprise upgradable ({facId}), got {ItemTransferEffectExecutor.Number(upSingle.NormalizedArguments, "count")}");
            }

            // 执行仅 1 家未满级分支，验证 EnterpriseDistinctUpgradeFlow(count=1) 正常完成且不报错
            AssertTrue(registry.TryPreviewFacilityEntrySpecs(state, 1, "infected.facility.rhodes_office_blue", out var execSpecs),
                "Expected preview specs for rhodes_office_blue");
            var execState = GameStateCloneService.DeepClone(headless.Session.State);
            if (execState.ContentDefinitions == null) execState.ContentDefinitions = headless.ActiveCatalog.ContentDefinitions;
            if (execState.EffectRuntime == null) execState.EffectRuntime = new EffectRuntimeState();
            foreach (var ent in enterprises)
            {
                var track = execState.ItemZones.Zones.Single(z => z.ParentId == ent.ItemId && z.LocalZoneId == "cooperation_1");
                var marker = execState.ItemZones.Items.Single(m => m.ZoneId == track.ZoneId);
                marker.SlotId = ent.ItemId == lastTarget.Enterprise.ItemId ? "level_2" : "level_5";
            }
            var engine = new EffectTreeExecutor(execState, registry);
            string rootId = engine.CreateRoot(execSpecs[0].NestedEffectGroups[1].Single());
            var report1 = engine.RunUntilQuiescent();
            AssertTrue(!report1.Faulted, $"Unexpected fault starting single-enterprise distinct upgrade: {execState.EffectRuntime.LastFaultMessage}");
            var openReq = execState.EffectRuntime.InteractionRequests.LastOrDefault(r => r.Status == "open");
            AssertTrue(openReq != null && openReq.InteractionTypeId == "enterprise.upgrade" &&
                       openReq.CandidateIds.Count == 1 && openReq.CandidateIds[0] == lastTarget.Enterprise.ItemId,
                $"Expected open enterprise.upgrade request with single candidate {lastTarget.Enterprise.ItemId}");
            AssertTrue(engine.TrySubmitInteraction(openReq.GetStableInteractionId(), 1, NormalizedValue.CreateString(lastTarget.Enterprise.ItemId), out string err),
                $"Failed to submit single enterprise upgrade choice: {err}");
            var report2 = engine.RunUntilQuiescent();
            for (int guard = 0; guard < 8 && !report2.Faulted; guard++)
            {
                if (engine.GetNode(rootId).Status == EffectNodeStatus.Completed) break;
                var followReq = execState.EffectRuntime.InteractionRequests
                    .LastOrDefault(r => r.Status == "open" &&
                                        r.StateRevision == execState.EffectRuntime.StateRevision &&
                                        !r.Kind.StartsWith(InteractionRequest.MainlineCompletionInteractionPrefix, StringComparison.Ordinal));
                if (followReq == null) break;
                string ans = followReq.CandidateIds != null && followReq.CandidateIds.Count > 0 ? followReq.CandidateIds[0] : "accept";
                AssertTrue(engine.TrySubmitInteraction(followReq.GetStableInteractionId(), followReq.AnsweringPlayerId, NormalizedValue.CreateString(ans), out string followErr),
                    $"Failed to submit follow-up interaction: {followErr}");
                report2 = engine.RunUntilQuiescent();
            }
            AssertTrue(!report2.Faulted, $"Unexpected fault finishing single-enterprise distinct upgrade: {execState.EffectRuntime.LastFaultMessage}");
            var rootNode = engine.GetNode(rootId);
            AssertTrue(rootNode.Status == EffectNodeStatus.Completed,
                $"Expected single-enterprise upgrade node Completed, got {rootNode.Status} ({rootNode.FailureReason})");
            var entQuery = new EnterpriseStateQuery(registry.EnterpriseDefinitions);
            AssertTrue(entQuery.GetLevel(execState, 1, lastTarget.Enterprise.ItemId) == 3,
                $"Expected target enterprise level 2 -> 3, got {entQuery.GetLevel(execState, 1, lastTarget.Enterprise.ItemId)}");

            // 情况 C: 0 家未满级 -> 不再提供 upgrade_two 分支
            lastTarget.Marker.SlotId = "level_5";
            state.EffectRuntime.StateRevision++;
            AssertTrue(registry.TryPreviewFacilityEntrySpecs(state, 1, "infected.facility.rhodes_office_blue", out var specsNone) && specsNone.Count == 1,
                "Expected single choice spec when 0 enterprises upgradable");
            AssertTrue(specsNone[0].NestedEffectGroups.Count == 1,
                $"Expected only dispatch branch when 0 enterprises upgradable, got {specsNone[0].NestedEffectGroups.Count}");
        }

        private static void TestStructuredValuationPreviewDiceAndContinuations()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 1001,
                GameId = "self-test-structured-preview",
                FastMode = true,
                FullValidationMode = false
            });

            var coord = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            var seatPolicy = new TacticalDecisionService(headless.MapQuery, ValueProfileFactory.CreateDefault(), new TacticalScoringOptions());
            for (int p = 1; p <= 4; p++)
                coord.RegisterBotSeat(p, seatPolicy, 1001 * 31 + p, headless.Session.State.GameId);
            for (int step = 0; step < 200 && headless.Session.State.Phase != GamePhase.ActionRound1; step++)
            {
                bool moved = false;
                for (int p = 1; p <= 4 && headless.Session.State.Phase != GamePhase.ActionRound1; p++)
                {
                    if (coord.TryStepSingleSeat(headless.Session, p, out _, out var stepOutcome) && stepOutcome?.Accepted == true)
                        moved = true;
                }
                if (!moved) break;
            }
            AssertTrue(headless.Session.State.Phase == GamePhase.ActionRound1,
                $"Expected ActionRound1, got {headless.Session.State.Phase}");

            var state = GameStateCloneService.DeepClone(headless.Session.State);
            if (state.ContentDefinitions == null) state.ContentDefinitions = headless.ActiveCatalog.ContentDefinitions;
            if (state.EffectRuntime == null) state.EffectRuntime = new EffectRuntimeState();
            var registry = headless.EffectRegistry;
            var analyzer = new EffectSpecValuationAnalyzer(headless.MapQuery);
            var vp = new ValueProfileService();

            var viewRich = headless.Session.ProjectFor(GameStateViewer.Player(1));
            viewRich.Round = 4;
            var selfRich = viewRich.Players.First(p => p.PlayerId == 1);
            selfRich.InfluenceSupply = 10;
            selfRich.Resources = new ResourceSet { Originium = 2, OriginiumShard = 2, Iron = 2, PureOriginium = 1, GoldVoucher = 20 };

            // 1. 刻俄柏计谋（RollDice + WithContext）精确期望估值与库存敏感性
            AssertTrue(registry.TryPreviewStructuredValuation(state, 1, "infected.character.ceobe.tactic", out var ceobeNode),
                "Expected structured valuation preview for infected.character.ceobe.tactic");
            AssertTrue(ceobeNode.Mode == ValuationPreviewModes.WeightedAverage && ceobeNode.Branches.Count == 3,
                $"Expected Ceobe preview to be weighted_average with 3 branches, got mode={ceobeNode.Mode}, count={ceobeNode.Branches.Count}");

            var ceobeRollSpec = EffectSpec.Create(LuaDomainEffectTypeIds.RollDice, ItemTransferEffectExecutor.Object(
                "apiVersion", NormalizedValue.CreateInteger(1),
                "player", NormalizedValue.CreateString("p1"),
                "count", NormalizedValue.CreateInteger(1),
                "sides", NormalizedValue.CreateInteger(6)), 1);
            ceobeRollSpec.CompletionHandlerId = "content.infected.character.ceobe.tactic.completed";
            ceobeRollSpec.ContinuationContext = ItemTransferEffectExecutor.Object("stage", NormalizedValue.CreateString("rolled"));
            var ceobeSum = analyzer.AnalyzeSpecs(new[] { ceobeRollSpec }, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(ceobeSum.CoverageLevel == ValuationCoverageLevel.Full &&
                       !ceobeSum.CoverageGaps.Contains("dice_roll") &&
                       !ceobeSum.CoverageGaps.Any(g => g.StartsWith("completion_handler:", StringComparison.Ordinal)),
                $"Expected Ceobe RollDice to be Full coverage without dice_roll/completion_handler gaps, got level={ceobeSum.CoverageLevel}, gaps=[{string.Join(",", ceobeSum.CoverageGaps)}]");

            double ceobeActualNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(ceobeSum, vp, viewRich, 1, 4);
            double ceobeBranchMean = 0.0;
            foreach (var br in ceobeNode.Branches)
            {
                var bSum = analyzer.AnalyzePreviewNode(br, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
                ceobeBranchMean += EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(bSum, vp, viewRich, 1, 4);
            }
            ceobeBranchMean /= 3.0;
            AssertTrue(Math.Abs(ceobeActualNet - ceobeBranchMean) < 1e-6,
                $"Expected Ceobe weighted expected value {ceobeBranchMean:F6}, got {ceobeActualNet:F6}");

            var viewNoSupply = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(viewRich));
            viewNoSupply.Players.First(p => p.PlayerId == 1).InfluenceSupply = 0;
            var ceobeNoSupSum = analyzer.AnalyzeSpecs(new[] { ceobeRollSpec }, viewNoSupply, 1, 4, vp, effectRegistry: registry, previewState: state);
            double ceobeNoSupNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(ceobeNoSupSum, vp, viewNoSupply, 1, 4);
            AssertTrue(ceobeNoSupNet < ceobeActualNet - 1.0,
                $"Expected Ceobe expected value to drop when InfluenceSupply=0 ({ceobeNoSupNet:F2} vs {ceobeActualNet:F2})");

            // 2. 蒂亚戈（tiago.lua）best_of_rolls / direct / adjacent 与纯配置 D01..D06 静态预览
            EffectSpec MakeTiagoRollSpec(int dice, bool adjacent, string mode)
            {
                var spec = EffectSpec.Create(LuaDomainEffectTypeIds.RollDice, ItemTransferEffectExecutor.Object(
                    "apiVersion", NormalizedValue.CreateInteger(1),
                    "player", NormalizedValue.CreateString("p1"),
                    "count", NormalizedValue.CreateInteger(1),
                    "sides", NormalizedValue.CreateInteger(6)), 1);
                spec.CompletionHandlerId = "entrepreneur.D09.investment.completed";
                spec.ContinuationContext = ItemTransferEffectExecutor.Object(
                    "stage", NormalizedValue.CreateString("rolled"),
                    "mode", NormalizedValue.CreateString(mode),
                    "parameters", ItemTransferEffectExecutor.Object(
                        "gold", NormalizedValue.CreateInteger(4),
                        "total", NormalizedValue.CreateInteger(0),
                        "dice", NormalizedValue.CreateInteger(dice),
                        "reputation", NormalizedValue.CreateInteger(1),
                        "exchange", NormalizedValue.CreateInteger(3),
                        "adjacent", NormalizedValue.CreateBoolean(adjacent),
                        "extra", NormalizedValue.CreateBoolean(false)));
                return spec;
            }

            var tiago2Sum = analyzer.AnalyzeSpecs(new[] { MakeTiagoRollSpec(2, false, "normal") }, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            var tiago3Sum = analyzer.AnalyzeSpecs(new[] { MakeTiagoRollSpec(3, false, "normal") }, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            var tiagoAdjSum = analyzer.AnalyzeSpecs(new[] { MakeTiagoRollSpec(2, true, "normal") }, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            var tiagoDirSum = analyzer.AnalyzeSpecs(new[] { MakeTiagoRollSpec(2, false, "direct") }, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(tiago2Sum.CoverageLevel == ValuationCoverageLevel.Full && !tiago2Sum.CoverageGaps.Contains("dice_roll"),
                $"Expected Tiago roll preview Full coverage, got {tiago2Sum.CoverageLevel} [{string.Join(",", tiago2Sum.CoverageGaps)}]");
            double vTiago2 = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(tiago2Sum, vp, viewRich, 1, 4);
            double vTiago3 = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(tiago3Sum, vp, viewRich, 1, 4);
            double vTiagoAdj = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(tiagoAdjSum, vp, viewRich, 1, 4);
            double vTiagoDir = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(tiagoDirSum, vp, viewRich, 1, 4);
            AssertTrue(vTiago3 > vTiago2 + 0.1, $"Expected Tiago dice=3 ({vTiago3:F2}) > dice=2 ({vTiago2:F2})");
            AssertTrue(vTiagoAdj > vTiago2 + 0.1, $"Expected Tiago adjacent ({vTiagoAdj:F2}) > normal ({vTiago2:F2})");
            AssertTrue(vTiagoDir > vTiago2 + 0.1, $"Expected Tiago direct ({vTiagoDir:F2}) > normal ({vTiago2:F2})");

            // 验证 best_of_rolls 闭式分布与穷举 6^2 / 6^3 精确一致（误差 < 1e-9）
            int[] testScores = { 1, 2, 4, 7, 11, 16 };
            double[] faceNets = new double[6];
            for (int i = 0; i < 6; i++)
            {
                var leaf = new ValuationPreviewNode
                {
                    Mode = ValuationPreviewModes.Sequence,
                    Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { Score = testScores[i] } }
                };
                faceNets[i] = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                    analyzer.AnalyzePreviewNode(leaf, viewRich, 1, 4, vp), vp, viewRich, 1, 4);
            }
            foreach (int rolls in new[] { 2, 3 })
            {
                var rollNode = new ValuationPreviewNode
                {
                    Mode = ValuationPreviewModes.BestOfRolls,
                    Rolls = rolls,
                    Branches = testScores.Select((sc, idx) => new ValuationPreviewNode
                    {
                        Id = "f" + idx,
                        Weight = 1.0,
                        Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { Score = sc } }
                    }).ToList()
                };
                var rollSum = analyzer.AnalyzePreviewNode(rollNode, viewRich, 1, 4, vp);
                double actualBestRoll = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(rollSum, vp, viewRich, 1, 4);
                double bruteSum = 0.0;
                int totalCombos = rolls == 2 ? 36 : 216;
                if (rolls == 2)
                {
                    for (int a = 0; a < 6; a++)
                        for (int b = 0; b < 6; b++)
                            bruteSum += Math.Max(faceNets[a], faceNets[b]);
                }
                else
                {
                    for (int a = 0; a < 6; a++)
                        for (int b = 0; b < 6; b++)
                            for (int c = 0; c < 6; c++)
                                bruteSum += Math.Max(faceNets[a], Math.Max(faceNets[b], faceNets[c]));
                }
                double expectedBestRoll = bruteSum / totalCombos;
                AssertTrue(Math.Abs(actualBestRoll - expectedBestRoll) < 1e-9,
                    $"Expected best_of_rolls(k={rolls})={expectedBestRoll:F9}, got {actualBestRoll:F9}");
            }

            // 验证配置侧 JSON 声明的 D01..D06 被动面估值预览
            foreach (string faceId in new[] { "D01", "D02", "D03", "D04", "D05", "D06" })
            {
                string key = "entrepreneur.face." + faceId;
                AssertTrue(registry.TryPreviewStructuredValuation(state, 1, key, out var facePreview),
                    $"Expected config-side valuationPreview for {key}");
                var faceSum = analyzer.AnalyzePreviewNode(facePreview, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
                double faceVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(faceSum, vp, viewRich, 1, 4);
                AssertTrue(faceSum.CoverageLevel == ValuationCoverageLevel.Full && faceVal > 0.0,
                    $"Expected positive Full coverage for {key}, got level={faceSum.CoverageLevel}, val={faceVal:F2}");
            }

            // 3. 动员配套体系（已移除 C# promptKey 特判，改由 Lua PreviewValuation 驱动）
            var mobSpec = EffectSpec.Create(LuaDomainEffectTypeIds.Choice, ItemTransferEffectExecutor.Object(
                "player", NormalizedValue.CreateString("p1"),
                "promptKey", NormalizedValue.CreateString("effect.influence.replace.target")), 1);
            mobSpec.CompletionHandlerId = "city-styles.mobilization.after_target";

            var viewWithOppInf = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(viewRich));
            viewWithOppInf.Map.Influences.Clear();
            viewWithOppInf.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "opp_inf_1", LocationId = "loc_a", PlayerId = 2 });
            var mobWithOpp = analyzer.AnalyzeSpecs(new[] { mobSpec }, viewWithOppInf, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(mobWithOpp.CoverageLevel == ValuationCoverageLevel.Full && mobWithOpp.SelfDelta.ReplaceInfluenceCount == 1,
                $"Expected mobilization with opp influence to have ReplaceInfluenceCount=1, Full; got {mobWithOpp.SelfDelta.ReplaceInfluenceCount}, {mobWithOpp.CoverageLevel}");

            var viewNoOppInf = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(viewRich));
            viewNoOppInf.Map.Influences.Clear();
            var mobNoOpp = analyzer.AnalyzeSpecs(new[] { mobSpec }, viewNoOppInf, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(mobNoOpp.CoverageLevel == ValuationCoverageLevel.Full && mobNoOpp.SelfDelta.ReplaceInfluenceCount == 0,
                $"Expected mobilization with 0 opp influences to cap ReplaceInfluenceCount=0; got {mobNoOpp.SelfDelta.ReplaceInfluenceCount}");

            // 4. 多段 WithContext 续体（森蚺、诗怀雅、多萝西、林、保罗 P03/P05）
            AssertTrue(registry.TryPreviewStructuredValuation(state, 1, "operator.eunectes.tactic", out var eunNode),
                "Expected structured preview for operator.eunectes.tactic");
            var eunSum = analyzer.AnalyzePreviewNode(eunNode, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(eunSum.CoverageLevel == ValuationCoverageLevel.Full && eunSum.SelfDelta.Iron == 3,
                $"Expected eunectes.tactic Iron=3 Full, got Iron={eunSum.SelfDelta.Iron}, level={eunSum.CoverageLevel}");

            // 诗怀雅策略：让 p1 拥有两家 lvl1-2 企业合作
            var displayZoneIds = state.ItemZones.Zones
                .Where(z => z.TemplateId == "core.zone.enterprise_display")
                .Select(z => z.ZoneId).ToHashSet(StringComparer.Ordinal);
            var enterprises = state.ItemZones.Items
                .Where(i => displayZoneIds.Contains(i.ZoneId) && i.TypeId == "core.board_card").ToList();
            foreach (var ent in enterprises.Take(2))
            {
                var track = state.ItemZones.Zones.Single(z => z.ParentId == ent.ItemId && z.LocalZoneId == "cooperation_1");
                state.ItemZones.Items.Single(m => m.ZoneId == track.ZoneId).SlotId = "level_2";
            }
            state.EffectRuntime.StateRevision++;
            AssertTrue(registry.TryPreviewStructuredValuation(state, 1, "infected.character.swire.strategy", out var swireNode),
                "Expected structured preview for infected.character.swire.strategy");
            var swireSum = analyzer.AnalyzePreviewNode(swireNode, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(swireSum.CoverageLevel == ValuationCoverageLevel.Full && swireSum.SelfDelta.EnterpriseSpecialCount >= 2,
                $"Expected swire.strategy EnterpriseSpecialCount>=2 Full, got {swireSum.SelfDelta.EnterpriseSpecialCount}, level={swireSum.CoverageLevel}");

            // 多萝西计谋收尾对返回 -> PlaceInfluence(1)
            var dorothyPairSpec = EffectSpec.Create(CarrierTokenPairReturnChoice.TypeId, ItemTransferEffectExecutor.Object(
                "apiVersion", NormalizedValue.CreateInteger(1),
                "player", NormalizedValue.CreateString("p1"),
                "carrierItemId", NormalizedValue.CreateString("dorothy_card"),
                "localZoneId", NormalizedValue.CreateString("markers"),
                "operationProfileId", NormalizedValue.CreateString("core.cube_storage")), 1);
            dorothyPairSpec.CompletionHandlerId = "content.operator.dorothy.tactic.cleanup_pair_return_completed";
            dorothyPairSpec.ContinuationContext = ItemTransferEffectExecutor.Object(
                "protocol", NormalizedValue.CreateInteger(3),
                "stage", NormalizedValue.CreateString("cleanup_pair_return_completed"));
            var dorothySum = analyzer.AnalyzeSpecs(new[] { dorothyPairSpec }, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(dorothySum.CoverageLevel == ValuationCoverageLevel.Full && dorothySum.SelfDelta.PlaceInfluenceCount == 1,
                $"Expected dorothy.tactic pair-return continuation PlaceInfluenceCount=1 Full, got {dorothySum.SelfDelta.PlaceInfluenceCount}, level={dorothySum.CoverageLevel}");

            // 林计谋：对手 >=20 金券时偷 10 金券，所有对手 <20 时收益为 0
            foreach (var pl in state.Players) pl.Resources.GoldVoucher = pl.PlayerId == 2 ? 25 : 5;
            state.EffectRuntime.StateRevision++;
            AssertTrue(registry.TryPreviewStructuredValuation(state, 1, "infected.character.lin.tactic", out var linRichNode),
                "Expected structured preview for infected.character.lin.tactic");
            var linRichSum = analyzer.AnalyzePreviewNode(linRichNode, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(linRichSum.CoverageLevel == ValuationCoverageLevel.Full && linRichSum.SelfDelta.GoldVoucher == 10 &&
                       linRichSum.DirectPlayerImpacts.Any(o => o.TargetPlayerId == 2 && o.TargetDelta.GoldVoucher == -10),
                $"Expected lin.tactic to steal 10 gold from rich p2, got selfGold={linRichSum.SelfDelta.GoldVoucher}, oppCount={linRichSum.DirectPlayerImpacts.Count}");

            foreach (var pl in state.Players) pl.Resources.GoldVoucher = 5;
            state.EffectRuntime.StateRevision++;
            AssertTrue(registry.TryPreviewStructuredValuation(state, 1, "infected.character.lin.tactic", out var linPoorNode),
                "Expected structured preview for infected.character.lin.tactic when opponents poor");
            var linPoorSum = analyzer.AnalyzePreviewNode(linPoorNode, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            AssertTrue(linPoorSum.SelfDelta.GoldVoucher == 0,
                $"Expected lin.tactic gold steal=0 when all opponents <20 gold, got {linPoorSum.SelfDelta.GoldVoucher}");

            // 保罗 P03 收尾与 P05 快速行动：地图上放置 1 枚 p1 帮派标记在资源点后产生正向资源收益
            var resToken = state.Map.ResourceTokens.First(t => t != null && t.Amount > 0 && !string.IsNullOrEmpty(t.LocationId));
            var locZone = state.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.map_location" && z.LocalZoneId == resToken.LocationId);
            var infZone = state.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.influence_slots" && z.ParentId == locZone.ZoneId);
            string gangSlotId = InfluenceService.GetLocationSlotId(resToken.LocationId, 0);
            var existingInSlot = state.ItemZones.Items.FirstOrDefault(i => i.ZoneId == infZone.ZoneId && i.SlotId == gangSlotId);
            if (existingInSlot != null)
            {
                state.ItemZones.Items.Remove(existingInSlot);
                var existingOrder = state.ItemZones.Orders.Find(o => o.ZoneId == infZone.ZoneId);
                existingOrder?.ItemIds.Remove(existingInSlot.ItemId);
            }
            state.ItemZones.Items.Add(new ItemInstanceState
            {
                ItemId = "test_gang_marker_p1",
                TypeId = "entrepreneur.gang_marker",
                DefinitionId = "entrepreneur.gang_marker",
                PhysicalKind = ItemPhysicalKind.Token,
                ZoneId = infZone.ZoneId,
                SlotId = gangSlotId,
                OwnerSubject = ItemSubjectRef.Player(1),
                ControllerSubject = ItemSubjectRef.Player(1)
            });
            var infZoneOrder = state.ItemZones.Orders.Find(o => o.ZoneId == infZone.ZoneId);
            if (infZoneOrder != null && !infZoneOrder.ItemIds.Contains("test_gang_marker_p1"))
                infZoneOrder.ItemIds.Add("test_gang_marker_p1");
            state.EffectRuntime.StateRevision++;

            var p03RemoveTrigger = EffectSpec.Create(InfluenceEffectTypeIds.RemoveInfluence, ItemTransferEffectExecutor.Object(
                "subjectFilter", NormalizedValue.CreateString("self"),
                "count", NormalizedValue.CreateInteger(1)), 1);
            p03RemoveTrigger.CompletionHandlerId = "entrepreneur.P03.cleanup.complete";
            AssertTrue(registry.TryPreviewStructuredValuation(state, 1, "entrepreneur.P03.cleanup.complete", out var p03ContNode, triggerSpec: p03RemoveTrigger),
                "Expected structured preview for entrepreneur.P03.cleanup.complete continuation");
            var p03ContSum = analyzer.AnalyzePreviewNode(p03ContNode, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            double p03ContNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(p03ContSum, vp, viewRich, 1, 4);
            AssertTrue(p03ContSum.CoverageLevel == ValuationCoverageLevel.Full && p03ContNet > 0.0,
                $"Expected Paul P03 continuation reward net > 0 with gang marker on {resToken.LocationId}, got {p03ContNet:F2}");

            var p05CondTrigger = EffectSpec.Create("effect.flow.condition", ItemTransferEffectExecutor.Object(
                "decisionPlayer", NormalizedValue.CreateString("p1")), 1);
            p05CondTrigger.CompletionHandlerId = "entrepreneur.face.P05.complete";
            AssertTrue(registry.TryPreviewStructuredValuation(state, 1, "entrepreneur.face.P05.complete", out var p05ContNode, triggerSpec: p05CondTrigger),
                "Expected structured preview for entrepreneur.face.P05.complete continuation");
            var p05ContSum = analyzer.AnalyzePreviewNode(p05ContNode, viewRich, 1, 4, vp, effectRegistry: registry, previewState: state);
            double p05ContNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(p05ContSum, vp, viewRich, 1, 4);
            AssertTrue(p05ContSum.CoverageLevel == ValuationCoverageLevel.Full && p05ContNet > 0.0,
                $"Expected Paul P05 continuation reward net > 0 with gang marker on {resToken.LocationId}, got {p05ContNet:F2}");
        }

        private static void TestStructuredValuationPreviewDiyAndEdgeGuards()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 1001,
                GameId = "self-test-preview-guards",
                FastMode = true,
                FullValidationMode = false
            });

            var state = GameStateCloneService.DeepClone(headless.Session.State);
            if (state.ContentDefinitions == null) state.ContentDefinitions = headless.ActiveCatalog.ContentDefinitions;
            if (state.EffectRuntime == null) state.EffectRuntime = new EffectRuntimeState();
            var registry = headless.EffectRegistry;
            var analyzer = new EffectSpecValuationAnalyzer(headless.MapQuery);
            var vp = new ValueProfileService();
            var view = headless.Session.ProjectFor(GameStateViewer.Player(1));
            view.Round = 4;
            view.Players.First(p => p.PlayerId == 1).Resources = new ResourceSet { GoldVoucher = 10 };

            // 1. 纯查询不变量：调用多次 TryPreviewStructuredValuation 后 GameState/LuaMemories/RNG 字节级零变化
            string stateBefore = JsonConvert.SerializeObject(state);
            string rngBefore = JsonConvert.SerializeObject(state.RandomRuntime);
            string memBefore = JsonConvert.SerializeObject(state.EffectRuntime.LuaMemories);
            foreach (string target in new[]
            {
                "infected.character.ceobe.tactic",
                "entrepreneur.D09.investment",
                "city-styles.mobilization.after_target",
                "operator.eunectes.tactic",
                "infected.character.lin.tactic",
                "entrepreneur.face.D01"
            })
            {
                registry.TryPreviewStructuredValuation(state, 1, target, out _);
            }
            AssertTrue(string.Equals(stateBefore, JsonConvert.SerializeObject(state), StringComparison.Ordinal),
                "Pure-query valuation preview mutated GameState!");
            AssertTrue(string.Equals(rngBefore, JsonConvert.SerializeObject(state.RandomRuntime), StringComparison.Ordinal),
                "Pure-query valuation preview mutated RandomRuntime!");
            AssertTrue(string.Equals(memBefore, JsonConvert.SerializeObject(state.EffectRuntime.LuaMemories), StringComparison.Ordinal),
                "Pure-query valuation preview mutated LuaMemories!");

            // 2. MoonSharp 沙盒对抗性返回校验
            var host = new MoonSharpLuaRuntimeHost();
            LuaInvocationResult InvokePreviewSource(string luaSrc)
            {
                string hash = LuaContentHasher.ComputeSha256(luaSrc);
                var def = new LuaScriptDefinition("diy.test", "diy.test.ab", "vp:diy.test", "1.0.0", luaSrc, hash, "diy/test.lua");
                var snap = LuaFacadeSnapshot.FromInvocation("p1", 0, 0, 4, "1.0.0");
                var ctx = new LuaInvocationContext("ev_vp_test", "ValuationPreview", "p1", 1, "1.0.0", 4, 0, 0, snap)
                {
                    ResponseKind = "valuationPreview",
                    EntryPoint = "PreviewValuation"
                };
                return host.Invoke(def, ctx);
            }

            var resMemWrite = InvokePreviewSource("function PreviewValuation(ctx) return { memory = { x = 1 }, summary = { mechanismBonus = 2 } } end return function(ctx) return {} end");
            AssertTrue(!resMemWrite.IsSuccess && resMemWrite.FailureCode == LuaFailureCode.InvalidReturnShape,
                $"Expected memory write in PreviewValuation to be rejected as InvalidReturnShape, got ok={resMemWrite.IsSuccess}, code={resMemWrite.FailureCode}");

            var resCycle = InvokePreviewSource("function PreviewValuation(ctx) local t = { mode = 'sequence', branches = {} }; t.branches[1] = t; return t end return function(ctx) return {} end");
            AssertTrue(!resCycle.IsSuccess, "Expected cyclic table in PreviewValuation to be rejected");

            var resNegWeight = InvokePreviewSource("function PreviewValuation(ctx) return { mode = 'weighted_average', branches = { { weight = -1, summary = { mechanismBonus = 1 } } } } end return function(ctx) return {} end");
            AssertTrue(!resNegWeight.IsSuccess, "Expected negative weight in PreviewValuation to be rejected");

            var resUnknownField = InvokePreviewSource("function PreviewValuation(ctx) return { bogusField = 123 } end return function(ctx) return {} end");
            AssertTrue(!resUnknownField.IsSuccess && resUnknownField.FailureCode == LuaFailureCode.UnexpectedField,
                $"Expected unknown field to be rejected as UnexpectedField, got ok={resUnknownField.IsSuccess}, code={resUnknownField.FailureCode}");

            var resBadRolls = InvokePreviewSource("function PreviewValuation(ctx) return { mode = 'best_of_rolls', rolls = 99, branches = { { summary = { mechanismBonus = 1 } } } } end return function(ctx) return {} end");
            AssertTrue(!resBadRolls.IsSuccess && resBadRolls.FailureCode == LuaFailureCode.OutOfBounds,
                $"Expected rolls=99 to be rejected as OutOfBounds, got ok={resBadRolls.IsSuccess}, code={resBadRolls.FailureCode}");

            var resDeep = InvokePreviewSource(@"
function PreviewValuation(ctx)
    local n = { summary = { mechanismBonus = 1 } }
    for i = 1, 10 do n = { mode = 'sequence', branches = { n } } end
    return n
end
return function(ctx) return {} end");
            AssertTrue(!resDeep.IsSuccess, $"Expected depth > 8 to be rejected, got ok={resDeep.IsSuccess}");

            var resNil = InvokePreviewSource("function PreviewValuation(ctx) return nil end return function(ctx) return {} end");
            AssertTrue(resNil.IsSuccess && resNil.ValuationPreview == null,
                $"Expected nil opt-out to succeed with null ValuationPreview, got ok={resNil.IsSuccess}, diag={resNil.Diagnostic}");

            var resEmpty = InvokePreviewSource("function PreviewValuation(ctx) return {} end return function(ctx) return {} end");
            AssertTrue(resEmpty.IsSuccess && resEmpty.ValuationPreview == null,
                $"Expected empty table opt-out to succeed with null ValuationPreview, got ok={resEmpty.IsSuccess}, diag={resEmpty.Diagnostic}");

            // 3. 节点聚合边界语义：best_of 支付能力筛选、optional 地板截断、非等权 weighted_average
            var bestOfNode = new ValuationPreviewNode
            {
                Mode = ValuationPreviewModes.BestOf,
                Branches = new List<ValuationPreviewNode>
                {
                    new ValuationPreviewNode
                    {
                        Id = "unaffordable_jackpot",
                        Effects = new List<EffectSpec>
                        {
                            EffectSpec.Create("effect.resource.pay", ItemTransferEffectExecutor.Object(
                                "player", NormalizedValue.CreateString("p1"),
                                "cost", ItemTransferEffectExecutor.Object("GoldVoucher", NormalizedValue.CreateInteger(15))), 1),
                            EffectSpec.Create("effect.score.gain", ItemTransferEffectExecutor.Object(
                                "player", NormalizedValue.CreateString("p1"),
                                "amount", NormalizedValue.CreateInteger(40)), 1)
                        }
                    },
                    new ValuationPreviewNode
                    {
                        Id = "affordable_small",
                        Effects = new List<EffectSpec>
                        {
                            EffectSpec.Create("effect.resource.gain", ItemTransferEffectExecutor.Object(
                                "player", NormalizedValue.CreateString("p1"),
                                "resourceType", NormalizedValue.CreateString("gold_voucher"),
                                "amount", NormalizedValue.CreateInteger(6)), 1)
                        }
                    }
                }
            };
            var bestLive = analyzer.AnalyzePreviewNode(bestOfNode, view, 1, 4, vp, ignoreCurrentAffordability: false);
            var bestIgnAff = analyzer.AnalyzePreviewNode(bestOfNode, view, 1, 4, vp, ignoreCurrentAffordability: true);
            AssertTrue(bestLive.SelfDelta.GoldVoucher == 6 && bestLive.SelfDelta.Score == 0,
                $"Expected live best_of to pick affordable +6 gold branch, got gold={bestLive.SelfDelta.GoldVoucher}, score={bestLive.SelfDelta.Score}");
            AssertTrue(bestIgnAff.SelfDelta.Score == 40,
                $"Expected ignoreAffordability best_of to pick +40 score branch, got score={bestIgnAff.SelfDelta.Score}");

            var negOptional = new ValuationPreviewNode
            {
                Mode = ValuationPreviewModes.Sequence,
                Optional = true,
                Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { GoldVoucher = -5 } }
            };
            var optFloored = analyzer.AnalyzePreviewNode(negOptional, view, 1, 4, vp, preserveDirectConditionNetValue: false);
            var optRaw = analyzer.AnalyzePreviewNode(negOptional, view, 1, 4, vp, preserveDirectConditionNetValue: true);
            double vOptFloored = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(optFloored, vp, view, 1, 4);
            double vOptRaw = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(optRaw, vp, view, 1, 4);
            AssertTrue(Math.Abs(vOptFloored) < 1e-9 && vOptRaw < -1.0,
                $"Expected optional negative node floored to 0 (got {vOptFloored:F4}) and raw negative when preserveDirectConditionNetValue=true (got {vOptRaw:F4})");

            var weightedNode = new ValuationPreviewNode
            {
                Mode = ValuationPreviewModes.WeightedAverage,
                Branches = new List<ValuationPreviewNode>
                {
                    new ValuationPreviewNode { Id = "w1", Weight = 1.0, Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { GoldVoucher = 4 } } },
                    new ValuationPreviewNode { Id = "w3", Weight = 3.0, Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { Score = 4 } } }
                }
            };
            double vW1 = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(analyzer.AnalyzePreviewNode(weightedNode.Branches[0], view, 1, 4, vp), vp, view, 1, 4);
            double vW3 = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(analyzer.AnalyzePreviewNode(weightedNode.Branches[1], view, 1, 4, vp), vp, view, 1, 4);
            double vWeighted = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(analyzer.AnalyzePreviewNode(weightedNode, view, 1, 4, vp), vp, view, 1, 4);
            double expectedWeighted = (vW1 + 3.0 * vW3) / 4.0;
            AssertTrue(Math.Abs(vWeighted - expectedWeighted) < 1e-9,
                $"Expected 1:3 weighted_average={expectedWeighted:F9}, got {vWeighted:F9}");

            // 4. 通用 ChoiceResult 续体契约修复验证（无 resultContext 返回原始标量，有 resultContext 返回 { value, context }）
            NormalizedValue Prop(NormalizedValue obj, string key) =>
                obj?.Kind == NormalizedValueKind.Object
                    ? obj.Properties?.FirstOrDefault(e => e != null && string.Equals(e.Name, key, StringComparison.Ordinal))?.Value
                    : null;
            var testReg = new EffectRegistry();
            NormalizedValue capturedScalar = null;
            NormalizedValue capturedObj = null;
            testReg.RegisterContinuation("test.choice.scalar", hctx =>
            {
                capturedScalar = Prop(hctx.Event.Payload, "normalizedResult");
                return Array.Empty<EffectSpec>();
            });
            testReg.RegisterContinuation("test.choice.with_ctx", hctx =>
            {
                capturedObj = Prop(hctx.Event.Payload, "normalizedResult");
                return Array.Empty<EffectSpec>();
            });
            var scalarChoice = EffectSpec.Create(LuaDomainEffectTypeIds.Choice, ItemTransferEffectExecutor.Object(
                "player", NormalizedValue.CreateString("p1"),
                "options", NormalizedValue.CreateArray(new[] { NormalizedValue.CreateString("opt_a") }),
                "minSelections", NormalizedValue.CreateInteger(1),
                "maxSelections", NormalizedValue.CreateInteger(1)), 1);
            scalarChoice.CompletionHandlerId = "test.choice.scalar";
            AssertTrue(testReg.TryPreviewContinuationSpecs(state, 1, scalarChoice, out _), "Expected scalar choice continuation preview to succeed");
            AssertTrue(capturedScalar != null && capturedScalar.Kind == NormalizedValueKind.String && capturedScalar.StringValue == "opt_a",
                $"Expected Choice without resultContext to pass raw scalar 'opt_a', got {capturedScalar?.Kind}:{capturedScalar?.StringValue}");

            var ctxChoice = EffectSpec.Create(LuaDomainEffectTypeIds.Choice, ItemTransferEffectExecutor.Object(
                "player", NormalizedValue.CreateString("p1"),
                "options", NormalizedValue.CreateArray(new[] { NormalizedValue.CreateString("opt_b") }),
                "resultContext", ItemTransferEffectExecutor.Object("tag", NormalizedValue.CreateString("meta")),
                "minSelections", NormalizedValue.CreateInteger(1),
                "maxSelections", NormalizedValue.CreateInteger(1)), 1);
            ctxChoice.CompletionHandlerId = "test.choice.with_ctx";
            AssertTrue(testReg.TryPreviewContinuationSpecs(state, 1, ctxChoice, out _), "Expected contextual choice continuation preview to succeed");
            var objVal = Prop(capturedObj, "value");
            var objCtxTag = Prop(Prop(capturedObj, "context"), "tag");
            AssertTrue(capturedObj != null && capturedObj.Kind == NormalizedValueKind.Object &&
                       objVal?.StringValue == "opt_b" && objCtxTag?.StringValue == "meta",
                $"Expected Choice with resultContext to pass {{ value='opt_b', context={{tag='meta'}} }}, got {capturedObj?.ToDeterministicString()}");
        }

        private static void TestStructuredValuationPreviewDiyPackAndRegressionGuards()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var corePack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = corePack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 1001,
                GameId = "self-test-preview-regression",
                FastMode = true,
                FullValidationMode = false
            });
            var state = GameStateCloneService.DeepClone(headless.Session.State);
            if (state.ContentDefinitions == null) state.ContentDefinitions = headless.ActiveCatalog.ContentDefinitions;
            if (state.EffectRuntime == null) state.EffectRuntime = new EffectRuntimeState();
            var view = headless.Session.ProjectFor(GameStateViewer.Player(1));
            view.Round = 4;
            var self = view.Players.First(p => p.PlayerId == 1);
            self.Resources = new ResourceSet { GoldVoucher = 0, Originium = 0, OriginiumShard = 0, Iron = 0, PureOriginium = 0 };
            var analyzer = new EffectSpecValuationAnalyzer(headless.MapQuery);
            var vp = new ValueProfileService();

            // 1. JSON 配置侧非法 valuationPreviews 严格拒收（mode / rolls<=0 / null 分支 / 空子分支 / protocolVersion）
            string d5Path = "entrepreneur/entrepreneur.round.D.5.json";
            string d5Raw = File.ReadAllText(Path.Combine(contentRoot, d5Path));
            void AssertJsonPreviewRejected(string label, Action<JObject> mutate)
            {
                var doc = JObject.Parse(d5Raw);
                mutate(doc);
                bool threw = false;
                try
                {
                    corePack.CreateWithOverrides(new Dictionary<string, string>(StringComparer.Ordinal) { [d5Path] = doc.ToString(Formatting.None) });
                }
                catch (InvalidDataException)
                {
                    threw = true;
                }
                AssertTrue(threw, $"Expected ExternalContentPack to reject invalid JSON valuationPreviews ({label})");
            }
            AssertJsonPreviewRejected("invalid_mode", d => d["valuationPreviews"][0]["mode"] = "bogus_mode");
            AssertJsonPreviewRejected("rolls_zero", d => d["valuationPreviews"][0]["rolls"] = 0);
            AssertJsonPreviewRejected("rolls_negative", d => d["valuationPreviews"][0]["rolls"] = -3);
            AssertJsonPreviewRejected("null_branch", d => d["valuationPreviews"][0]["branches"] = new JArray(JValue.CreateNull()));
            AssertJsonPreviewRejected("empty_child_branch", d => d["valuationPreviews"][0]["branches"] = new JArray(new JObject { ["id"] = "empty_child" }));
            AssertJsonPreviewRejected("protocol_version_99", d => d["valuationPreviews"][0]["protocolVersion"] = 99);

            // 2. D05 / D06 不得虚构 delta.score=+1
            foreach (string faceKey in new[] { "entrepreneur.face.D05", "entrepreneur.face.D06" })
            {
                AssertTrue(headless.EffectRegistry.TryPreviewStructuredValuation(state, 1, faceKey, out var dNode) && dNode.Summary != null,
                    $"Expected config preview for {faceKey}");
                AssertTrue(dNode.Summary.Delta.Score == 0 && dNode.Summary.MechanismBonus > 0.0,
                    $"Expected {faceKey} to have Score=0 (no fake +1 VP) and positive MechanismBonus, got score={dNode.Summary.Delta.Score}, bonus={dNode.Summary.MechanismBonus:F2}");
            }

            // 3. 真实外部 DIY 内容包端到端装配：DiyPackSnapshot.Load + ComposeDiy + ValuationPreviewLuaCatalog
            //    覆盖：（a）DIY 定义声明 valuationPreviews 合法加载且覆盖 Lua 自动发现；（b）DIY 事件 choice 脚本自动发现 PreviewValuation；
            //    （c）DIY 设施 data.effectScript + completionHandlerId 自动发现 PreviewValuation。
            string tempRoot = Path.Combine(Path.GetTempPath(), "nmc_diy_vp_test_" + Guid.NewGuid().ToString("N"));
            try
            {
                string packDir = Path.Combine(tempRoot, "Mods", "demo.vp", "1.0.0");
                void WriteDiy(string rel, string content)
                {
                    string full = Path.Combine(packDir, rel.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(full));
                    File.WriteAllText(full, content, new UTF8Encoding(false));
                }
                string coreVer = (string)corePack.Manifest["version"];
                var manifestObj = new JObject
                {
                    ["format"] = "nomadcity.diy",
                    ["schemaVersion"] = 1,
                    ["packId"] = "demo.vp",
                    ["version"] = "1.0.0",
                    ["displayName"] = "结构化预览DIY验证包",
                    ["author"] = "test",
                    ["description"] = "验证DIY包valuationPreviews与事件/设施自动发现",
                    ["contentApiVersion"] = 1,
                    ["requiredCapabilities"] = new JArray("diy.pack.v1", "event.choices.v1"),
                    ["dependencies"] = new JArray(new JObject { ["packId"] = "core", ["versionRange"] = ">=" + coreVer + " <99.0.0" }),
                    ["expansions"] = new JArray(new JObject
                    {
                        ["expansionId"] = "demo.vp.exp",
                        ["displayName"] = "预览扩展",
                        ["description"] = "测试扩展",
                        ["requires"] = new JArray("core")
                    }),
                    ["definitions"] = new JArray("event/ev.json", "facility/fac.json"),
                    ["setupRecipes"] = new JArray("recipes/ev.json")
                };
                var evDef = new JObject
                {
                    ["definitionId"] = "demo.vp.event_test",
                    ["contentType"] = "event",
                    ["version"] = "1.0.0",
                    ["displayName"] = "测试事件",
                    ["expansionId"] = "demo.vp.exp",
                    ["replaces"] = JValue.CreateNull(),
                    ["artwork"] = "artwork/card.png",
                    ["abilities"] = new JArray(),
                    ["data"] = new JObject
                    {
                        ["description"] = "测试事件描述",
                        ["color"] = 0,
                        ["resourceType"] = 0,
                        ["resourceAmount"] = 1,
                        ["representativeResourceType"] = 0,
                        ["representativeResourceAmount"] = 1,
                        ["eventChoiceSchemaVersion"] = 1,
                        ["choices"] = new JArray(
                            new JObject
                            {
                                ["choiceId"] = "override_choice",
                                ["description"] = "被配置覆盖的选项",
                                ["button"] = new JObject { ["topPercent"] = 10, ["bottomPercent"] = 45 },
                                ["script"] = "lua/ev_override.lua",
                                ["version"] = "1.0.0"
                            },
                            new JObject
                            {
                                ["choiceId"] = "auto_choice",
                                ["description"] = "纯Lua自动发现选项",
                                ["button"] = new JObject { ["topPercent"] = 50, ["bottomPercent"] = 85 },
                                ["script"] = "lua/ev_auto.lua",
                                ["version"] = "1.0.0"
                            })
                    },
                    ["valuationPreviews"] = new JArray(
                        new JObject
                        {
                            ["protocolVersion"] = 1,
                            ["targetId"] = EventCardOptionIdFactory.CreateChoice("demo.vp.event_test", "override_choice"),
                            ["summary"] = new JObject
                            {
                                ["delta"] = new JObject { ["score"] = 7 }
                            }
                        },
                        new JObject
                        {
                            ["protocolVersion"] = 1,
                            ["targetId"] = "demo.vp.custom_lua_target",
                            ["script"] = "lua/ev_custom_entry.lua",
                            ["entryPoint"] = "CustomPreview"
                        })
                };
                var facDef = new JObject
                {
                    ["definitionId"] = "demo.vp.facility_test",
                    ["contentType"] = "facility",
                    ["version"] = "1.0.0",
                    ["displayName"] = "测试设施",
                    ["expansionId"] = "demo.vp.exp",
                    ["replaces"] = JValue.CreateNull(),
                    ["artwork"] = "artwork/card.png",
                    ["abilities"] = new JArray(),
                    ["data"] = new JObject
                    {
                        ["color"] = "blue",
                        ["goldVoucherCost"] = 8,
                        ["score"] = 2,
                        ["effectType"] = "entry",
                        ["hasEntryEffect"] = true,
                        ["effectId"] = "demo.vp.fac_eff",
                        ["effectScript"] = "lua/fac_entry.lua",
                        ["completionHandlerId"] = "demo.vp.fac_eff.completed"
                    }
                };
                var recipeObj = new JObject
                {
                    ["schemaVersion"] = 1,
                    ["recipeId"] = "demo.vp.exp",
                    ["expansionId"] = "demo.vp.exp",
                    ["applicableModes"] = new JArray("standard"),
                    ["entries"] = new JArray(new JObject
                    {
                        ["entryId"] = "demo.vp.ev.entry",
                        ["definitionId"] = "demo.vp.event_test",
                        ["quantity"] = 1,
                        ["initialZoneRole"] = "event_green",
                        ["applicableMapIds"] = new JArray("map-three-players")
                    })
                };
                WriteDiy("pack.json", manifestObj.ToString(Formatting.Indented));
                WriteDiy("event/ev.json", evDef.ToString(Formatting.Indented));
                WriteDiy("facility/fac.json", facDef.ToString(Formatting.Indented));
                WriteDiy("recipes/ev.json", recipeObj.ToString(Formatting.Indented));
                WriteDiy("lua/ev_override.lua", "function PreviewValuation(ctx) return { protocolVersion = 1, summary = { delta = { score = 1 } } } end\nreturn function(ctx) return {} end");
                WriteDiy("lua/ev_auto.lua", "function PreviewValuation(ctx) return { protocolVersion = 1, summary = { delta = { iron = 4 } } } end\nreturn function(ctx) return {} end");
                WriteDiy("lua/ev_custom_entry.lua", "function CustomPreview(ctx) return { protocolVersion = 1, summary = { delta = { originium = 3 } } } end\nreturn function(ctx) return {} end");
                WriteDiy("lua/fac_entry.lua", "function PreviewValuation(ctx) return { protocolVersion = 1, summary = { delta = { goldVoucher = 9 } } } end\nreturn function(ctx) return {} end");
                string imgPath = Path.Combine(packDir, "artwork", "card.png");
                Directory.CreateDirectory(Path.GetDirectoryName(imgPath));
                File.WriteAllBytes(imgPath, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l1sAAAAASUVORK5CYII="));

                var diyFound = DiyPackDiscovery.Scan(new DiyDataPaths(tempRoot));
                AssertTrue(diyFound.Count == 1 && diyFound[0].Status == DiyDiscoveryStatus.Parsed,
                    $"Expected DIY pack discovery Parsed, got count={diyFound.Count}, status={diyFound.FirstOrDefault()?.Status}, diag={diyFound.FirstOrDefault()?.Diagnostic}");
                var diySnap = diyFound[0].Snapshot;
                var coreOptions = GameplayOptionsCatalog.CoreOnly(corePack);
                var diyResolved = DiyContentResolution.Resolve("standard", new[] { "core", "demo.vp.exp" }, "map-three-players",
                    new[] { diySnap }, coreVer, corePack.ContentHash, RuleModeReadiness.ImplementedCapabilities, coreOptions);
                var diyConfig = new GameRuleConfiguration
                {
                    RuleModeId = "standard",
                    MapId = "map-three-players",
                    PlayerCount = 3,
                    EnabledExpansionIds = new List<string> { "core", "demo.vp.exp" },
                    LockedContentPacks = diyResolved.CreateRuleLocks().ToList()
                };
                var diyCatalog = ActiveContentCatalogBuilder.Build(corePack, diyConfig, diyResolved);
                var diyReg = new EffectRegistry();
                diyCatalog.Register(diyReg);

                // (a) JSON valuationPreviews 优先覆盖 Lua 自动发现（score=7 而非 Lua 的 score=1）
                string overrideKey = EventCardOptionIdFactory.CreateChoice("demo.vp.event_test", "override_choice");
                AssertTrue(diyReg.TryPreviewStructuredValuation(state, 1, overrideKey, out var ovNode) && ovNode.Summary?.Delta?.Score == 7,
                    $"Expected JSON valuationPreviews to override Lua PreviewValuation (score=7), got score={ovNode?.Summary?.Delta?.Score}");

                // (b) JSON valuationPreviews 自定义 Lua script + entryPoint（DIY 虚拟路径重写后正常执行）
                AssertTrue(diyReg.TryPreviewStructuredValuation(state, 1, "demo.vp.custom_lua_target", out var custNode) && custNode.Summary?.Delta?.Originium == 3,
                    $"Expected DIY custom Lua entryPoint preview originium=3, got {custNode?.Summary?.Delta?.Originium}");

                // (c) 事件选项脚本自动发现 PreviewValuation
                string autoKey = EventCardOptionIdFactory.CreateChoice("demo.vp.event_test", "auto_choice");
                AssertTrue(diyReg.TryPreviewStructuredValuation(state, 1, autoKey, out var autoNode) && autoNode.Summary?.Delta?.Iron == 4,
                    $"Expected DIY event choice Lua auto-discovery iron=4, got {autoNode?.Summary?.Delta?.Iron}");

                // (d) 设施 data.effectScript + completionHandlerId 自动发现 PreviewValuation
                AssertTrue(diyReg.TryPreviewStructuredValuation(state, 1, "demo.vp.fac_eff.completed", out var facNode) && facNode.Summary?.Delta?.GoldVoucher == 9,
                    $"Expected DIY facility completionHandlerId auto-discovery gold=9, got {facNode?.Summary?.Delta?.GoldVoucher}");
                AssertTrue(diyReg.TryPreviewStructuredValuation(state, 1, "facility.entry.demo.vp.fac_eff", out var facAbNode) && facAbNode.Summary?.Delta?.GoldVoucher == 9,
                    $"Expected DIY facility abilityId auto-discovery gold=9, got {facAbNode?.Summary?.Delta?.GoldVoucher}");
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }

            // 4. MoonSharp 精确边界校验：depth == 8 通过、depth == 9 拒收；48 条 effects 通过、49 条拒收；负 opponent playerId 拒收
            var host = new MoonSharpLuaRuntimeHost();
            LuaInvocationResult InvokeBoundaryLua(string luaSrc)
            {
                string hash = LuaContentHasher.ComputeSha256(luaSrc);
                var def = new LuaScriptDefinition("diy.bound", "diy.bound.ab", "vp:diy.bound", "1.0.0", luaSrc, hash, "diy/bound.lua");
                var snap = LuaFacadeSnapshot.FromInvocation("p1", 0, 0, 4, "1.0.0");
                var ctx = new LuaInvocationContext("ev_vp_bound", "ValuationPreview", "p1", 1, "1.0.0", 4, 0, 0, snap)
                {
                    ResponseKind = "valuationPreview",
                    EntryPoint = "PreviewValuation"
                };
                return host.Invoke(def, ctx);
            }
            string MakeDepthLua(int nesting) =>
                "function PreviewValuation(ctx) local n = { summary = { mechanismBonus = 1 } } for i = 1, " + nesting +
                " do n = { mode = 'sequence', branches = { n } } end return n end return function(ctx) return {} end";
            AssertTrue(InvokeBoundaryLua(MakeDepthLua(8)).IsSuccess, "Expected exact depth=8 preview to succeed");
            AssertTrue(!InvokeBoundaryLua(MakeDepthLua(9)).IsSuccess, "Expected depth=9 preview to be rejected");

            string MakeEffectsLua(int count) =>
                "function PreviewValuation(ctx) local e = {} for i = 1, " + count +
                " do e[i] = Effect.GainResource({ player = ctx.playerId, resourceType = 'gold_voucher', amount = 1 }) end return { effects = e } end return function(ctx) return {} end";
            AssertTrue(InvokeBoundaryLua(MakeEffectsLua(48)).IsSuccess, "Expected exact 48 effects preview to succeed");
            AssertTrue(!InvokeBoundaryLua(MakeEffectsLua(49)).IsSuccess, "Expected 49 effects preview to be rejected");

            var negOppRes = InvokeBoundaryLua("function PreviewValuation(ctx) return { summary = { opponentImpacts = { { playerId = -1, delta = { score = -1 } } } } } end return function(ctx) return {} end");
            AssertTrue(!negOppRes.IsSuccess, "Expected negative opponentImpacts.playerId to be rejected");

            // 5. EvaluateValuationPreviewNode 聚合边界修复验证：
            //    (a) best_of 全部支不可支付：optional=true 归 0，optional=false 罚 -35（绝不返回 +40！）
            var allUnaffordBestOfOpt = new ValuationPreviewNode
            {
                Mode = ValuationPreviewModes.BestOf,
                Optional = true,
                Branches = new List<ValuationPreviewNode>
                {
                    new ValuationPreviewNode { Id = "u1", Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { GoldVoucher = -10, Score = 5 } } },
                    new ValuationPreviewNode { Id = "u2", Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { GoldVoucher = -5, Score = 2 } } }
                }
            };
            double vAllUnaffOpt = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                analyzer.AnalyzePreviewNode(allUnaffordBestOfOpt, view, 1, 4, vp, ignoreCurrentAffordability: false), vp, view, 1, 4);
            AssertTrue(Math.Abs(vAllUnaffOpt) < 1e-9, $"Expected optional best_of with all unaffordable branches to be 0, got {vAllUnaffOpt:F4}");

            allUnaffordBestOfOpt.Optional = false;
            double vAllUnaffMand = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                analyzer.AnalyzePreviewNode(allUnaffordBestOfOpt, view, 1, 4, vp, ignoreCurrentAffordability: false), vp, view, 1, 4);
            AssertTrue(vAllUnaffMand <= -30.0, $"Expected mandatory best_of with all unaffordable branches to penalize <=-30, got {vAllUnaffMand:F4}");

            //    (b) best_of optional 负分支在 preserveDirectConditionNetValue=true 时保留负值
            var negBestOfOpt = new ValuationPreviewNode
            {
                Mode = ValuationPreviewModes.BestOf,
                Optional = true,
                Branches = new List<ValuationPreviewNode>
                {
                    new ValuationPreviewNode { Id = "neg1", Summary = new ValuationPreviewSummary { MechanismBonus = -5.0 } }
                }
            };
            double vNegBestRaw = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                analyzer.AnalyzePreviewNode(negBestOfOpt, view, 1, 4, vp, preserveDirectConditionNetValue: true), vp, view, 1, 4);
            AssertTrue(vNegBestRaw < -4.0, $"Expected optional negative best_of with preserveDirectConditionNetValue=true to stay negative, got {vNegBestRaw:F4}");

            //    (c) optional sequence 不可支付（如 0 金券面对 -4 金券换 +25 收益）时归 0
            var unaffordOptSeq = new ValuationPreviewNode
            {
                Mode = ValuationPreviewModes.Sequence,
                Optional = true,
                Branches = new List<ValuationPreviewNode>
                {
                    new ValuationPreviewNode { Id = "pay", Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { GoldVoucher = -4 } } },
                    new ValuationPreviewNode { Id = "gain", Summary = new ValuationPreviewSummary { MechanismBonus = 25.0 } }
                }
            };
            double vUnaffSeq = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                analyzer.AnalyzePreviewNode(unaffordOptSeq, view, 1, 4, vp, ignoreCurrentAffordability: false), vp, view, 1, 4);
            AssertTrue(Math.Abs(vUnaffSeq) < 1e-9, $"Expected optional sequence unaffordable at 0 gold to floor to 0, got {vUnaffSeq:F4}");

            //    (d) weighted_average 保留未覆盖分支的 CoverageGaps
            var partialWeighted = new ValuationPreviewNode
            {
                Mode = ValuationPreviewModes.WeightedAverage,
                Branches = new List<ValuationPreviewNode>
                {
                    new ValuationPreviewNode { Id = "known", Summary = new ValuationPreviewSummary { MechanismBonus = 4.0 } },
                    new ValuationPreviewNode { Id = "unknown", Effects = new List<EffectSpec> { EffectSpec.Create("effect.diy.unknown_probe", NormalizedValue.CreateObject(new List<NormalizedValueEntry>()), 1) } }
                }
            };
            var partialWeightedSum = analyzer.AnalyzePreviewNode(partialWeighted, view, 1, 4, vp);
            AssertTrue(partialWeightedSum.CoverageLevel == ValuationCoverageLevel.Partial &&
                       partialWeightedSum.CoverageGaps.Contains("effect_spec:effect.diy.unknown_probe"),
                $"Expected weighted_average to preserve uncovered branch CoverageGaps, got level={partialWeightedSum.CoverageLevel}, gaps=[{string.Join(",", partialWeightedSum.CoverageGaps)}]");

            //    (e) best_of_rolls 同估值分支对称分配 SelfDelta（不因索引顺序偏斜）
            var tiedRolls = new ValuationPreviewNode
            {
                Mode = ValuationPreviewModes.BestOfRolls,
                Rolls = 3,
                Branches = new List<ValuationPreviewNode>
                {
                    new ValuationPreviewNode { Id = "tie_a", Weight = 1.0, Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { Score = 2 }, MechanismBonus = 0.0 } },
                    new ValuationPreviewNode { Id = "tie_b", Weight = 1.0, Summary = new ValuationPreviewSummary { Delta = new ValuationPreviewDelta { Score = 0 }, MechanismBonus = vp.GetEffectiveUnitPrice(AssetValueKind.Score, 4) * 2.0 } }
                }
            };
            var tiedSum1 = analyzer.AnalyzePreviewNode(tiedRolls, view, 1, 4, vp);
            tiedRolls.Branches.Reverse();
            var tiedSum2 = analyzer.AnalyzePreviewNode(tiedRolls, view, 1, 4, vp);
            AssertTrue(tiedSum1.SelfDelta.Score == tiedSum2.SelfDelta.Score &&
                       Math.Abs(tiedSum1.MechanismScoreBonus - tiedSum2.MechanismScoreBonus) < 1e-9,
                $"Expected best_of_rolls tied branches to be order-independent, got ({tiedSum1.SelfDelta.Score},{tiedSum1.MechanismScoreBonus:F4}) vs ({tiedSum2.SelfDelta.Score},{tiedSum2.MechanismScoreBonus:F4})");
        }

        private static void TestLayer2UnifiedCoreAndSpatialInvariants()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise" },
                ExplicitSeed = 1001,
                GameId = "self-test-l2-unified-spatial",
                FastMode = true,
                FullValidationMode = false
            });

            var coord = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            var initPolicy = new TacticalDecisionService(headless.MapQuery, ValueProfileFactory.CreateDefault(), new TacticalScoringOptions());
            for (int p = 1; p <= 4; p++)
                coord.RegisterBotSeat(p, initPolicy, 1001 * 31 + p, headless.Session.State.GameId);
            for (int step = 0; step < 200 && headless.Session.State.Phase != GamePhase.ActionRound1; step++)
            {
                bool moved = false;
                for (int p = 1; p <= 4 && headless.Session.State.Phase != GamePhase.ActionRound1; p++)
                {
                    if (coord.TryStepSingleSeat(headless.Session, p, out _, out var stepOutcome) && stepOutcome?.Accepted == true)
                        moved = true;
                }
                if (!moved) break;
            }
            AssertTrue(headless.Session.State.Phase == GamePhase.ActionRound1,
                $"Expected enterprise session to reach ActionRound1, got {headless.Session.State.Phase}");

            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var analyzer = new EffectSpecValuationAnalyzer(headless.MapQuery);
            var entFac = new EnterpriseAndFacilityValuationService(headless.EffectRegistry, analyzer);
            var inspector = new ContentCapabilityInspector(headless.ActiveCatalog.ContentDefinitions, headless.EffectRegistry, analyzer, entFac);
            var spatial = new SpatialValuationService(headless.MapQuery);
            var adapter = new BotCandidateAdapter(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);

            // 1. R1–R8 双轨净值严格一致不变量（EvaluateSummaryNetValue == TacticalDecisionService.ScoreCandidate 纯核心项）
            var pureCoreOptions = new TacticalScoringOptions
            {
                EnableEndgameRoundingEval = true,
                EnableConversionCurve = true,
                EnableLocalSpatialEval = false,
                EnableOneStepStyleEval = false,
                EnableConditionPairEval = false,
                EnableStrategicBonus = false,
                EnableRelationBonus = false,
                EnableDynamicRouteStance = false
            };
            var pureTactical = new TacticalDecisionService(headless.MapQuery, vp.Profile, pureCoreOptions);
            var compositeSum = new CandidateEffectSummary
            {
                SourceCategory = "ability_action",
                ConsumesMainAction = false,
                ExtraActionCount = 1,
                MechanismScoreBonus = 3.5,
                CoverageLevel = ValuationCoverageLevel.Full,
                SelfDelta = new AssetDelta
                {
                    OriginiumShard = 2,
                    GoldVoucher = -3,
                    Score = 1,
                    EnterpriseUpgradeCount = 1,
                    EnterpriseSpecialCount = 1,
                    PlaceInfluenceCount = 1,
                    MoveInfluenceCount = 1
                },
                DirectPlayerImpacts = new List<DirectPlayerImpact>
                {
                    new DirectPlayerImpact
                    {
                        TargetPlayerId = 2,
                        TargetDelta = new AssetDelta { Score = -1 }
                    }
                }
            };
            var stratOverflow = new StrategicContext
            {
                SeatPlayerId = 1,
                OverflowAction = new OverflowActionPlan { MarginalActionValue = 13.5 }
            };
            for (int r = 1; r <= 8; r++)
            {
                var rView = new GameStateView
                {
                    GameId = "dual-track-" + r,
                    ViewerRole = GameStateViewerRole.Player,
                    ViewerPlayerId = 1,
                    Round = r,
                    Phase = GamePhase.ActionRound1,
                    Players = new List<PlayerStateView>
                    {
                        new PlayerStateView { PlayerId = 1, Resources = new ResourceSet { OriginiumShard = 6, GoldVoucher = 10 } },
                        new PlayerStateView { PlayerId = 2, Resources = new ResourceSet() }
                    },
                    Map = new PublicMapStateView()
                };
                var obs = BotObservationBuilder.Build(rView, 1);
                var cand = new BotCandidate { CandidateId = "probe:" + r, Category = "ability_action", EffectSummary = compositeSum };
                var resolvedVp = pureTactical.ResolveProfileForObservation(obs, stratOverflow);
                double aNet = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(compositeSum, resolvedVp, rView, 1, r, 13.5);
                double tNet = pureTactical.ScoreCandidate(obs, cand, stratOverflow, null, null).FinalScore;
                AssertTrue(Math.Abs(aNet - tNet) < 1e-6,
                    $"Round {r} dual-track mismatch: EvaluateSummaryNetValue={aNet:F4} vs ScoreCandidate={tNet:F4}");
            }

            // 2. R7–R8 下 mountain.tactic 与 mlynar.strategy 不再出现“升级归零 + 虚扣 14.0”导致的负扣崩塌
            var simState = GameStateCloneService.DeepClone(headless.Session.State);
            simState.Players[0].Resources.GoldVoucher = 10;
            var dispZones = simState.ItemZones.Zones.Where(z => z.TemplateId == "core.zone.enterprise_display").Select(z => z.ZoneId).ToHashSet(StringComparer.Ordinal);
            foreach (var ent in simState.ItemZones.Items.Where(i => dispZones.Contains(i.ZoneId) && i.TypeId == "core.board_card"))
            {
                var tr = simState.ItemZones.Zones.Single(z => z.ParentId == ent.ItemId && z.LocalZoneId == "cooperation_1");
                simState.ItemZones.Items.Single(m => m.ZoneId == tr.ZoneId).SlotId = "level_2";
            }
            foreach (int endgameRound in new[] { 7, 8 })
            {
                simState.Round = endgameRound;
                var endView = headless.Session.ProjectFor(GameStateViewer.Player(1));
                endView.Round = endgameRound;
                endView.Players[0].Resources.GoldVoucher = 10;
                var endCoopZones = endView.ItemZones.Zones
                    .Where(z => z?.Zone != null && z.Zone.LocalZoneId == "cooperation_1")
                    .Select(z => z.Zone.ZoneId)
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var mk in endView.ItemZones.Items.Where(m => m != null && endCoopZones.Contains(m.ZoneId)))
                {
                    mk.SlotId = "level_2";
                }
                double mTactic = inspector.EstimateCharacterModeValue(simState, endView, 1, "mountain", YC.Domain.Cards.CharacterEffectModes.Tactic, vp, null, string.Empty, checkCurrentAffordability: true);
                double mStrat = inspector.EstimateCharacterModeValue(simState, endView, 1, "mountain", YC.Domain.Cards.CharacterEffectModes.Strategy, vp, null, string.Empty, checkCurrentAffordability: true);
                double mlynarStrat = inspector.EstimateCharacterModeValue(simState, endView, 1, "mlynar", YC.Domain.Cards.CharacterEffectModes.Strategy, vp, null, string.Empty, checkCurrentAffordability: true);
                AssertTrue(mTactic > 15.0 && mTactic > mStrat,
                    $"R{endgameRound} mountain.tactic should be > 15.0 and beat mountain.strategy, got tactic={mTactic:F2}, strat={mStrat:F2}");
                AssertTrue(mlynarStrat > 15.0,
                    $"R{endgameRound} mlynar.strategy should preserve upgrade+special value (> 15.0), got {mlynarStrat:F2}");
            }

            // 3. SpatialValuationService 零重复计价 & MoveInfluence 空间增分 & blacksteel 排序不变量
            var locs = headless.MapQuery.Map.Locations.Where(l => l != null && l.InfluenceSlotCount > 0).Take(3).ToList();
            var lowLoc = locs[0];
            var richLoc1 = locs[1];
            var oppLoc = locs[2];
            var spatialView = new GameStateView
            {
                GameId = "self-test-spatial-no-double",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = headless.Session.State.MapId,
                ContentPackHash = headless.Session.State.ContentPackHash,
                Round = 6,
                Phase = GamePhase.ActionRound1,
                LaunchPlayerOrder = new List<int> { 1, 2 },
                CurrentRoundPlayerOrder = new List<int> { 1, 2 },
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, Score = 10, InfluenceSupply = 15, CityLocationId = lowLoc.LocationId, Resources = new ResourceSet { Originium = 2 } },
                    new PlayerStateView { PlayerId = 2, Score = 10, InfluenceSupply = 15, CityLocationId = oppLoc.LocationId, Resources = new ResourceSet() }
                },
                Map = new PublicMapStateView
                {
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = richLoc1.LocationId, ResourceType = ResourceType.Originium, Amount = 1 }
                    },
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "own_low_1", PlayerId = 1, LocationId = lowLoc.LocationId, SlotId = InfluenceService.GetLocationSlotId(lowLoc.LocationId, 0) },
                        new InfluencePlacementView { InfluenceId = "own_low_2", PlayerId = 1, LocationId = lowLoc.LocationId, SlotId = InfluenceService.GetLocationSlotId(lowLoc.LocationId, 1) },
                        new InfluencePlacementView { InfluenceId = "opp_1", PlayerId = 2, LocationId = oppLoc.LocationId, SlotId = InfluenceService.GetLocationSlotId(oppLoc.LocationId, 0) }
                    }
                }
            };
            var spObs = BotObservationBuilder.Build(spatialView, 1);
            var spTactical = new TacticalDecisionService(headless.MapQuery, vp.Profile, new TacticalScoringOptions
            {
                EnableEndgameRoundingEval = true,
                EnableConversionCurve = true,
                EnableLocalSpatialEval = true,
                EnableOneStepStyleEval = false,
                EnableConditionPairEval = false,
                EnableStrategicBonus = false,
                EnableRelationBonus = false,
                EnableDynamicRouteStance = false
            });

            // 找盘面最佳空槽（对比 bound deploy_influence 与 unbound ability_action(Place=1)）
            var openCands = new List<(string SlotId, double Score)>();
            foreach (var r in headless.MapQuery.Map.Routes.Where(x => x != null && x.InfluenceSlotCount > 0))
                openCands.Add((InfluenceService.GetRouteSlotId(r.RouteId, 0), 0.0));
            openCands.Add((InfluenceService.GetLocationSlotId(richLoc1.LocationId, 0), 0.0));
            double bestBoundScore = double.NegativeInfinity;
            foreach (var (slotId, _) in openCands)
            {
                var boundCand = new BotCandidate
                {
                    CandidateId = "deploy:" + slotId,
                    Category = "deploy_influence",
                    TargetId = slotId,
                    EffectSummary = new CandidateEffectSummary
                    {
                        SourceCategory = "deploy_influence",
                        TargetSlotId = slotId,
                        SelfDelta = new AssetDelta { PlaceInfluenceCount = 1 },
                        CoverageLevel = ValuationCoverageLevel.Full
                    }
                };
                double bs = spTactical.ScoreCandidate(spObs, boundCand, null, null, null).FinalScore;
                if (bs > bestBoundScore) bestBoundScore = bs;
            }
            var unboundPlaceCand = new BotCandidate
            {
                CandidateId = "ability:unbound_place_1",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "ability_action",
                    SelfDelta = new AssetDelta { PlaceInfluenceCount = 1 },
                    CoverageLevel = ValuationCoverageLevel.Full
                }
            };
            double unboundPlaceScore = spTactical.ScoreCandidate(spObs, unboundPlaceCand, null, null, null).FinalScore;
            AssertTrue(Math.Abs(bestBoundScore - unboundPlaceScore) < 1e-6,
                $"Bound deploy best ({bestBoundScore:F4}) must equal unbound Place=1 ({unboundPlaceScore:F4}) without double counting");

            // 验证不加 10 底价重复：unbound 净空间分严格 = rawBest - 10
            double unboundPlaceSpatial = spatial.EvaluateCandidateSpatialDelta(spObs, unboundPlaceCand, vp);
            AssertTrue(Math.Abs((unboundPlaceSpatial + vp.GetEffectValue("influence.place", 6)) - bestBoundScore) < 1e-6,
                $"Unbound place total must equal raw slot value without double placeRef: spatial={unboundPlaceSpatial:F4}, bestBound={bestBoundScore:F4}");

            // 验证 blacksteel.L1 不再靠双份底价压过 fussen_bank.L4 (+1分 + 对手-1分)，且强移位盘面 blacksteel.L2 > blacksteel.L1
            var richMoveView = new GameStateView
            {
                GameId = "self-test-blacksteel-order",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = headless.Session.State.MapId,
                ContentPackHash = headless.Session.State.ContentPackHash,
                Round = 6,
                Phase = GamePhase.ActionRound1,
                LaunchPlayerOrder = new List<int> { 1, 2 },
                CurrentRoundPlayerOrder = new List<int> { 1, 2 },
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, Score = 10, InfluenceSupply = 15, CityLocationId = lowLoc.LocationId, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 2, Score = 10, InfluenceSupply = 15, CityLocationId = oppLoc.LocationId, Resources = new ResourceSet() }
                },
                Map = new PublicMapStateView
                {
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = richLoc1.LocationId, ResourceType = ResourceType.PureOriginium, Amount = 1 }
                    },
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "own_low_1", PlayerId = 1, LocationId = lowLoc.LocationId, SlotId = InfluenceService.GetLocationSlotId(lowLoc.LocationId, 0) },
                        new InfluencePlacementView { InfluenceId = "own_low_2", PlayerId = 1, LocationId = lowLoc.LocationId, SlotId = InfluenceService.GetLocationSlotId(lowLoc.LocationId, 1) }
                    }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_bs_fussen",
                        Kind = "enterprise.special",
                        AnswerSchema = "candidate_id",
                        MinSelections = 1,
                        MaxSelections = 1,
                        Status = "open",
                        AnsweringPlayerId = 1,
                        CandidateIds = new List<string> { "bs_l1", "fs_l4", "bs_l2" },
                        PromptParameters = ItemTransferEffectExecutor.Object(
                            "candidateSpecialIds", NormalizedValue.CreateArray(new List<NormalizedValue>
                            {
                                NormalizedValue.CreateString("enterprise.blacksteel.level_1.special"),
                                NormalizedValue.CreateString("enterprise.fussen_bank.level_4.special"),
                                NormalizedValue.CreateString("enterprise.blacksteel.level_2.special")
                            }))
                    }
                }
            };
            var bsObs = BotObservationBuilder.Build(richMoveView, 1);
            var bsCands = adapter.EnumerateCandidates(bsObs, valueProfileService: vp);
            var bsL1Cand = bsCands.Single(c => c.CandidateId == "answer:bs_l1");
            var bsL2Cand = bsCands.Single(c => c.CandidateId == "answer:bs_l2");
            var fsL4Cand = bsCands.Single(c => c.CandidateId == "answer:fs_l4");

            // 验证 ReadPlayerArg 能解开 { playerId = "p2" } 对象引用，不把对手 -1 分误归给自己
            AssertTrue(fsL4Cand.EffectSummary != null &&
                       fsL4Cand.EffectSummary.SelfDelta.Score == 1 &&
                       fsL4Cand.EffectSummary.DirectPlayerImpacts.Any(o => o.TargetPlayerId == 2 && o.TargetDelta.Score == -1),
                $"Expected fussen_bank.L4 to parse opponent object ref (SelfScore=1, Opp2Score=-1), got SelfScore={fsL4Cand.EffectSummary?.SelfDelta.Score}, oppImpacts={fsL4Cand.EffectSummary?.DirectPlayerImpacts.Count ?? 0}");

            // 中等空槽盘面（各区压入对手 6 子且无高价值资源点，避免单放翻盘空区虚高）下，fussen_bank.L4 须高于 15 且胜过 blacksteel.L1
            var moderateView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(spatialView));
            moderateView.GameId = "self-test-moderate-slots";
            moderateView.Map.ResourceTokens.Clear();
            moderateView.Map.Influences.Clear();
            int regSeedIdx = 0;
            foreach (var region in headless.MapQuery.Map.Regions ?? Enumerable.Empty<MapRegionDefinition>())
            {
                if (region == null) continue;
                string padLocId = region.LocationIds != null && region.LocationIds.Count > 0 ? region.LocationIds[0] : string.Empty;
                string padRouteId = string.IsNullOrEmpty(padLocId) && region.RouteIds != null && region.RouteIds.Count > 0 ? region.RouteIds[0] : string.Empty;
                if (string.IsNullOrEmpty(padLocId) && string.IsNullOrEmpty(padRouteId)) continue;
                for (int k = 0; k < 6; k++)
                {
                    moderateView.Map.Influences.Add(new InfluencePlacementView
                    {
                        InfluenceId = $"opp_reg_{regSeedIdx}_{k}",
                        PlayerId = 2,
                        LocationId = padLocId,
                        RouteId = padRouteId,
                        SlotId = $"region_pad_{regSeedIdx}_{k}"
                    });
                }
                regSeedIdx++;
            }
            var modObs = BotObservationBuilder.Build(moderateView, 1);
            double bestModeratePlaceTotal = spTactical.ScoreCandidate(modObs, unboundPlaceCand, null, null, null).FinalScore;
            double sBsL1Mod = spTactical.ScoreCandidate(modObs, bsL1Cand, null, null, null).FinalScore;
            double sFsL4Mod = spTactical.ScoreCandidate(modObs, fsL4Cand, null, null, null).FinalScore;
            AssertTrue(bestModeratePlaceTotal < 14.0 && sFsL4Mod > 15.0 && sFsL4Mod > sBsL1Mod,
                $"Expected fussen_bank.L4 ({sFsL4Mod:F2}) > 15.0 and > blacksteel.L1 ({sBsL1Mod:F2}) on moderate-slot board (unboundPlace={bestModeratePlaceTotal:F2})");

            // 强移位盘面 vs 无资源对照盘面：在消除空区跳变干扰的中等盘面对比 PureOriginium 移位增分，并验证 richMoveView 上 blacksteel.L2 > blacksteel.L1
            var modMoveRichView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(moderateView));
            modMoveRichView.GameId = "self-test-blacksteel-mod-rich";
            foreach (var region in headless.MapQuery.Map.Regions ?? Enumerable.Empty<MapRegionDefinition>())
            {
                if (region == null) continue;
                string padLocId = region.LocationIds != null && region.LocationIds.Count > 0 ? region.LocationIds[0] : string.Empty;
                string padRouteId = string.IsNullOrEmpty(padLocId) && region.RouteIds != null && region.RouteIds.Count > 0 ? region.RouteIds[0] : string.Empty;
                if (string.IsNullOrEmpty(padLocId) && string.IsNullOrEmpty(padRouteId)) continue;
                for (int k = 6; k < 8; k++)
                {
                    modMoveRichView.Map.Influences.Add(new InfluencePlacementView
                    {
                        InfluenceId = $"opp_reg_{padLocId}_{padRouteId}_{k}",
                        PlayerId = 2,
                        LocationId = padLocId,
                        RouteId = padRouteId,
                        SlotId = $"region_pad_extra_{padLocId}_{padRouteId}_{k}"
                    });
                }
            }
            modMoveRichView.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "own_low_1", PlayerId = 1, LocationId = lowLoc.LocationId, SlotId = InfluenceService.GetLocationSlotId(lowLoc.LocationId, 0) });
            modMoveRichView.Map.Influences.Add(new InfluencePlacementView { InfluenceId = "own_low_2", PlayerId = 1, LocationId = lowLoc.LocationId, SlotId = InfluenceService.GetLocationSlotId(lowLoc.LocationId, 1) });
            var modMovePlainView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(modMoveRichView));
            modMovePlainView.GameId = "self-test-blacksteel-mod-plain";
            modMoveRichView.Map.ResourceTokens.Add(new ResourceTokenView { LocationId = richLoc1.LocationId, ResourceType = ResourceType.PureOriginium, Amount = 2 });

            var modMoveRichObs = BotObservationBuilder.Build(modMoveRichView, 1);
            var modMovePlainObs = BotObservationBuilder.Build(modMovePlainView, 1);
            double sBsL2RichMove = spatial.EvaluateCandidateSpatialDelta(modMoveRichObs, bsL2Cand, vp);
            double sBsL2PlainMove = spatial.EvaluateCandidateSpatialDelta(modMovePlainObs, bsL2Cand, vp);
            double sBsL2Total = spTactical.ScoreCandidate(bsObs, bsL2Cand, null, null, null).FinalScore;
            double sBsL1Rich = spTactical.ScoreCandidate(bsObs, bsL1Cand, null, null, null).FinalScore;
            AssertTrue(sBsL2RichMove > sBsL2PlainMove + 0.5 && sBsL2Total > sBsL1Rich,
                $"Expected blacksteel.L2 to gain spatial move delta on PureOriginium board ({sBsL2RichMove:F2} vs plain {sBsL2PlainMove:F2}) and beat L1 ({sBsL2Total:F2} vs {sBsL1Rich:F2})");

            // 验证 Unbound Replace(1) 与 Remove(1) 不重复叠 17 / 9 底价
            var repCand = new BotCandidate
            {
                CandidateId = "ability:rep_1",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "ability_action",
                    SelfDelta = new AssetDelta { ReplaceInfluenceCount = 1 },
                    CoverageLevel = ValuationCoverageLevel.Full
                }
            };
            var remCand = new BotCandidate
            {
                CandidateId = "ability:rem_1",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "ability_action",
                    SelfDelta = new AssetDelta { RemoveInfluenceCount = 1 },
                    CoverageLevel = ValuationCoverageLevel.Full
                }
            };
            double repSpatial = spatial.EvaluateCandidateSpatialDelta(spObs, repCand, vp);
            double repTargetSpatial = spatial.EvaluateCandidateSpatialDelta(spObs, new BotCandidate
            {
                CandidateId = "answer:opp_1",
                Category = "interaction.effect.influence.replace.target",
                RequestKind = "effect.influence.replace.target",
                TargetId = "opp_1"
            }, vp);
            AssertTrue(Math.Abs((repSpatial + vp.GetEffectValue("influence.replace", 6)) - repTargetSpatial) < 1e-6,
                $"Expected unbound Replace=1 total to equal target replace value without double 17.0: unbound={repSpatial + 17.0:F4}, target={repTargetSpatial:F4}");

            double remSpatial = spatial.EvaluateCandidateSpatialDelta(spObs, remCand, vp);
            double remTargetSpatial = spatial.EvaluateCandidateSpatialDelta(spObs, new BotCandidate
            {
                CandidateId = "answer:opp_1",
                Category = "interaction.effect.influence.remove.target",
                RequestKind = "effect.influence.remove.target",
                TargetId = "opp_1"
            }, vp);
            AssertTrue(Math.Abs((remSpatial + vp.GetEffectValue("influence.remove", 6)) - remTargetSpatial) < 1e-6,
                $"Expected unbound Remove=1 total to equal target remove value without double 9.0: unbound={remSpatial + 9.0:F4}, target={remTargetSpatial:F4}");
        }

        private static void TestLayer2CityStyleAndEnterpriseOverflowInvariants()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 20261210,
                GameId = "self-test-l2-style-overflow",
                FastMode = true,
                FullValidationMode = false
            });

            var coord = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            var initPolicy = new TacticalDecisionService(headless.MapQuery, ValueProfileFactory.CreateDefault(), new TacticalScoringOptions());
            for (int p = 1; p <= 4; p++)
                coord.RegisterBotSeat(p, initPolicy, 20261210 * 31 + p, headless.Session.State.GameId);
            for (int step = 0; step < 220 && headless.Session.State.Phase != GamePhase.ActionRound1; step++)
            {
                bool moved = false;
                for (int p = 1; p <= 4 && headless.Session.State.Phase != GamePhase.ActionRound1; p++)
                {
                    if (coord.TryStepSingleSeat(headless.Session, p, out _, out var stepOutcome) && stepOutcome?.Accepted == true)
                        moved = true;
                }
                if (!moved) break;
            }
            AssertTrue(headless.Session.State.Phase == GamePhase.ActionRound1,
                $"Expected enterprise session to reach ActionRound1, got {headless.Session.State.Phase}");

            var registry = headless.EffectRegistry;
            var mapQuery = headless.MapQuery;
            var defs = headless.ActiveCatalog.ContentDefinitions;
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var analyzer = new EffectSpecValuationAnalyzer(mapQuery);
            var entFac = new EnterpriseAndFacilityValuationService(registry, analyzer);
            var spatial = new SpatialValuationService(mapQuery);
            var adapter = new BotCandidateAdapter(mapQuery, defs, headless.ActiveCatalog.TextCatalog, registry);
            var previewState = GameStateCloneService.DeepClone(headless.Session.State);
            if (previewState.ContentDefinitions == null) previewState.ContentDefinitions = defs;
            if (previewState.EffectRuntime == null) previewState.EffectRuntime = new EffectRuntimeState();

            int curPid = previewState.CurrentPlayerId;
            var arView = headless.Session.ProjectFor(GameStateViewer.Player(curPid));
            var curPlayerView = arView.Players.Single(p => p.PlayerId == curPid);
            curPlayerView.Resources = new ResourceSet { Originium = 8, OriginiumShard = 10, Iron = 8, GoldVoucher = 15 };
            curPlayerView.InfluenceSupply = 15;
            curPlayerView.UsedCharacterThisRound = false;
            arView.Round = 4;
            arView.HasAbilityActionCatalog = true;

            // 1. 复合动力系统：1 换 1 外壳不误计 ExtraActionCount；仅沿途航道真实有空位且出城后仍有余量时才计入放子空间收益
            AssertTrue(registry.TryPreviewAbilityActionSpecs(
                    previewState,
                    new AbilitySourceRef { AbilityId = "city_styles.composite", DefinitionId = "city_style_composite_power_system", AuthorizedPlayerId = curPid },
                    "special_action.city_style.composite_power_system",
                    null, out var compCost, out var compBody, out var compAfter),
                "Failed to preview composite_power_system");
            var compSum = new CandidateEffectSummary();
            if (compCost != null && compCost.Count > 0)
                EffectSpecValuationAnalyzer.MergeSummary(compSum, analyzer.AnalyzeSpecs(compCost, arView, curPid, 4, vp, defaultAsCost: true, effectRegistry: registry, previewState: previewState));
            EffectSpecValuationAnalyzer.MergeSummary(compSum, analyzer.AnalyzeSpecs(compBody, arView, curPid, 4, vp, effectRegistry: registry, previewState: previewState, outerConsumesMainAction: true));
            if (compAfter != null && compAfter.Count > 0)
                EffectSpecValuationAnalyzer.MergeSummary(compSum, analyzer.AnalyzeSpecs(compAfter, arView, curPid, 4, vp, effectRegistry: registry, previewState: previewState));
            AssertTrue(compSum.ExtraActionCount == 0 && compSum.HasTraversedRoutePlacement && compSum.UnboundCityMoveCount == 1,
                $"Expected composite_power_system with outerConsumesMainAction to have ExtraActionCount=0, HasTraversedRoutePlacement=true, UnboundCityMoveCount=1, got extra={compSum.ExtraActionCount} route={compSum.HasTraversedRoutePlacement} move={compSum.UnboundCityMoveCount}");

            var routeBaseView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(arView));
            var startLoc = mapQuery.Map.Locations.First(l => l.CanDockCity && mapQuery.Map.Routes.Any(r => r != null && r.InfluenceSlotCount > 0 && (r.FromLocationId == l.LocationId || r.ToLocationId == l.LocationId)));
            routeBaseView.Players.Single(p => p.PlayerId == curPid).CityLocationId = startLoc.LocationId;
            var adjRoutes = mapQuery.Map.Routes.Where(r => r != null && (r.FromLocationId == startLoc.LocationId || r.ToLocationId == startLoc.LocationId)).ToList();
            routeBaseView.Map.Influences.RemoveAll(inf => adjRoutes.Any(r => r.RouteId == inf.RouteId));
            var compProbeCand = new BotCandidate
            {
                CandidateId = "ability:comp_route_probe",
                Category = "ability_action",
                EffectSummary = compSum
            };
            double openRouteSpatial = spatial.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(routeBaseView, curPid), compProbeCand, vp);

            var blockedRouteView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(routeBaseView));
            foreach (var r in adjRoutes)
            {
                if (r == null) continue;
                for (int s = 0; s < r.InfluenceSlotCount; s++)
                {
                    blockedRouteView.Map.Influences.Add(new InfluencePlacementView
                    {
                        InfluenceId = $"blk_{r.RouteId}_{s}",
                        PlayerId = curPid == 1 ? 2 : 1,
                        RouteId = r.RouteId,
                        SlotId = InfluenceService.GetRouteSlotId(r.RouteId, s)
                    });
                }
            }
            double blockedRouteSpatial = spatial.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(blockedRouteView, curPid), compProbeCand, vp);

            var lowSupplyView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(routeBaseView));
            lowSupplyView.Players.Single(p => p.PlayerId == curPid).InfluenceSupply = 1;
            double lowSupplySpatial = spatial.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(lowSupplyView, curPid), compProbeCand, vp);
            AssertTrue(openRouteSpatial > blockedRouteSpatial + 0.5 && openRouteSpatial > lowSupplySpatial + 0.5,
                $"Expected open route + spare supply spatial ({openRouteSpatial:F2}) > blocked ({blockedRouteSpatial:F2}) and low-supply ({lowSupplySpatial:F2})");

            // 2. 高效移动管理体系：不重复双扣 4 碎（精确 -3 碎），且 2 跳空间估值优于 1 跳到达远端至纯源石点
            AssertTrue(registry.TryPreviewAbilityActionSpecs(
                    previewState,
                    new AbilitySourceRef { AbilityId = "city_styles.efficient", DefinitionId = "city_style_efficient_mobile_management_system", AuthorizedPlayerId = curPid },
                    "special_action.city_style.efficient_mobile_management_system",
                    null, out var effCost, out var effBody, out var effAfter),
                "Failed to preview efficient_mobile_management_system");
            var effSum = new CandidateEffectSummary();
            if (effCost != null && effCost.Count > 0)
                EffectSpecValuationAnalyzer.MergeSummary(effSum, analyzer.AnalyzeSpecs(effCost, arView, curPid, 4, vp, defaultAsCost: true, effectRegistry: registry, previewState: previewState));
            if (effBody != null && effBody.Count > 0)
                EffectSpecValuationAnalyzer.MergeSummary(effSum, analyzer.AnalyzeSpecs(effBody, arView, curPid, 4, vp, effectRegistry: registry, previewState: previewState, outerConsumesMainAction: true));
            if (effAfter != null && effAfter.Count > 0)
                EffectSpecValuationAnalyzer.MergeSummary(effSum, analyzer.AnalyzeSpecs(effAfter, arView, curPid, 4, vp, effectRegistry: registry, previewState: previewState));
            AssertTrue(effSum.SelfDelta.OriginiumShard == -3 && effSum.UnboundCityMoveCount == 2 && effSum.ExtraActionCount == 1,
                $"Expected efficient_mobile_management_system SelfShard=-3 (not -7), moves=2, extra=1 (only 2nd move is bonus), got shard={effSum.SelfDelta.OriginiumShard}, moves={effSum.UnboundCityMoveCount}, extra={effSum.ExtraActionCount}");

            string hop0 = startLoc.LocationId;
            var adj1Ids = mapQuery.GetAdjacentLocations(hop0).Where(l => l != null && l.CanDockCity).Select(l => l.LocationId).ToHashSet(StringComparer.Ordinal);
            var hop2Candidate = mapQuery.Map.Locations.FirstOrDefault(l =>
                l != null && l.CanDockCity && l.LocationId != hop0 && !adj1Ids.Contains(l.LocationId) &&
                mapQuery.GetAdjacentLocations(l.LocationId).Any(n => n != null && adj1Ids.Contains(n.LocationId)));
            AssertTrue(hop2Candidate != null, "Expected map to have a distance-2 dockable city location");

            var twoHopView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(routeBaseView));
            twoHopView.Map.ResourceTokens.Clear();
            twoHopView.Map.RoadRouteIds.Clear();
            twoHopView.Map.OpenLocationIds = mapQuery.Map.Locations.Select(l => l.LocationId).ToList();
            twoHopView.Map.ResourceTokens.Add(new ResourceTokenView
            {
                LocationId = hop2Candidate.LocationId,
                ResourceType = ResourceType.PureOriginium,
                Amount = 2
            });
            twoHopView.Players.Single(p => p.PlayerId == curPid).CityLocationId = hop0;
            var twoHopObs = BotObservationBuilder.Build(twoHopView, curPid);
            double oneHopSpatial = spatial.EvaluateCandidateSpatialDelta(twoHopObs, new BotCandidate
            {
                CandidateId = "probe:one_hop",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary { UnboundCityMoveCount = 1, CoverageLevel = ValuationCoverageLevel.Full }
            }, vp);
            double twoHopSpatial = spatial.EvaluateCandidateSpatialDelta(twoHopObs, new BotCandidate
            {
                CandidateId = "probe:two_hop",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary { UnboundCityMoveCount = 2, CoverageLevel = ValuationCoverageLevel.Full }
            }, vp);
            AssertTrue(twoHopSpatial > oneHopSpatial + 1.0,
                $"Expected 2-hop spatial move ({twoHopSpatial:F2}) > 1-hop ({oneHopSpatial:F2}) toward distance-2 PureOriginium");

            // 3 & 4. 拓荒指挥中枢先手/非先手/已出牌判断 + LocksCharacterCard AR1 vs AR2 真实惩罚
            string coveredId = curPlayerView.CoveredCharacterCardId;
            if (!string.IsNullOrEmpty(coveredId))
            {
                var covItem = arView.ItemZones?.Items?.FirstOrDefault(i => i != null && i.ItemId == coveredId);
                if (covItem != null) covItem.DefinitionId = "mountain";
            }
            var hubAction = new AbilityActionOption
            {
                OptionId = "opt_pioneer_hub",
                ActionId = "special_action.city_style.pioneer_command_hub",
                EntryKind = "special",
                Enabled = true,
                RequestRef = new AbilityActionRequestRef { AnsweringPlayerId = curPid },
                VersionRef = new AbilityVersionRef { ContentPackHash = arView.ContentPackHash ?? string.Empty },
                SourceRef = new AbilitySourceRef
                {
                    AbilityId = "city_style_pioneer_command_hub.special",
                    DefinitionId = "city_style_pioneer_command_hub",
                    AuthorizedPlayerId = curPid
                }
            };
            var secAction = new AbilityActionOption
            {
                OptionId = "opt_source_stone_hub",
                ActionId = "special_action.city_style.source_stone_industrial_hub",
                EntryKind = "special",
                Enabled = true,
                RequestRef = new AbilityActionRequestRef { AnsweringPlayerId = curPid },
                VersionRef = new AbilityVersionRef { ContentPackHash = arView.ContentPackHash ?? string.Empty },
                SourceRef = new AbilitySourceRef
                {
                    AbilityId = "city_styles.source_stone",
                    DefinitionId = "city_style_source_stone_industrial_hub",
                    AuthorizedPlayerId = curPid
                }
            };

            int synthRev = 1000;
            GameStateView MakeActionRoundSpecialView(int startPid, bool usedChar, GamePhase phase)
            {
                var v = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(arView));
                v.StateRevision = arView.StateRevision + (++synthRev);
                v.StartPlayerId = startPid;
                v.Phase = phase;
                v.ActionRound = phase == GamePhase.ActionRound2 ? 2 : 1;
                v.CurrentPlayerId = curPid;
                var pl = v.Players.Single(p => p.PlayerId == curPid);
                pl.ActedMainActionThisTurn = false;
                pl.UsedCharacterThisRound = usedChar;
                pl.HasCoveredCharacterCard = true;
                v.AbilityActions = new List<AbilityActionOption> { hubAction, secAction };
                return v;
            }

            int nonStartPid = curPid == 1 ? 2 : 1;
            var hubStartView = MakeActionRoundSpecialView(curPid, usedChar: false, GamePhase.ActionRound2);
            var hubNonStartView = MakeActionRoundSpecialView(nonStartPid, usedChar: false, GamePhase.ActionRound2);
            var hubUsedView = MakeActionRoundSpecialView(nonStartPid, usedChar: true, GamePhase.ActionRound2);
            var hubStartCand = adapter.EnumerateCandidates(BotObservationBuilder.Build(hubStartView, curPid), valueProfileService: vp)
                .Single(c => c.CandidateId == "ability:opt_pioneer_hub");
            var hubNonStartCand = adapter.EnumerateCandidates(BotObservationBuilder.Build(hubNonStartView, curPid), valueProfileService: vp)
                .Single(c => c.CandidateId == "ability:opt_pioneer_hub");
            var hubUsedCand = adapter.EnumerateCandidates(BotObservationBuilder.Build(hubUsedView, curPid), valueProfileService: vp)
                .Single(c => c.CandidateId == "ability:opt_pioneer_hub");
            AssertTrue(!hubStartCand.EffectSummary.GrantsActionRoundCharacterDoubleUse &&
                       hubNonStartCand.EffectSummary.GrantsActionRoundCharacterDoubleUse &&
                       !hubNonStartCand.EffectSummary.ActionRoundDoubleUseFallbackAdded &&
                       !hubUsedCand.EffectSummary.GrantsActionRoundCharacterDoubleUse &&
                       hubNonStartCand.EffectSummary.MechanismScoreBonus >= hubStartCand.EffectSummary.MechanismScoreBonus + 5.0 &&
                       hubUsedCand.EffectSummary.MechanismScoreBonus <= hubStartCand.EffectSummary.MechanismScoreBonus + 1e-6,
                $"Pioneer command hub invariant failed: start={hubStartCand.EffectSummary.MechanismScoreBonus:F2} (grant={hubStartCand.EffectSummary.GrantsActionRoundCharacterDoubleUse}), nonStart={hubNonStartCand.EffectSummary.MechanismScoreBonus:F2} (grant={hubNonStartCand.EffectSummary.GrantsActionRoundCharacterDoubleUse}), used={hubUsedCand.EffectSummary.MechanismScoreBonus:F2}");

            var lockAr1View = MakeActionRoundSpecialView(nonStartPid, usedChar: false, GamePhase.ActionRound1);
            var lockAr2View = MakeActionRoundSpecialView(nonStartPid, usedChar: false, GamePhase.ActionRound2);
            var lockAr1Cand = adapter.EnumerateCandidates(BotObservationBuilder.Build(lockAr1View, curPid), valueProfileService: vp)
                .Single(c => c.CandidateId == "ability:opt_source_stone_hub");
            var lockAr2Cand = adapter.EnumerateCandidates(BotObservationBuilder.Build(lockAr2View, curPid), valueProfileService: vp)
                .Single(c => c.CandidateId == "ability:opt_source_stone_hub");
            AssertTrue(lockAr1Cand.EffectSummary.MechanismScoreBonus - lockAr2Cand.EffectSummary.MechanismScoreBonus >= 10.0,
                $"Expected LocksCharacterCard AR1 ({lockAr1Cand.EffectSummary.MechanismScoreBonus:F2}) to beat AR2 ({lockAr2Cand.EffectSummary.MechanismScoreBonus:F2}) by >= 10.0");

            // 5. 雷神 L3 Pay(2碎)->Build 溢出动数传播：不剪枝归零，且升级进步增分随 overflowActionValue 提升
            AssertTrue(registry.TryPreviewEnterpriseAbilitySpecs(
                    previewState, curPid, string.Empty, "enterprise.raythean.level_3.special", out var rayL3Specs) &&
                rayL3Specs != null && rayL3Specs.Count > 0,
                "Failed to preview enterprise.raythean.level_3.special");
            var rayL3Sum = analyzer.AnalyzeSpecs(
                rayL3Specs, arView, curPid, 4, vp,
                effectRegistry: registry, previewState: previewState, overflowActionValue: 18.0);
            double rayL3Net = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(rayL3Sum, vp, arView, curPid, 4, overflowActionValue: 18.0);
            AssertTrue(rayL3Net > 0.0 && rayL3Sum.SelfDelta.BuildFacilityCount >= 1,
                $"Expected raythean.L3 at overflow=18.0 not to prune to 0, got net={rayL3Net:F2}, builds={rayL3Sum.SelfDelta.BuildFacilityCount}");

            var entStates = new List<EnterpriseSeatState> { new EnterpriseSeatState("ent_ray_test", "enterprise.raythean", 2) };
            double prog10 = entFac.EvaluateBestEnterpriseUpgradeProgressionDelta(previewState, arView, curPid, entStates, vp, 1, overflowActionValue: 10.0);
            double prog18 = entFac.EvaluateBestEnterpriseUpgradeProgressionDelta(previewState, arView, curPid, entStates, vp, 1, overflowActionValue: 18.0);
            AssertTrue(prog18 > prog10 + 0.5,
                $"Expected higher overflowActionValue (18.0 vs 10.0) to raise Raythean L2->L3 progression delta, got prog18={prog18:F2} vs prog10={prog10:F2}");
        }

        private static void TestLayer3TempoVariationsAndCityStyleBoardPlan()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 20261211,
                GameId = "self-test-l3-tempo-board",
                FastMode = true,
                FullValidationMode = false
            });

            var registry = headless.EffectRegistry;
            var mapQuery = headless.MapQuery;
            var defs = headless.ActiveCatalog.ContentDefinitions;
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var analyzer = new EffectSpecValuationAnalyzer(mapQuery);
            var entFac = new EnterpriseAndFacilityValuationService(registry, analyzer);
            var inspector = new ContentCapabilityInspector(defs, registry, analyzer, entFac);
            var adapter = new BotCandidateAdapter(mapQuery, defs, headless.ActiveCatalog.TextCatalog, registry);
            var strategicSvc = new StrategicContextService(mapQuery, vp, headless.ActiveCatalog.TextCatalog, registry, defs);
            var spatial = new SpatialValuationService(mapQuery);

            var previewState = GameStateCloneService.DeepClone(headless.Session.State);
            if (previewState.ContentDefinitions == null) previewState.ContentDefinitions = defs;
            if (previewState.EffectRuntime == null) previewState.EffectRuntime = new EffectRuntimeState();

            // 找一个距离红区 >= 2 的城市起点与一个红区位置
            var farLoc = mapQuery.Map.Locations.First(l => l.CanDockCity && spatial.GetDistanceToRedZone(l.LocationId) >= 2);
            string facBlue = defs.Facilities.First(f => string.Equals(f.Color, "blue", StringComparison.OrdinalIgnoreCase)).FacilityId;
            string facRed = defs.Facilities.First(f => string.Equals(f.Color, "red", StringComparison.OrdinalIgnoreCase)).FacilityId;
            string facYellow = defs.Facilities.First(f => string.Equals(f.Color, "yellow", StringComparison.OrdinalIgnoreCase)).FacilityId;

            // 1. 复合动力 R2 AR1 变奏 + 燃料预留
            var compView = new GameStateView
            {
                GameId = "st-l3-comp-rush",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = previewState.MapId,
                ContentPackHash = previewState.ContentPackHash,
                RuleConfiguration = new GameRuleConfiguration { EnabledExpansionIds = new List<string> { "core", "enterprise" } },
                Round = 2,
                ActionRound = 1,
                Phase = GamePhase.ActionRound1,
                CurrentPlayerId = 1,
                StateRevision = 50,
                Decks = new PublicDeckStateView
                {
                    PublicCityStyleSupplyIds = new List<string> { "city_style_composite_power_system" }
                },
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView
                    {
                        PlayerId = 1,
                        CityLocationId = farLoc.LocationId,
                        InfluenceSupply = 15,
                        Resources = new ResourceSet { Originium = 4, OriginiumShard = 3, Iron = 2, GoldVoucher = 6 }
                    }
                },
                Map = new PublicMapStateView
                {
                    Facilities = new List<FacilityPlacementView>
                    {
                        new FacilityPlacementView { PlayerId = 1, FacilityCardId = facYellow, CityBoardSlotIndex = 0 },
                        new FacilityPlacementView { PlayerId = 1, FacilityCardId = facRed, CityBoardSlotIndex = 3 }
                    }
                }
            };
            var compCtx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(compView, 1));
            AssertTrue(compCtx.TempoVariation != null &&
                       compCtx.TempoVariation.Kind == TempoVariationKind.CompositePowerRush &&
                       compCtx.TempoVariation.TargetStyleId == "city_style_composite_power_system" &&
                       compCtx.TempoVariation.TargetDeclareRound == 2 &&
                       compCtx.TempoVariation.TargetDeclareActionRound == 1,
                $"Expected CompositePowerRush targeting R2 AR1, got kind={compCtx.TempoVariation?.Kind}, style={compCtx.TempoVariation?.TargetStyleId}, r={compCtx.TempoVariation?.TargetDeclareRound}");
            AssertTrue(compCtx.Consumption != null &&
                       compCtx.Consumption.ReservedOriginium >= 2 &&
                       compCtx.Consumption.ReservedShard >= 1 &&
                       compCtx.Consumption.ReservedIron >= 1,
                $"Expected CompositePowerRush to reserve fuel in ConsumptionExpectation, got ori={compCtx.Consumption?.ReservedOriginium}, shard={compCtx.Consumption?.ReservedShard}, iron={compCtx.Consumption?.ReservedIron}");

            // 2. 速建三军工变奏（TargetDeclareCounts["city_style_military_industrial_area"] == 3）
            var milView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(compView));
            milView.GameId = "st-l3-triple-mil";
            milView.Round = 4;
            milView.StateRevision = 51;
            milView.Decks.PublicCityStyleSupplyIds = new List<string> { "city_style_military_industrial_area" };
            milView.Map.Facilities = new List<FacilityPlacementView>
            {
                new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 0 }
            };
            var milCtx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(milView, 1));
            AssertTrue(milCtx.TempoVariation != null &&
                       milCtx.TempoVariation.Kind == TempoVariationKind.TripleMilitaryEngine &&
                       milCtx.StyleBoardPlan != null &&
                       milCtx.StyleBoardPlan.TargetDeclareCounts.TryGetValue("city_style_military_industrial_area", out int milTarget) &&
                       milTarget == 3,
                $"Expected TripleMilitaryEngine with target declare count 3, got kind={milCtx.TempoVariation?.Kind}, target={milCtx.StyleBoardPlan?.TargetDeclareCounts.GetValueOrDefault("city_style_military_industrial_area", -1)}");

            // 3. 4x3 拼板保护：无临时聚居点时，物资中继站重叠主样式保留槽位不得提前消耗面板
            var baseCoord = new BotSeatCoordinator(mapQuery, defs, headless.ActiveCatalog.TextCatalog, registry);
            var basePolicy = new TacticalDecisionService(mapQuery, vp.Profile, new TacticalScoringOptions());
            var coreSessionHeadless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise" },
                ExplicitSeed = 20261212,
                GameId = "st-l3-board-protect",
                FastMode = true,
                FullValidationMode = false
            });
            for (int p = 1; p <= 4; p++)
                baseCoord.RegisterBotSeat(p, basePolicy, 20261212 * 31 + p, coreSessionHeadless.Session.State.GameId);
            for (int step = 0; step < 220 && coreSessionHeadless.Session.State.Phase != GamePhase.ActionRound1; step++)
            {
                bool moved = false;
                for (int p = 1; p <= 4 && coreSessionHeadless.Session.State.Phase != GamePhase.ActionRound1; p++)
                {
                    if (baseCoord.TryStepSingleSeat(coreSessionHeadless.Session, p, out _, out var outc) && outc?.Accepted == true)
                        moved = true;
                }
                if (!moved) break;
            }
            AssertTrue(coreSessionHeadless.Session.State.Phase == GamePhase.ActionRound1,
                $"Expected enterprise protect session to reach ActionRound1, got {coreSessionHeadless.Session.State.Phase}");

            int protPid = coreSessionHeadless.Session.State.CurrentPlayerId;
            var protView = GameStateViewProjector.ProjectForPlayer(coreSessionHeadless.Session.State, protPid, registry);
            protView.Round = 3;
            protView.ItemZones = new ItemZoneStateView();
            protView.Decks.PublicCityStyleSupplyIds = new List<string>
            {
                "city_style_core_commercial_area",
                "city_style_material_relay_station"
            };
            protView.Map.Facilities.RemoveAll(f => f.PlayerId == protPid);
            protView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = protPid, FacilityCardId = facBlue, CityBoardSlotIndex = 0 });
            protView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = protPid, FacilityCardId = facBlue, CityBoardSlotIndex = 1 });
            protView.Map.Facilities.Add(new FacilityPlacementView { PlayerId = protPid, FacilityCardId = facYellow, CityBoardSlotIndex = 4 });
            var protObs = BotObservationBuilder.Build(protView, protPid);
            var protCtx = strategicSvc.UpdateIfNeeded(null, protObs);
            AssertTrue(protCtx.StyleBoardPlan != null &&
                       protCtx.StyleBoardPlan.ExpectedWildcardCount == 0 &&
                       protCtx.StyleBoardPlan.PrimaryPlannedStyleId == "city_style_core_commercial_area" &&
                       protCtx.StyleBoardPlan.ProtectBoardFromSmallConsume &&
                       protCtx.StyleBoardPlan.ReservedPrimarySlots.Contains(0) &&
                       protCtx.StyleBoardPlan.ReservedPrimarySlots.Contains(1),
                $"Expected board protection for core_commercial_area slots [0,1,2], got wild={protCtx.StyleBoardPlan?.ExpectedWildcardCount}, primary={protCtx.StyleBoardPlan?.PrimaryPlannedStyleId}, prot={protCtx.StyleBoardPlan?.ProtectBoardFromSmallConsume}");
            var coreAdapter = new BotCandidateAdapter(mapQuery, coreSessionHeadless.ActiveCatalog.ContentDefinitions, coreSessionHeadless.ActiveCatalog.TextCatalog, coreSessionHeadless.EffectRegistry);
            var protDeclCand = coreAdapter.EnumerateCandidates(protObs, valueProfileService: vp, strategicContext: protCtx)
                .FirstOrDefault(c => c.Category == "declare_city_style" && c.TargetId == "city_style_material_relay_station");
            AssertTrue(protDeclCand != null && protDeclCand.EffectSummary.MechanismScoreBonus <= -10.0,
                $"Expected overlapping small style declaration to be penalized (<= -10.0), got {protDeclCand?.EffectSummary?.MechanismScoreBonus:F2}");

            // 4. 城建开拓区（5 分 L1）：识别为宣了不亏的高分纯/半纯宣告样式
            var frontierFeat = inspector.InspectCityStyle(previewState, compView, 1, 3, "city_style_city_construction_frontier", vp, 10.0);
            AssertTrue(frontierFeat.IsDeclareOnlyStyle && !frontierFeat.IsEngineStyle && frontierFeat.Score == 5,
                $"Expected city_style_city_construction_frontier to classify as DeclareOnly 5-VP style, got declOnly={frontierFeat.IsDeclareOnlyStyle}, engine={frontierFeat.IsEngineStyle}, score={frontierFeat.Score}");

            // 5. II 级 2 次有限次数保留阈值（R3 剩 1 次扣 -8 分，R8 放行无扣分）
            var l2State = GameStateCloneService.DeepClone(coreSessionHeadless.Session.State);
            var l2View = GameStateViewProjector.ProjectForPlayer(l2State, protPid, coreSessionHeadless.EffectRegistry);
            var l2Player = l2View.Players.Single(p => p.PlayerId == protPid);
            l2Player.Resources = new ResourceSet { Originium = 6, OriginiumShard = 6, Iron = 6, GoldVoucher = 10 };
            l2Player.UsedCharacterThisRound = false;
            l2Player.HasCoveredCharacterCard = true;
            l2Player.DeclaredCityStyles = new List<CityStyleDeclarationView>
            {
                new CityStyleDeclarationView
                {
                    DeclarationId = "decl_l2_test",
                    CityStyleItemId = "item_l2_src",
                    CityStyleId = "city_style_source_stone_industrial_hub",
                    UnlockedSpecialActionId = "special_action.city_style.source_stone_industrial_hub",
                    MarkerArea = CityStyleMarkerAreas.UsesOne,
                    RemainingSpecialActionUses = 1,
                    UsedCityBoardSlotIndexes = new List<int> { 0, 3, 4, 6, 7, 8 }
                }
            };
            l2Player.DeclaredCityStyleIds = new List<string> { "city_style_source_stone_industrial_hub" };
            l2Player.CityStyleUsedSlotIndexes = new List<int> { 0, 3, 4, 6, 7, 8 };
            l2View.AbilityActions = new List<AbilityActionOption>
            {
                new AbilityActionOption
                {
                    OptionId = "opt_l2_src",
                    ActionId = "special_action.city_style.source_stone_industrial_hub",
                    EntryKind = "special",
                    Enabled = true,
                    RequestRef = new AbilityActionRequestRef { AnsweringPlayerId = protPid },
                    VersionRef = new AbilityVersionRef { ContentPackHash = l2View.ContentPackHash ?? string.Empty },
                    SourceRef = new AbilitySourceRef
                    {
                        AbilityId = "city_styles.source_stone",
                        DefinitionId = "city_style_source_stone_industrial_hub",
                        AuthorizedPlayerId = protPid
                    }
                }
            };
            var l2R3View = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(l2View));
            l2R3View.Round = 3;
            l2R3View.Phase = GamePhase.ActionRound1;
            l2R3View.StateRevision = l2View.StateRevision + 101;
            var l2R8View = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(l2View));
            l2R8View.Round = 8;
            l2R8View.Phase = GamePhase.ActionRound1;
            l2R8View.StateRevision = l2View.StateRevision + 102;
            var l2R3Cand = coreAdapter.EnumerateCandidates(BotObservationBuilder.Build(l2R3View, protPid), valueProfileService: vp)
                .Single(c => c.CandidateId == "ability:opt_l2_src");
            var l2R8Cand = coreAdapter.EnumerateCandidates(BotObservationBuilder.Build(l2R8View, protPid), valueProfileService: vp)
                .Single(c => c.CandidateId == "ability:opt_l2_src");
            AssertTrue(l2R8Cand.EffectSummary.MechanismScoreBonus - l2R3Cand.EffectSummary.MechanismScoreBonus >= 7.0,
                $"Expected finite-charge Level-2 retention penalty on last charge at R3 vs free use at R8 (>=7.0 diff), got R3={l2R3Cand.EffectSummary.MechanismScoreBonus:F2}, R8={l2R8Cand.EffectSummary.MechanismScoreBonus:F2}");

            // 6. 马丁（M13）第三层独立节奏：先宣告后叠建（PreferDeclareBeforeOverlay）与 R2 双核塔前压低分黄城市化
            var entHeadless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 20261213,
                GameId = "self-test-l3-martin",
                FastMode = true,
                FullValidationMode = false
            });
            var entStrategicSvc = new StrategicContextService(
                entHeadless.MapQuery, vp, entHeadless.ActiveCatalog.TextCatalog,
                entHeadless.EffectRegistry, entHeadless.ActiveCatalog.ContentDefinitions);
            var martinCtx = entStrategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(new GameStateView
            {
                GameId = "st-l3-martin",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = entHeadless.Session.State.MapId,
                ContentPackHash = entHeadless.Session.State.ContentPackHash,
                RuleConfiguration = new GameRuleConfiguration
                {
                    RuleModeId = "entrepreneur",
                    EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" }
                },
                Round = 2,
                Phase = GamePhase.ActionRound1,
                CurrentPlayerId = 1,
                StateRevision = 88,
                Decks = new PublicDeckStateView
                {
                    PublicCityStyleSupplyIds = new List<string> { "city_style_military_industrial_area" }
                },
                Entrepreneurs = new EntrepreneurStateView
                {
                    Players = new List<EntrepreneurPlayerView>
                    {
                        new EntrepreneurPlayerView { PlayerId = 1, DefinitionId = "entrepreneur.ability.M13" }
                    }
                },
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = farLoc.LocationId, InfluenceSupply = 15, Resources = new ResourceSet() }
                },
                Map = new PublicMapStateView
                {
                    Facilities = new List<FacilityPlacementView>
                    {
                        new FacilityPlacementView { PlayerId = 1, FacilityCardId = facBlue, CityBoardSlotIndex = 0 }
                    }
                }
            }, 1));
            AssertTrue(martinCtx.EntrepreneurPlan != null &&
                       martinCtx.EntrepreneurPlan.HasBlueprintStackPlan &&
                       martinCtx.StyleBoardPlan != null &&
                       martinCtx.StyleBoardPlan.PreferDeclareBeforeOverlay &&
                       martinCtx.StyleBoardPlan.HoldLowScoreUrbanizationForDualTowers,
                $"Expected Martin R2 board plan PreferDeclareBeforeOverlay=true & HoldLowScoreUrbanizationForDualTowers=true, got bp={martinCtx.EntrepreneurPlan?.HasBlueprintStackPlan}, overlayDecl={martinCtx.StyleBoardPlan?.PreferDeclareBeforeOverlay}, holdYellow={martinCtx.StyleBoardPlan?.HoldLowScoreUrbanizationForDualTowers}");
        }

        private static void TestLayer3AllEntrepreneursIndependentRhythmPlans()
        {
            string contentRoot = Path.GetFullPath("Assets/StreamingAssets/Content/core");
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 20261214,
                GameId = "self-test-l3-entrepreneurs",
                FastMode = true,
                FullValidationMode = false
            });

            var vp = new ValueProfileService();
            var strategicSvc = new StrategicContextService(
                headless.MapQuery,
                vp,
                headless.ActiveCatalog.TextCatalog,
                headless.EffectRegistry,
                headless.ActiveCatalog.ContentDefinitions);
            var state = headless.Session.State;
            var distinctRegionLocs = headless.MapQuery.Map.Locations
                .Where(l => l != null && !string.IsNullOrEmpty(l.RegionId))
                .GroupBy(l => l.RegionId)
                .Select(g => g.First())
                .Take(2)
                .ToList();
            AssertTrue(distinctRegionLocs.Count >= 2, "Expected at least 2 distinct regions on map");
            string locA = distinctRegionLocs[0].LocationId;
            string locB = distinctRegionLocs[1].LocationId;

            GameStateView MakeEntView(string gameId, int round, int rev, string entDefId,
                List<EntrepreneurRoundSlotView> slots = null,
                List<InfluencePlacementView> infs = null,
                ItemZoneStateView itemZones = null)
            {
                return new GameStateView
                {
                    GameId = gameId,
                    ViewerRole = GameStateViewerRole.Player,
                    ViewerPlayerId = 1,
                    MapId = state.MapId,
                    ContentPackHash = state.ContentPackHash,
                    RuleConfiguration = new GameRuleConfiguration
                    {
                        RuleModeId = "entrepreneur",
                        EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" }
                    },
                    Round = round,
                    Phase = GamePhase.ActionRound1,
                    CurrentPlayerId = 1,
                    StateRevision = rev,
                    Entrepreneurs = new EntrepreneurStateView
                    {
                        Enabled = true,
                        Players = new List<EntrepreneurPlayerView>
                        {
                            new EntrepreneurPlayerView
                            {
                                PlayerId = 1,
                                DefinitionId = entDefId,
                                AbilityItemId = "ent_ability_p1",
                                RoundSlots = slots ?? new List<EntrepreneurRoundSlotView>()
                            }
                        }
                    },
                    Players = new List<PlayerStateView>
                    {
                        new PlayerStateView { PlayerId = 1, CityLocationId = locA, InfluenceSupply = 12, Resources = new ResourceSet { GoldVoucher = 20, PureOriginium = 2 } },
                        new PlayerStateView { PlayerId = 2, CityLocationId = locB, InfluenceSupply = 12, Resources = new ResourceSet() }
                    },
                    Map = new PublicMapStateView
                    {
                        Influences = infs ?? new List<InfluencePlacementView>()
                    },
                    ItemZones = itemZones ?? new ItemZoneStateView()
                };
            }

            // 1. T09（第五号企业家）：移除回收保管载体，彻底与 D09 声望引擎拆分
            var t09Ctx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(
                MakeEntView("st-ent-t09", 3, 101, "entrepreneur.ability.T09"), 1));
            AssertTrue(t09Ctx.EntrepreneurPlan != null &&
                       t09Ctx.EntrepreneurPlan.HasRemovalStorageEngine &&
                       !t09Ctx.EntrepreneurPlan.HasPrestigeEngine &&
                       !t09Ctx.EntrepreneurPlan.HoldPrestigeForDiscount &&
                       t09Ctx.ComboSynergy != null &&
                       t09Ctx.ComboSynergy.HasActiveRemoveOwnEngine &&
                       t09Ctx.ComboSynergy.RemoveOwnTriggerBonusPerUse >= 4.0,
                $"Expected T09 RemovalStorageEngine isolated from D09 with active remove-own bonus >=4.0, got remStore={t09Ctx.EntrepreneurPlan?.HasRemovalStorageEngine}, prestige={t09Ctx.EntrepreneurPlan?.HasPrestigeEngine}, bonus={t09Ctx.ComboSynergy?.RemoveOwnTriggerBonusPerUse:F2}");

            // 2. A01（艾格尼丝）：指令/双模式战术引擎与 R7 场上影响力多数冲刺
            var a01Ctx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(
                MakeEntView("st-ent-a01", 7, 102, "entrepreneur.ability.A01",
                    infs: new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "a_own_1", PlayerId = 1, LocationId = locA, SlotId = InfluenceService.GetLocationSlotId(locA, 0) },
                        new InfluencePlacementView { InfluenceId = "a_own_2", PlayerId = 1, LocationId = locB, SlotId = InfluenceService.GetLocationSlotId(locB, 0) },
                        new InfluencePlacementView { InfluenceId = "a_opp_1", PlayerId = 2, LocationId = locA, SlotId = InfluenceService.GetLocationSlotId(locA, 1) },
                        new InfluencePlacementView { InfluenceId = "a_opp_2", PlayerId = 2, LocationId = locB, SlotId = InfluenceService.GetLocationSlotId(locB, 1) }
                    }), 1));
            AssertTrue(a01Ctx.EntrepreneurPlan != null &&
                       a01Ctx.EntrepreneurPlan.HasTacticalCommandEngine &&
                       !a01Ctx.EntrepreneurPlan.HasPrestigeEngine &&
                       a01Ctx.EntrepreneurPlan.HasInfluenceMajorityFinalCheck &&
                       a01Ctx.EntrepreneurPlan.OwnBoardInfluenceCount == 2 &&
                       a01Ctx.EntrepreneurPlan.MaxOpponentBoardInfluenceCount == 2 &&
                       a01Ctx.EntrepreneurPlan.NeedInfluenceMajoritySprint,
                $"Expected A01 TacticalCommandEngine & R7 sprint when tied 2v2, got cmd={a01Ctx.EntrepreneurPlan?.HasTacticalCommandEngine}, sprint={a01Ctx.EntrepreneurPlan?.NeedInfluenceMajoritySprint}, own={a01Ctx.EntrepreneurPlan?.OwnBoardInfluenceCount}, opp={a01Ctx.EntrepreneurPlan?.MaxOpponentBoardInfluenceCount}");

            // 3. D09（蒂亚戈）：声望投资引擎动态计算金券预留（基础 4，激活 D03/D06 升至 >= 8）
            var d09BaseCtx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(
                MakeEntView("st-ent-d09-base", 4, 103, "entrepreneur.ability.D09"), 1));
            AssertTrue(d09BaseCtx.EntrepreneurPlan != null &&
                       d09BaseCtx.EntrepreneurPlan.HasPrestigeEngine &&
                       d09BaseCtx.EntrepreneurPlan.CleanupInvestmentGoldReserve >= 4 &&
                       d09BaseCtx.Consumption != null &&
                       d09BaseCtx.Consumption.ReservedGold >= d09BaseCtx.EntrepreneurPlan.CleanupInvestmentGoldReserve,
                $"Expected D09 base investment gold reserve >= 4, got {d09BaseCtx.EntrepreneurPlan?.CleanupInvestmentGoldReserve}");
            var d09RichCtx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(
                MakeEntView("st-ent-d09-rich", 4, 104, "entrepreneur.ability.D09",
                    slots: new List<EntrepreneurRoundSlotView>
                    {
                        new EntrepreneurRoundSlotView { RoundNumber = 3, ActiveFaceId = "D03" },
                        new EntrepreneurRoundSlotView { RoundNumber = 5, ActiveFaceId = "D06" }
                    }), 1));
            AssertTrue(d09RichCtx.EntrepreneurPlan != null &&
                       d09RichCtx.EntrepreneurPlan.CleanupInvestmentGoldReserve >= 8 &&
                       d09RichCtx.Consumption != null &&
                       d09RichCtx.Consumption.ReservedGold >= d09RichCtx.EntrepreneurPlan.CleanupInvestmentGoldReserve,
                $"Expected D09 with D03+D06 to reserve >= 8 gold, got reserve={d09RichCtx.EntrepreneurPlan?.CleanupInvestmentGoldReserve}, consGold={d09RichCtx.Consumption?.ReservedGold}");

            // 4. P09（保罗）：帮派循环、跨区块数统计、R5 收割与 P07 终局规则改写
            var gangItemZones = new ItemZoneStateView
            {
                Items = new List<ItemInstanceState>
                {
                    new ItemInstanceState { ItemId = "gang_1", TypeId = "entrepreneur.gang_marker", DefinitionId = "entrepreneur.gang_marker", OwnerSubject = ItemSubjectRef.Player(1) },
                    new ItemInstanceState { ItemId = "gang_2", TypeId = "entrepreneur.gang_marker", DefinitionId = "entrepreneur.gang_marker", OwnerSubject = ItemSubjectRef.Player(1) }
                }
            };
            var p09Infs = new List<InfluencePlacementView>
            {
                new InfluencePlacementView { InfluenceId = "gang_1", PlayerId = 1, LocationId = locA, SlotId = InfluenceService.GetLocationSlotId(locA, 0) },
                new InfluencePlacementView { InfluenceId = "gang_2", PlayerId = 1, LocationId = locB, SlotId = InfluenceService.GetLocationSlotId(locB, 0) }
            };
            var p09HarvestCtx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(
                MakeEntView("st-ent-p09-harv", 5, 105, "entrepreneur.ability.P09",
                    slots: new List<EntrepreneurRoundSlotView>
                    {
                        new EntrepreneurRoundSlotView { RoundNumber = 5, ActiveFaceId = "P05" }
                    },
                    infs: p09Infs,
                    itemZones: gangItemZones), 1));
            AssertTrue(p09HarvestCtx.EntrepreneurPlan != null &&
                       p09HarvestCtx.EntrepreneurPlan.HasGangRecycleLoop &&
                       p09HarvestCtx.EntrepreneurPlan.GangDistinctRegionCount == 2 &&
                       p09HarvestCtx.EntrepreneurPlan.HasGangHarvestAction,
                $"Expected P09 GangRecycleLoop, 2 distinct gang regions & P05 harvest, got loop={p09HarvestCtx.EntrepreneurPlan?.HasGangRecycleLoop}, regs={p09HarvestCtx.EntrepreneurPlan?.GangDistinctRegionCount}, harv={p09HarvestCtx.EntrepreneurPlan?.HasGangHarvestAction}");

            var p09EndgameCtx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(
                MakeEntView("st-ent-p09-end", 7, 106, "entrepreneur.ability.P09",
                    slots: new List<EntrepreneurRoundSlotView>
                    {
                        new EntrepreneurRoundSlotView { RoundNumber = 7, ActiveFaceId = "P07" }
                    },
                    infs: p09Infs,
                    itemZones: gangItemZones), 1));
            AssertTrue(p09EndgameCtx.EntrepreneurPlan != null &&
                       p09EndgameCtx.EntrepreneurPlan.HasGangResourceEndgameOverride,
                $"Expected P09 P07 endgame resource override active, got {p09EndgameCtx.EntrepreneurPlan?.HasGangResourceEndgameOverride}");

            // 5. M13（马丁）：R3 抉择 M08（单格叠高塔）vs M07（多格宽铺）分化
            var m13TallCtx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(
                MakeEntView("st-ent-m13-tall", 3, 107, "entrepreneur.ability.M13",
                    slots: new List<EntrepreneurRoundSlotView>
                    {
                        new EntrepreneurRoundSlotView { RoundNumber = 3, ActiveFaceId = "M08" }
                    }), 1));
            var m13WideCtx = strategicSvc.UpdateIfNeeded(null, BotObservationBuilder.Build(
                MakeEntView("st-ent-m13-wide", 3, 108, "entrepreneur.ability.M13",
                    slots: new List<EntrepreneurRoundSlotView>
                    {
                        new EntrepreneurRoundSlotView { RoundNumber = 3, ActiveFaceId = "M07" }
                    }), 1));
            AssertTrue(m13TallCtx.EntrepreneurPlan != null &&
                       m13TallCtx.EntrepreneurPlan.PreferTallSingleStack &&
                       !m13TallCtx.EntrepreneurPlan.PreferWideMultipleStacks &&
                       m13WideCtx.EntrepreneurPlan != null &&
                       m13WideCtx.EntrepreneurPlan.PreferWideMultipleStacks &&
                       !m13WideCtx.EntrepreneurPlan.PreferTallSingleStack,
                $"Expected M13 M08->Tall and M07->Wide, got M08=(tall={m13TallCtx.EntrepreneurPlan?.PreferTallSingleStack}, wide={m13TallCtx.EntrepreneurPlan?.PreferWideMultipleStacks}), M07=(tall={m13WideCtx.EntrepreneurPlan?.PreferTallSingleStack}, wide={m13WideCtx.EntrepreneurPlan?.PreferWideMultipleStacks})");
        }

        private static void TestLayer2FacilityEntryValuationFixes()
        {
            string contentRoot = HeadlessMatchSessionFactory.ResolveDefaultContentRoot();
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise" },
                ExplicitSeed = 1007,
                GameId = "self-test-l2-facility-entry",
                FastMode = true,
                FullValidationMode = false
            });

            var coord = new BotSeatCoordinator(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var initPolicy = new TacticalDecisionService(headless.MapQuery, vp.Profile, new TacticalScoringOptions());
            for (int p = 1; p <= 4; p++)
                coord.RegisterBotSeat(p, initPolicy, 1007 * 31 + p, headless.Session.State.GameId);
            for (int step = 0; step < 200 && headless.Session.State.Phase != GamePhase.ActionRound1; step++)
            {
                bool moved = false;
                for (int p = 1; p <= 4 && headless.Session.State.Phase != GamePhase.ActionRound1; p++)
                {
                    if (coord.TryStepSingleSeat(headless.Session, p, out _, out var stepOutcome) && stepOutcome?.Accepted == true)
                        moved = true;
                }
                if (!moved) break;
            }
            AssertTrue(headless.Session.State.Phase == GamePhase.ActionRound1,
                $"Expected enterprise session to reach ActionRound1, got {headless.Session.State.Phase}");

            var analyzer = new EffectSpecValuationAnalyzer(headless.MapQuery);
            var entFac = new EnterpriseAndFacilityValuationService(headless.EffectRegistry, analyzer);
            var tactical = new TacticalDecisionService(headless.MapQuery, vp.Profile, new TacticalScoringOptions());
            var spatial = new SpatialValuationService(headless.MapQuery);

            // 1. 附属能源设施（building_004）：按槽位预览，邻接强入场设施（如槽 0 上的护航调度中心 building_037）应显著高分，无相邻的远角槽 11 应为 Full 覆盖且 0 分、不走先验兜底
            var simAdj = GameStateCloneService.DeepClone(headless.Session.State);
            simAdj.Round = 3;
            AssertTrue(simAdj.Players[0].InfluenceSupply >= 2, "Expected player 1 starting supply >= 2");
            var escortItem = simAdj.ItemZones.Items.FirstOrDefault(i => i != null && (i.ItemId == "building_037" || i.DefinitionId == "building_037"));
            AssertTrue(escortItem != null, "Expected building_037 instance in game state");
            var slot0Zone = FacilityLayerQuery.ResolveCity(simAdj, 1).Single(c => c.SlotIndex == 0);
            escortItem.ZoneId = slot0Zone.CellZoneId;
            escortItem.ControllerSubject = ItemSubjectRef.Player(1);
            ItemZoneLegacyProjection.Bind(simAdj, clearLegacy: true);
            simAdj.EffectRuntime.StateRevision++;
            var viewAdj = GameStateViewProjector.ProjectForPlayer(simAdj, 1);

            bool okAdjSlot1 = entFac.TryEvaluateFacilityEntry(
                simAdj, viewAdj, 1, 3, "building_004", vp,
                out var adjSum, out double adjVal, overflowActionValue: 11.0, sourceSlotIndex: 1);
            bool okFarSlot11 = entFac.TryEvaluateFacilityEntry(
                simAdj, viewAdj, 1, 3, "building_004", vp,
                out var farSum, out double farVal, overflowActionValue: 11.0, sourceSlotIndex: 11);
            AssertTrue(okAdjSlot1 && adjSum != null && adjVal > 12.0,
                $"Expected building_004 adjacent to slot 0 escort to gain > 12.0, got ok={okAdjSlot1}, val={adjVal:F2}");
            AssertTrue(okFarSlot11 && farSum != null && farSum.CoverageLevel == ValuationCoverageLevel.Full && Math.Abs(farVal) < 1e-6,
                $"Expected building_004 at far slot 11 to be Full coverage with 0 value, got ok={okFarSlot11}, cov={farSum?.CoverageLevel}, val={farVal:F2}");
            var farBuildCand = new BotCandidate
            {
                CandidateId = "test:far:slot11",
                Category = "build_facility",
                CommandKind = GameCommandKind.BuildFacility,
                EffectSummary = farSum
            };
            var farBreakdown = tactical.ScoreCandidate(BotObservationBuilder.Build(viewAdj, 1), farBuildCand, new StrategicContext { SeatPlayerId = 1 }, null, null);
            AssertTrue(!farBreakdown.Sources.Contains("prior:facility.entry_effect"),
                $"Expected far slot 11 Full-coverage 0-value entry not to fall back to +8 prior, sources={string.Join(",", farBreakdown.Sources)}");

            // 2. 简陋工程营（building_010）：有余款可买第二座且空槽 >= 2 时获得 ExtraActionCount=1 与高连建价值；扣完自身 8 金券后买不起其他设施或满 12 格后返回 0（Full，不吃 +8 兜底）
            var simCamp = GameStateCloneService.DeepClone(headless.Session.State);
            simCamp.Round = 3;
            simCamp.Players[0].Resources = new ResourceSet { GoldVoucher = 35, Originium = 4, OriginiumShard = 4, Iron = 2 };
            simCamp.EffectRuntime.StateRevision++;
            var viewCampRich = GameStateViewProjector.ProjectForPlayer(simCamp, 1);
            bool okCampRich = entFac.TryEvaluateFacilityEntry(
                simCamp, viewCampRich, 1, 3, "building_010", vp,
                out var campRichSum, out double campRichVal,
                overflowActionValue: 13.0,
                pendingCostDelta: new AssetDelta { GoldVoucher = -8 },
                extraOccupiedBoardSlots: 1,
                excludeFacilityItemId: "building_010");
            AssertTrue(okCampRich && campRichSum != null &&
                       campRichSum.ExtraActionCount == 1 &&
                       campRichSum.SelfDelta.BuildFacilityCount == 1 &&
                       campRichVal >= 15.0,
                $"Expected building_010 with affordable follow-up to grant ExtraActionCount=1 and val>=15, got ok={okCampRich}, ex={campRichSum?.ExtraActionCount}, bld={campRichSum?.SelfDelta?.BuildFacilityCount}, val={campRichVal:F2}");

            simCamp.Players[0].Resources = new ResourceSet { GoldVoucher = 8 };
            simCamp.EffectRuntime.StateRevision++;
            var viewCampPoor = GameStateViewProjector.ProjectForPlayer(simCamp, 1);
            bool okCampPoor = entFac.TryEvaluateFacilityEntry(
                simCamp, viewCampPoor, 1, 3, "building_010", vp,
                out var campPoorSum, out double campPoorVal,
                overflowActionValue: 13.0,
                pendingCostDelta: new AssetDelta { GoldVoucher = -8 },
                extraOccupiedBoardSlots: 1,
                excludeFacilityItemId: "building_010");
            AssertTrue(okCampPoor && campPoorSum != null &&
                       campPoorSum.CoverageLevel == ValuationCoverageLevel.Full &&
                       campPoorSum.ExtraActionCount == 0 &&
                       Math.Abs(campPoorVal) < 1e-6,
                $"Expected building_010 when broke after self cost to evaluate Full 0.0, got ok={okCampPoor}, cov={campPoorSum?.CoverageLevel}, ex={campPoorSum?.ExtraActionCount}, val={campPoorVal:F2}");

            // 3. 载具仓库（building_039）：有免费可达未探索点走探索（且 R1–R5 无 +2.0 重复加分）；无可探索点时退回 remove_move
            var simVeh = GameStateCloneService.DeepClone(headless.Session.State);
            simVeh.Round = 3;
            simVeh.Players[0].Resources.GoldVoucher = 15;
            simVeh.EffectRuntime.StateRevision++;
            var viewVehOpen = GameStateViewProjector.ProjectForPlayer(simVeh, 1);
            bool okVehOpen = entFac.TryEvaluateFacilityEntry(
                simVeh, viewVehOpen, 1, 3, "building_039", vp,
                out var vehOpenSum, out double vehOpenVal, overflowActionValue: 10.0);
            AssertTrue(okVehOpen && vehOpenSum != null &&
                       vehOpenSum.UnboundExploreCount == 1 &&
                       vehOpenSum.ExtraActionCount == 1 &&
                       Math.Abs(vehOpenSum.MechanismScoreBonus) < 1e-6,
                $"Expected building_039 with reachable explore target in R3 to take explore without extra +2 bonus, got exp={vehOpenSum?.UnboundExploreCount}, ex={vehOpenSum?.ExtraActionCount}, mech={vehOpenSum?.MechanismScoreBonus:F2}, val={vehOpenVal:F2}");

            // 在实体 ItemZones 中把其余尚未放置资源点的地块全填上 resource_point_token，使合法未探索点集合为空
            var sampleTokItem = simVeh.ItemZones.Items.First(i => i != null && i.TypeId == "core.resource_point_token");
            var tokZoneTpl = simVeh.ItemZones.Zones.Single(z => z.ZoneId == sampleTokItem.ZoneId).TemplateId;
            var locZoneByLocId = simVeh.ItemZones.Zones
                .Where(z => z.TemplateId == "core.zone.map_location")
                .ToDictionary(z => z.LocalZoneId, z => z.ZoneId, StringComparer.Ordinal);
            var coveredLocIds = new HashSet<string>(simVeh.Map.ResourceTokens.Select(t => t.LocationId), StringComparer.Ordinal);
            int tokSeq = 1;
            foreach (var loc in headless.MapQuery.Map.Locations)
            {
                if (loc != null && coveredLocIds.Add(loc.LocationId) && locZoneByLocId.TryGetValue(loc.LocationId, out string pLocZoneId))
                {
                    var tokChildZone = simVeh.ItemZones.Zones.FirstOrDefault(z => z.ParentId == pLocZoneId && z.TemplateId == tokZoneTpl);
                    if (tokChildZone != null)
                    {
                        var clonedTok = GameStateCloneService.DeepClone(sampleTokItem);
                        clonedTok.ItemId = "tok_test_" + (tokSeq++);
                        clonedTok.ZoneId = tokChildZone.ZoneId;
                        simVeh.ItemZones.Items.Add(clonedTok);
                    }
                }
            }
            ItemZoneLegacyProjection.Bind(simVeh, clearLegacy: true);
            simVeh.EffectRuntime.StateRevision++;
            var viewVehFull = GameStateViewProjector.ProjectForPlayer(simVeh, 1);
            string p1Loc = viewVehFull.Players[0].CityLocationId;
            string p2Loc = viewVehFull.Players[1].CityLocationId;
            viewVehFull.Map.Influences.Add(new InfluencePlacementView
            {
                InfluenceId = "test_veh_own_inf",
                PlayerId = 1,
                LocationId = p1Loc,
                SlotId = InfluenceService.GetLocationSlotId(p1Loc, 0)
            });
            viewVehFull.Map.Influences.Add(new InfluencePlacementView
            {
                InfluenceId = "test_veh_opp_inf",
                PlayerId = 2,
                LocationId = p2Loc,
                SlotId = InfluenceService.GetLocationSlotId(p2Loc, 0)
            });
            bool okVehClosed = entFac.TryEvaluateFacilityEntry(
                simVeh, viewVehFull, 1, 3, "building_039", vp,
                out var vehClosedSum, out double vehClosedVal, overflowActionValue: 10.0);
            AssertTrue(okVehClosed && vehClosedSum != null &&
                       vehClosedSum.UnboundExploreCount == 0 &&
                       vehClosedSum.ExtraActionCount == 0 &&
                       vehClosedSum.SelfDelta.RemoveInfluenceCount >= 1 &&
                       vehClosedSum.SelfDelta.MoveInfluenceCount >= 1,
                $"Expected building_039 with 0 legal explore locations to fall back to remove_move, got exp={vehClosedSum?.UnboundExploreCount}, ex={vehClosedSum?.ExtraActionCount}, mv={vehClosedSum?.SelfDelta?.MoveInfluenceCount}, rem={vehClosedSum?.SelfDelta?.RemoveInfluenceCount}, val={vehClosedVal:F2}");

            // 4. 护航调度中心（building_037）：供应 >= 2 时获得 ExtraActionCount=1 且 build_facility 接入空间估值返回正空间增益；供应为 1 时不加 ExtraActionCount
            var simEscort = GameStateCloneService.DeepClone(headless.Session.State);
            simEscort.Round = 3;
            AssertTrue(simEscort.Players[0].InfluenceSupply >= 2, "Expected player 1 starting supply >= 2 for escort test");
            simEscort.EffectRuntime.StateRevision++;
            var viewEscort2 = GameStateViewProjector.ProjectForPlayer(simEscort, 1);
            bool okEscort2 = entFac.TryEvaluateFacilityEntry(
                simEscort, viewEscort2, 1, 3, "building_037", vp,
                out var escort2Sum, out double _, overflowActionValue: 11.0);
            AssertTrue(okEscort2 && escort2Sum != null &&
                       escort2Sum.SelfDelta.PlaceInfluenceCount == 2 &&
                       escort2Sum.ExtraActionCount == 1,
                $"Expected building_037 with supply>=2 to yield Place=2 and ExtraActionCount=1, got place={escort2Sum?.SelfDelta?.PlaceInfluenceCount}, ex={escort2Sum?.ExtraActionCount}");

            double escortSpatial = spatial.EvaluateCandidateSpatialDelta(
                BotObservationBuilder.Build(viewEscort2, 1),
                new BotCandidate
                {
                    CandidateId = "test:escort:spatial",
                    Category = "build_facility",
                    CommandKind = GameCommandKind.BuildFacility,
                    EffectSummary = escort2Sum
                },
                vp);
            AssertTrue(escortSpatial > 0.0, $"Expected build_facility escort candidate to receive positive spatial delta, got {escortSpatial:F2}");

            var supplyZoneIds = simEscort.ItemZones.Zones
                .Where(z => z.TemplateId == "core.zone.player_supply" && z.OwnerPlayerId == 1)
                .Select(z => z.ZoneId)
                .ToHashSet(StringComparer.Ordinal);
            var supCubes = simEscort.ItemZones.Items
                .Where(i => i != null && i.TypeId == "core.player_marker" && i.OwnerSubject.PlayerId == 1 && supplyZoneIds.Contains(i.ZoneId))
                .ToList();
            var retiredZone = simEscort.ItemZones.Zones.First(z => z.LocalZoneId == "retired");
            for (int i = 1; i < supCubes.Count; i++)
            {
                supCubes[i].ZoneId = retiredZone.ZoneId;
            }
            ItemZoneLegacyProjection.Bind(simEscort, clearLegacy: true);
            simEscort.EffectRuntime.StateRevision++;
            var viewEscort1 = GameStateViewProjector.ProjectForPlayer(simEscort, 1);
            AssertTrue(viewEscort1.Players[0].InfluenceSupply == 1, $"Expected supply=1 after draining cubes, got {viewEscort1.Players[0].InfluenceSupply}");
            bool okEscort1 = entFac.TryEvaluateFacilityEntry(
                simEscort, viewEscort1, 1, 3, "building_037", vp,
                out var escort1Sum, out double _, overflowActionValue: 11.0);
            AssertTrue(okEscort1 && escort1Sum != null &&
                       escort1Sum.SelfDelta.PlaceInfluenceCount == 1 &&
                       escort1Sum.ExtraActionCount == 0,
                $"Expected building_037 with supply=1 not to grant ExtraActionCount=1, got place={escort1Sum?.SelfDelta?.PlaceInfluenceCount}, ex={escort1Sum?.ExtraActionCount}");

            // 5. 企业办事处（facility_enterprise_office_red）：查找 content.* 处理器，Lv0 时 Full 覆盖 0 分，解锁 Lv2 企业特效后动态大于 10.0
            var simOffice = GameStateCloneService.DeepClone(headless.Session.State);
            simOffice.Round = 4;
            simOffice.Players[0].Resources.GoldVoucher = 20;
            var officeDispZones = simOffice.ItemZones.Zones
                .Where(z => z.TemplateId == "core.zone.enterprise_display")
                .Select(z => z.ZoneId)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var ent in simOffice.ItemZones.Items.Where(i => officeDispZones.Contains(i.ZoneId) && i.TypeId == "core.board_card"))
            {
                var tr = simOffice.ItemZones.Zones.Single(z => z.ParentId == ent.ItemId && z.LocalZoneId == "cooperation_1");
                simOffice.ItemZones.Items.Single(m => m.ZoneId == tr.ZoneId).SlotId = "level_0";
            }
            simOffice.EffectRuntime.StateRevision++;
            var viewOfficeLv0 = GameStateViewProjector.ProjectForPlayer(simOffice, 1);
            bool okOffice0 = entFac.TryEvaluateFacilityEntry(
                simOffice, viewOfficeLv0, 1, 4, "facility_enterprise_office_red", vp,
                out var office0Sum, out double office0Val, overflowActionValue: 11.0);
            AssertTrue(okOffice0 && office0Sum != null &&
                       office0Sum.CoverageLevel == ValuationCoverageLevel.Full &&
                       Math.Abs(office0Val) < 1e-6,
                $"Expected facility_enterprise_office_red at Lv0 to be Full coverage with 0 value, got ok={okOffice0}, cov={office0Sum?.CoverageLevel}, val={office0Val:F2}");

            foreach (var ent in simOffice.ItemZones.Items.Where(i => officeDispZones.Contains(i.ZoneId) && i.TypeId == "core.board_card"))
            {
                var tr = simOffice.ItemZones.Zones.Single(z => z.ParentId == ent.ItemId && z.LocalZoneId == "cooperation_1");
                simOffice.ItemZones.Items.Single(m => m.ZoneId == tr.ZoneId).SlotId = "level_2";
            }
            simOffice.EffectRuntime.StateRevision++;
            var viewOfficeLv2 = GameStateViewProjector.ProjectForPlayer(simOffice, 1);
            bool okOffice2 = entFac.TryEvaluateFacilityEntry(
                simOffice, viewOfficeLv2, 1, 4, "facility_enterprise_office_red", vp,
                out var office2Sum, out double office2Val, overflowActionValue: 11.0);
            AssertTrue(okOffice2 && office2Sum != null && office2Val > 10.0 && office2Val > office0Val + 10.0,
                $"Expected facility_enterprise_office_red with Lv2 unlocked specials to exceed 10.0, got ok={okOffice2}, val={office2Val:F2}, lv0={office0Val:F2}");

            // 6. 城市化区域（building_015）：落在核心指挥塔（默认槽 7）十字相邻空槽（槽 4）比远离空槽（槽 0）精确多 +4 金券
            var simUrb = GameStateCloneService.DeepClone(headless.Session.State);
            simUrb.Round = 3;
            simUrb.EffectRuntime.StateRevision++;
            var viewUrb = GameStateViewProjector.ProjectForPlayer(simUrb, 1);
            var towerAdjSlots = FacilityLayerQuery.ResolveTowerAdjacency(simUrb, 1);
            AssertTrue(towerAdjSlots.Count > 0, "Expected player 1 to start with a core command tower on board");
            int towerSlot = towerAdjSlots[0].SlotIndex;
            int urbAdjSlot = towerSlot == 7 ? 4 : (towerSlot >= 3 ? towerSlot - 3 : towerSlot + 3);
            int urbFarSlot = 0;
            if (Math.Abs(urbFarSlot / 3 - towerSlot / 3) + Math.Abs(urbFarSlot % 3 - towerSlot % 3) <= 1) urbFarSlot = 2;
            bool okUrbAdj = entFac.TryEvaluateFacilityEntry(
                simUrb, viewUrb, 1, 3, "building_015", vp,
                out var urbAdjSum, out double urbAdjVal, overflowActionValue: 10.0, sourceSlotIndex: urbAdjSlot, extraOccupiedBoardSlots: 1);
            bool okUrbFar = entFac.TryEvaluateFacilityEntry(
                simUrb, viewUrb, 1, 3, "building_015", vp,
                out var urbFarSum, out double urbFarVal, overflowActionValue: 10.0, sourceSlotIndex: urbFarSlot, extraOccupiedBoardSlots: 1);
            AssertTrue(okUrbAdj && okUrbFar && urbAdjSum != null && urbFarSum != null &&
                       urbAdjSum.SelfDelta.GoldVoucher - urbFarSum.SelfDelta.GoldVoucher == 4 &&
                       urbAdjVal > urbFarVal,
                $"Expected building_015 adjacent to tower slot {towerSlot} (at {urbAdjSlot}) to give +4 GoldVoucher over far slot {urbFarSlot}, got adjG={urbAdjSum?.SelfDelta?.GoldVoucher}, farG={urbFarSum?.SelfDelta?.GoldVoucher}, adjV={urbAdjVal:F2}, farV={urbFarVal:F2}");
        }

        private static void TestEntrepreneurLayer2ValuationAndGuards()
        {
            string contentRoot = Program.ResolveContentRoot(new Dictionary<string, string>());
            var pack = ExternalContentPack.Load(contentRoot);
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 202612,
                GameId = "self-test-ent-l2-fixes",
                FastMode = true,
                FullValidationMode = false
            });

            var vp = new ValueProfileService();
            var analyzer = new EffectSpecValuationAnalyzer(headless.MapQuery);
            var inspector = new ContentCapabilityInspector(
                headless.ActiveCatalog.ContentDefinitions,
                headless.EffectRegistry,
                analyzer);

            // 1. TryReadLiveNodeSpec + TryAnalyzeOpenChoiceBranch：按分支区分同一 Choice 节点不同收益
            var simChoice = GameStateCloneService.DeepClone(headless.Session.State);
            var g15 = EffectSpec.Create(ResourceEffectTypeIds.Gain, ItemTransferEffectExecutor.Object(
                "player", NormalizedValue.CreateString("1"),
                "resourceType", NormalizedValue.CreateString("gold_voucher"),
                "amount", NormalizedValue.CreateInteger(15)), 1).ToRuntimeState();
            var g1 = EffectSpec.Create(ResourceEffectTypeIds.Gain, ItemTransferEffectExecutor.Object(
                "player", NormalizedValue.CreateString("1"),
                "resourceType", NormalizedValue.CreateString("gold_voucher"),
                "amount", NormalizedValue.CreateInteger(1)), 1).ToRuntimeState();
            var choiceNode = new EffectNodeRuntimeState
            {
                EffectId = "test-live-choice-node",
                PlayerId = 1,
                EffectTypeId = LuaDomainEffectTypeIds.Choice,
                NormalizedArguments = ItemTransferEffectExecutor.Object(
                    "options", ItemTransferEffectExecutor.Strings(new[] { "rich", "poor" }),
                    "minSelections", NormalizedValue.CreateInteger(1),
                    "maxSelections", NormalizedValue.CreateInteger(1)),
                NestedGroupSizes = new List<int> { 1, 1 },
                NestedEffects = new List<EffectSpecRuntimeState> { g15, g1 }
            };
            simChoice.EffectRuntime.EffectNodes.Add(choiceNode);
            var choiceView = GameStateViewProjector.ProjectForPlayer(simChoice, 1);
            var choiceReq = new InteractionView
            {
                InteractionId = "int-live-choice",
                OwnerEffectId = choiceNode.EffectId,
                Kind = LuaDomainEffectTypeIds.ChoiceExecutionInteraction,
                CandidateIds = new List<string> { "rich", "poor" }
            };
            bool okRich = analyzer.TryAnalyzeOpenChoiceBranch(
                headless.EffectRegistry, simChoice, choiceView, choiceReq, "rich", 1, 3, vp, out var richSum);
            bool okPoor = analyzer.TryAnalyzeOpenChoiceBranch(
                headless.EffectRegistry, simChoice, choiceView, choiceReq, "poor", 1, 3, vp, out var poorSum);
            AssertTrue(okRich && okPoor && richSum.CoverageLevel == ValuationCoverageLevel.Full &&
                       poorSum.CoverageLevel == ValuationCoverageLevel.Full &&
                       richSum.SelfDelta.GoldVoucher == 15 && poorSum.SelfDelta.GoldVoucher == 1,
                $"Expected TryAnalyzeOpenChoiceBranch to resolve 15 vs 1 GoldVoucher with Full coverage, got rich=({okRich},{richSum?.CoverageLevel},{richSum?.SelfDelta?.GoldVoucher}), poor=({okPoor},{poorSum?.CoverageLevel},{poorSum?.SelfDelta?.GoldVoucher})");

            // 2. EvaluateItemTransferSpec：T09 归还 original_supply 为正净收益，低供应抽干到载体受惩罚
            var viewBase = GameStateViewProjector.ProjectForPlayer(headless.Session.State, 1);
            var t09CondSpec = EffectSpec.Condition(
                new[]
                {
                    EffectSpec.Create(ItemTransferEffectExecutor.TypeId, ItemTransferEffectExecutor.Object(
                        "player", NormalizedValue.CreateString("1"),
                        "itemIds", ItemTransferEffectExecutor.Strings(new[] { "m1", "m2", "m3" }),
                        "expectedSource", ItemTransferEffectExecutor.Object("zoneId", NormalizedValue.CreateString("z_t09_markers")),
                        "destination", ItemTransferEffectExecutor.Object("kind", NormalizedValue.CreateString("original_supply")),
                        "operationProfileId", NormalizedValue.CreateString("core.player_marker_storage"),
                        "requiredCount", NormalizedValue.CreateInteger(3)), 1)
                },
                new[]
                {
                    EffectSpec.Create(ResourceEffectTypeIds.Gain, ItemTransferEffectExecutor.Object(
                        "player", NormalizedValue.CreateString("1"),
                        "resourceType", NormalizedValue.CreateString("PureOriginium"),
                        "amount", NormalizedValue.CreateInteger(1)), 1)
                },
                allowDecline: true, decisionPlayerId: 1, ruleCondition: true);
            var t09Sum = analyzer.AnalyzeSpecs(
                new[] { t09CondSpec }, viewBase, 1, 4, vp, isCleanupContext: true, preserveDirectConditionNetValue: true);
            double t09Net = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(t09Sum, vp, viewBase, 1, 4);
            AssertTrue(t09Net > 0.0,
                $"Expected T09 Condition (3 markers -> original_supply, +1 PureOriginium) to have positive net value, got {t09Net:F2}");

            var simStarve = GameStateCloneService.DeepClone(headless.Session.State);
            string starveRetiredZoneId = simStarve.ItemZones.Zones
                .FirstOrDefault(z => z != null && z.TemplateId == "core.zone.box_retired")?.ZoneId ?? "zone_box_retired";
            foreach (var infItem in simStarve.ItemZones.Items.Where(it =>
                it != null && it.OwnerSubject.Kind == ItemSubjectKind.Player && it.OwnerSubject.PlayerId == 1 &&
                !string.IsNullOrEmpty(it.SlotId) &&
                (it.SlotId.StartsWith("location:", StringComparison.Ordinal) || it.SlotId.StartsWith("route:", StringComparison.Ordinal))))
            {
                infItem.ZoneId = starveRetiredZoneId;
                infItem.SlotId = string.Empty;
            }
            var p1SupplyZones = simStarve.ItemZones.Zones
                .Where(z => z.TemplateId == "core.zone.player_supply" && z.OwnerPlayerId == 1)
                .Select(z => z.ZoneId)
                .ToHashSet(StringComparer.Ordinal);
            var p1SupplyCubes = simStarve.ItemZones.Items
                .Where(it => it != null && p1SupplyZones.Contains(it.ZoneId) && it.TypeId == "core.player_marker")
                .ToList();
            for (int idx = 1; idx < p1SupplyCubes.Count; idx++)
                p1SupplyCubes[idx].ZoneId = starveRetiredZoneId;
            if (!ItemZoneLegacyProjection.IsActive(simStarve))
            {
                simStarve.Map.Influences.RemoveAll(i => i != null && i.PlayerId == 1);
                simStarve.Players[0].InfluenceSupply = 1;
            }
            var viewStarve = GameStateViewProjector.ProjectForPlayer(simStarve, 1);
            var storeLastSpec = EffectSpec.Create(ItemTransferEffectExecutor.TypeId, ItemTransferEffectExecutor.Object(
                "player", NormalizedValue.CreateString("1"),
                "itemIds", ItemTransferEffectExecutor.Strings(new[] { "last_cube" }),
                "expectedSource", ItemTransferEffectExecutor.Object("zoneId", NormalizedValue.CreateString(p1SupplyZones.FirstOrDefault() ?? "supply")),
                "destination", ItemTransferEffectExecutor.Object("zoneId", NormalizedValue.CreateString("card_storage")),
                "operationProfileId", NormalizedValue.CreateString("core.player_marker_storage"),
                "requiredCount", NormalizedValue.CreateInteger(1)), 1);
            var starveSum = analyzer.AnalyzeSpecs(new[] { storeLastSpec }, viewStarve, 1, 4, vp);
            AssertTrue(starveSum.MechanismScoreBonus < -10.0,
                $"Expected storing last supply cube with 0 map influences to incur starvation penalty (< -10), got {starveSum.MechanismScoreBonus:F2}");

            // 3. 企业家核心能力 TryPreviewStructuredValuation 全面就绪
            string[] previewTargets =
            {
                "entrepreneur.D09.investment",
                "entrepreneur.D07.quick",
                "entrepreneur.D02.exchange",
                "entrepreneur.T09.cleanup",
                "entrepreneur.A05.cleanup",
                "entrepreneur.A09.tactic.quick",
                "entrepreneur.face.M09",
                "entrepreneur.P03.cleanup",
                "entrepreneur.P05.quick"
            };
            foreach (string target in previewTargets)
            {
                bool okPv = headless.EffectRegistry.TryPreviewStructuredValuation(
                    headless.Session.State, 1, target, out var pvNode);
                AssertTrue(okPv && pvNode != null, $"Expected TryPreviewStructuredValuation to succeed for '{target}'");
            }

            // 4. ScoreEntrepreneurT0Baseline：P09 与其余 4 位企业家具备选拔竞争力（不落后中位数超过 6.0）
            var gaps = new List<string>();
            var t0Scores = new[] { "A01", "D09", "M13", "P09", "T09" }
                .ToDictionary(s => s, s => inspector.ScoreEntrepreneurT0Baseline(
                    headless.Session.State, viewBase, 1, "entrepreneur.ability." + s, 0, vp, gaps));
            var sortedScores = t0Scores.Values.OrderBy(v => v).ToList();
            double median = sortedScores[sortedScores.Count / 2];
            double p09Score = t0Scores["P09"];
            AssertTrue(median - p09Score <= 6.0,
                $"Expected P09 T0 baseline score within 6.0 of median ({median:F2}), got scores: {string.Join(", ", t0Scores.Select(kv => $"{kv.Key}={kv.Value:F2}"))}");

            // 5. M13 叠建守卫：地图上无己方影响力时，不枚举带 ownerFilter=self 移棋前提的叠建候选
            var simM13Session = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 202613,
                GameId = "self-test-m13-guard",
                FastMode = true,
                FullValidationMode = false
            });
            for (int step = 0; step < 60 && simM13Session.Session.State.Phase != GamePhase.ActionRound1; step++)
            {
                var st = simM13Session.Session.State;
                if (st.EffectRuntime?.InteractionRequests != null)
                {
                    var openReq = st.EffectRuntime.InteractionRequests.FirstOrDefault(r => r != null && r.Status == "open");
                    if (openReq != null)
                    {
                        var rView = GameStateViewProjector.ProjectForPlayer(st, openReq.AnsweringPlayerId);
                        var iv = rView.Interactions?.FirstOrDefault(r => r.InteractionId == openReq.GetStableInteractionId());
                        if (iv != null)
                        {
                            var cmd = new GameCommand
                            {
                                PlayerId = openReq.AnsweringPlayerId,
                                Kind = GameCommandKind.AnswerInteraction,
                                TargetId = iv.InteractionId
                            };
                            cmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = iv.InteractionId;
                            if (iv.Kind == EntrepreneurFlow.ChooseInteraction && iv.AnsweringPlayerId == 1)
                            {
                                string m13Cand = iv.CandidateIds.FirstOrDefault(id => id.IndexOf("M13", StringComparison.OrdinalIgnoreCase) >= 0)
                                    ?? iv.CandidateIds[0];
                                cmd.OptionIds.Add(m13Cand);
                            }
                            else if (iv.CandidateIds != null && iv.CandidateIds.Count > 0)
                            {
                                int pick = Math.Max(1, iv.MinSelections);
                                for (int k = 0; k < Math.Min(pick, iv.CandidateIds.Count); k++)
                                    cmd.OptionIds.Add(iv.CandidateIds[k]);
                            }
                            else if (iv.AllowDecline)
                            {
                                cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "false";
                            }
                            var sr = simM13Session.Session.Submit(cmd);
                            if (sr.Succeeded) continue;
                        }
                    }
                }
                int curP = st.CurrentPlayerId > 0 ? st.CurrentPlayerId : 1;
                if (st.Phase == GamePhase.ResourceCollection)
                {
                    simM13Session.Session.Submit(new GameCommand { PlayerId = curP, Kind = GameCommandKind.CollectResource });
                }
                else
                {
                    simM13Session.Session.Submit(new GameCommand { PlayerId = curP, Kind = GameCommandKind.EndAction });
                }
            }
            var m13State = simM13Session.Session.State;
            AssertTrue(m13State.Phase == GamePhase.ActionRound1, $"Expected M13 setup helper to reach ActionRound1, got {m13State.Phase}");
            int m13Pid = m13State.EntrepreneurSetup?.Players?.FirstOrDefault(p => p.DefinitionId == "entrepreneur.ability.M13")?.PlayerId ?? 1;
            m13State.CurrentPlayerId = m13Pid;
            var m13Player = m13State.FindPlayer(m13Pid);
            m13Player.Resources.GoldVoucher = 40;
            m13Player.Resources.Originium = 10;
            m13Player.Resources.OriginiumShard = 10;
            m13Player.Resources.Iron = 10;
            // 确保该玩家地图上没有任何己方影响力（保留开局已有的核心指挥塔在棋盘上作为低分可叠建槽，且将地图影响力移至退盒）
            string retiredZoneId = m13State.ItemZones.Zones
                .FirstOrDefault(z => z != null && z.TemplateId == "core.zone.box_retired")?.ZoneId ?? "zone_box_retired";
            foreach (var infItem in m13State.ItemZones.Items.Where(it =>
                it != null && it.OwnerSubject.Kind == ItemSubjectKind.Player && it.OwnerSubject.PlayerId == m13Pid &&
                !string.IsNullOrEmpty(it.SlotId) &&
                (it.SlotId.StartsWith("location:", StringComparison.Ordinal) || it.SlotId.StartsWith("route:", StringComparison.Ordinal))))
            {
                infItem.ZoneId = retiredZoneId;
                infItem.SlotId = string.Empty;
            }
            if (!ItemZoneLegacyProjection.IsActive(m13State))
            {
                m13State.Map.Influences.RemoveAll(i => i != null && i.PlayerId == m13Pid);
            }
            m13State.EffectRuntime.StateRevision++;
            var m13BotObs = BotObservationBuilder.Build(
                GameStateViewProjector.ProjectForPlayer(m13State, m13Pid),
                m13Pid);
            if (m13BotObs.PublicDefinitions == null)
                m13BotObs.PublicDefinitions = headless.ActiveCatalog.ContentDefinitions;
            var m13Adapter = new BotCandidateAdapter(headless.MapQuery, headless.ActiveCatalog.ContentDefinitions, headless.ActiveCatalog.TextCatalog, headless.EffectRegistry);
            var m13Cands = m13Adapter.EnumerateCandidates(m13BotObs, valueProfileService: vp);
            AssertTrue(!m13Cands.Any(c => c.Category == "build_facility" && c.EffectSummary != null && c.EffectSummary.IsOverlayBuild),
                "Expected M13 overlay guard to skip overlay build candidates when player has 0 own influences on map");
        }

        private static void TestPureOriginiumCityOccupationAndEntryUnavailabilityGuards()
        {
            // 1. 验证嵌套设施入场良性不可执行状态递归放行，而 real_entry_failure 严格保留报错合同
            var runtimeState = new GameState
            {
                GameId = "self-test-entry-unavailability",
                EffectRuntime = new EffectRuntimeState
                {
                    EffectNodes = new List<EffectNodeRuntimeState>
                    {
                        new EffectNodeRuntimeState
                        {
                            EffectId = "leaf-benign",
                            Status = EffectNodeStatus.Failed,
                            FailureReason = "insufficient_items"
                        },
                        new EffectNodeRuntimeState
                        {
                            EffectId = "wrap-benign-1",
                            Status = EffectNodeStatus.Failed,
                            FailureReason = "facility_entry_child_failed",
                            ChildEffectIds = new List<string> { "leaf-benign" }
                        },
                        new EffectNodeRuntimeState
                        {
                            EffectId = "wrap-benign-2",
                            Status = EffectNodeStatus.Failed,
                            FailureReason = "build_child_failed",
                            ChildEffectIds = new List<string> { "wrap-benign-1" }
                        },
                        new EffectNodeRuntimeState
                        {
                            EffectId = "leaf-real-fault",
                            Status = EffectNodeStatus.Failed,
                            FailureReason = "real_entry_failure"
                        },
                        new EffectNodeRuntimeState
                        {
                            EffectId = "wrap-real-fault",
                            Status = EffectNodeStatus.Failed,
                            FailureReason = "build_child_failed",
                            ChildEffectIds = new List<string> { "leaf-real-fault" }
                        }
                    }
                }
            };
            AssertTrue(FacilityEntryEffectExecutor.IsBenignEntrySubtreeFailure(runtimeState, runtimeState.EffectRuntime.EffectNodes[2]),
                "Nested benign entry unavailability (build_child_failed -> facility_entry_child_failed -> insufficient_items) must be treated as benign.");
            AssertTrue(!FacilityEntryEffectExecutor.IsBenignEntrySubtreeFailure(runtimeState, runtimeState.EffectRuntime.EffectNodes[3]),
                "Direct real_entry_failure must NEVER be treated as benign.");
            AssertTrue(!FacilityEntryEffectExecutor.IsBenignEntrySubtreeFailure(runtimeState, runtimeState.EffectRuntime.EffectNodes[4]),
                "Wrapped real_entry_failure must NEVER be treated as benign.");

            // 2. 验证移动城市占领/锁死至纯源石矿点、禁止无脑驶离至纯源石矿点、禁止驻城脚下虚增采集收益
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var spatial = new SpatialValuationService(mapQuery);
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault("enterprise"));

            // 场景 A：P1 城市在 E-02（普通 2 源石），相邻 E-03 已翻开至纯源石且有 P2/P3 两家对手落子分矿 -> 驶入 E-03 碾子锁矿应获得极高正空间收益
            var viewOccupy = new GameStateView
            {
                GameId = "self-test-pure-occupy",
                Round = 4,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "E-02", InfluenceSupply = 8, Resources = new ResourceSet { OriginiumShard = 4 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "D-02", InfluenceSupply = 8, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 3, CityLocationId = "C-03", InfluenceSupply = 8, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 4, CityLocationId = "A-03", InfluenceSupply = 8, Resources = new ResourceSet() }
                },
                Map = new PublicMapStateView
                {
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = "E-02", ResourceType = ResourceType.Originium, Amount = 2 },
                        new ResourceTokenView { LocationId = "E-03", ResourceType = ResourceType.PureOriginium, Amount = 1 }
                    },
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "inf-p2", PlayerId = 2, LocationId = "E-03", SlotId = "location:E-03:0" },
                        new InfluencePlacementView { InfluenceId = "inf-p3", PlayerId = 3, LocationId = "E-03", SlotId = "location:E-03:1" }
                    }
                }
            };
            var obsOccupy = new BotObservation
            {
                GameId = viewOccupy.GameId,
                SeatPlayerId = 1,
                Round = 4,
                View = viewOccupy,
                Self = viewOccupy.Players[0]
            };
            double moveOntoPure = spatial.EvaluateCandidateSpatialDelta(
                obsOccupy,
                new BotCandidate { CandidateId = "move_city:E-03", Category = "move_city", TargetId = "E-03" },
                vp);
            double moveOutToOuter = spatial.EvaluateCandidateSpatialDelta(
                obsOccupy,
                new BotCandidate { CandidateId = "move_city:C-03", Category = "move_city", TargetId = "C-03" },
                vp);
            AssertTrue(moveOntoPure > 35.0 && moveOntoPure > moveOutToOuter + 25.0,
                $"Moving Mobile City onto opponent-farmed PureOriginium E-03 should strongly dominate (got E-03={moveOntoPure:F2}, C-03={moveOutToOuter:F2})");

            // 场景 B：P1 城市已经驻扎在至纯源石矿点 E-03 上 -> 驶离至纯源石矿点去相邻未翻开黄区 C-03 或普通红区 E-02 应为显著负收益；且在自己驻城脚下部署影响力不应获得虚假采集分
            var viewParked = new GameStateView
            {
                GameId = "self-test-pure-parked",
                Round = 5,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = "E-03", InfluenceSupply = 8, Resources = new ResourceSet { OriginiumShard = 4 } },
                    new PlayerStateView { PlayerId = 2, CityLocationId = "C-03", InfluenceSupply = 8, Resources = new ResourceSet() }
                },
                Map = new PublicMapStateView
                {
                    ResourceTokens = new List<ResourceTokenView>
                    {
                        new ResourceTokenView { LocationId = "E-03", ResourceType = ResourceType.PureOriginium, Amount = 1 }
                    },
                    Influences = new List<InfluencePlacementView>()
                }
            };
            var obsParked = new BotObservation
            {
                GameId = viewParked.GameId,
                SeatPlayerId = 1,
                Round = 5,
                View = viewParked,
                Self = viewParked.Players[0]
            };
            double leavePureToUnrevealedRed = spatial.EvaluateCandidateSpatialDelta(
                obsParked,
                new BotCandidate { CandidateId = "move_city:F-02", Category = "move_city", TargetId = "F-02" },
                vp);
            AssertTrue(leavePureToUnrevealedRed < -5.0,
                $"Driving Mobile City OFF an active PureOriginium mine to unrevealed tile must be negative, got {leavePureToUnrevealedRed:F2}");

            double deployUnderOwnCity = spatial.EvaluateCandidateSpatialDelta(
                obsParked,
                new BotCandidate { CandidateId = "deploy:E-03:0", Category = "deploy_influence", TargetId = "location:E-03:0" },
                vp);
            AssertTrue(deployUnderOwnCity < -5.0,
                $"Deploying influence cube under own parked Mobile City on PureOriginium must have 0 incremental harvest and negative net spatial delta, got {deployUnderOwnCity:F2}");
        }

        private static void TestDynamicMarginalPricingAndPersistentValueModifiers()
        {
            string contentRoot = Path.GetFullPath("Assets/StreamingAssets/Content/core");
            var pack = ExternalContentPack.Load(contentRoot);
            HeadlessMatchSessionFactory.EnsureStaticDatabasesInitialized(pack);

            // 使用启用 enterprise + infected 的完整无头会话构造真实冻结 EffectRegistry 与状态快照
            var headless = HeadlessMatchSessionFactory.Create(new HeadlessSimOptions
            {
                ContentRoot = contentRoot,
                PreloadedPack = pack,
                PlayerCount = 4,
                RuleModeId = "standard",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                ExplicitSeed = 20261215,
                GameId = "self-test-dynamic-marginal-pricing",
                FastMode = true,
                FullValidationMode = false
            });
            var registry = headless.EffectRegistry;
            var state = headless.Session.State;
            var mapQuery = headless.MapQuery;
            var defs = headless.ActiveCatalog.ContentDefinitions;
            var analyzer = new EffectSpecValuationAnalyzer(mapQuery);
            var entFac = new EnterpriseAndFacilityValuationService(registry, analyzer);
            var inspector = new ContentCapabilityInspector(defs, registry, analyzer, entFac);
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var stratSvc = new StrategicContextService(mapQuery, vp, headless.ActiveCatalog.TextCatalog, registry, defs);
            var spatial = new SpatialValuationService(mapQuery);

            var view0 = headless.Session.ProjectFor(GameStateViewer.Player(1));
            var preview0 = GameStateViewProjector.ToClientState(view0);
            preview0.ContentDefinitions = defs;
            if (preview0.EffectRuntime == null) preview0.EffectRuntime = new EffectRuntimeState();

            // 1. 多萝西（operator.dorothy）角色持续监听识别 + 中盘进持续区即时触发 T4b + 条件式翻正 + 空间拔废子 + 初始装标保护
            inspector.InspectCharacterDeckCapabilities(
                preview0, view0, 1, 3, vp, "operator.dorothy",
                out _, out _, out _, out bool dorothySelfRem, out double dorothyRemBonus);
            AssertTrue(dorothySelfRem && dorothyRemBonus >= 4.5,
                $"Expected operator.dorothy to have both strategy self-remove and tactic removeTriggerBonus >= 4.5, got selfRem={dorothySelfRem}, bonus={dorothyRemBonus:F2}");

            var baseView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(view0));
            baseView.Interactions?.Clear();
            baseView.Round = 3;
            baseView.Phase = GamePhase.ActionRound1;
            baseView.StateRevision = 100;
            baseView.Players[0].CityLocationId = "A-01";
            baseView.Players[0].InfluenceSupply = 8;
            baseView.Players[0].Resources = new ResourceSet { GoldVoucher = 6, Originium = 0, OriginiumShard = 1, Iron = 1 };
            baseView.Players[1].CityLocationId = "B-01";
            baseView.Map.Influences = new List<InfluencePlacementView>
            {
                new InfluencePlacementView { InfluenceId = "inf-p1-city", PlayerId = 1, LocationId = "A-01", SlotId = "location:A-01:0" },
                new InfluencePlacementView { InfluenceId = "inf-p2-city", PlayerId = 2, LocationId = "B-01", SlotId = "location:B-01:0" }
            };

            var obsNoDorothy = BotObservationBuilder.Build(baseView, 1);
            var ctx = stratSvc.UpdateIfNeeded(new StrategicContext { SeatPlayerId = 1 }, obsNoDorothy, vp);
            AssertTrue(ctx.ComboSynergy != null && !ctx.ComboSynergy.HasActiveRemoveOwnEngine,
                "Before Dorothy enters persistent zone, HasActiveRemoveOwnEngine should be false");
            var vpNoDorothy = DynamicMarginalPricingService.BindObservation(vp, obsNoDorothy, ctx);

            // 构造「移除 1 个己方影响力 -> 获得 5 金券」的可选条件式：无多萝西时自拆约 -10 vs +5G (~+7.4) 为净负被跳过；开多萝西后应翻正执行
            var remOwnSpec = EffectSpec.Create(InfluenceEffectTypeIds.RemoveInfluence, ItemTransferEffectExecutor.Object(
                "apiVersion", NormalizedValue.CreateInteger(3),
                "targetMode", NormalizedValue.CreateString("select"),
                "executingPlayer", NormalizedValue.CreateString("p1"),
                "subjectFilter", NormalizedValue.CreateString("self"),
                "count", NormalizedValue.CreateInteger(1),
                "requiredCount", NormalizedValue.CreateInteger(1)));
            var gain5GoldSpec = EffectSpec.Create(ResourceEffectTypeIds.Gain, ItemTransferEffectExecutor.Object(
                "recipient", NormalizedValue.CreateString("p1"),
                "resourceType", NormalizedValue.CreateString("gold_voucher"),
                "amount", NormalizedValue.CreateInteger(5)));
            var marginalCondSpec = new EffectSpec(EffectTypeIds.Condition, NormalizedValue.CreateObject(new List<NormalizedValueEntry>()))
            {
                AllowDecline = true
            };
            marginalCondSpec.NestedEffectGroups.Add(new List<EffectSpec> { remOwnSpec });
            marginalCondSpec.NestedEffectGroups.Add(new List<EffectSpec> { gain5GoldSpec });

            var condSumNoDorothy = analyzer.AnalyzeSpecs(new[] { marginalCondSpec }, baseView, 1, 3, vpNoDorothy, cacheKey: "test_dorothy_cond");
            AssertTrue(condSumNoDorothy.SelfDelta.RemoveOwnInfluenceCount == 0,
                $"Without Dorothy, marginal self-remove condition should be declined (RemoveOwn=0), got {condSumNoDorothy.SelfDelta.RemoveOwnInfluenceCount}");

            // 同回合（Round=3 不变，StateRevision 递增）将多萝西挂入持续区并放 1 枚已存标记（奇数对高边际）
            var persistZone = baseView.ItemZones.Zones.First(z => z?.Zone != null && z.Zone.OwnerPlayerId == 1 &&
                (z.Zone.TemplateId == "core.zone.character_persistent" || z.Zone.LocalZoneId == "persistent")).Zone;
            string dorothyItemId = "test-dorothy-persist-1";
            baseView.ItemZones.Items.Add(new ItemInstanceState
            {
                ItemId = dorothyItemId,
                DefinitionId = "operator.dorothy",
                TypeId = "core.operator_card",
                ZoneId = persistZone.ZoneId,
                OwnerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 },
                ControllerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 }
            });
            baseView.ItemZones.Zones.Add(new ZoneStateView
            {
                Zone = new ZoneInstanceState
                {
                    ZoneId = "test-dorothy-markers-zone",
                    LocalZoneId = "markers",
                    TemplateId = "core.zone.card_cube_storage",
                    ParentKind = ZoneParentKind.Item,
                    ParentId = dorothyItemId,
                    OwnerPlayerId = 1
                }
            });
            baseView.ItemZones.Items.Add(new ItemInstanceState
            {
                ItemId = "test-dorothy-stored-cube-1",
                DefinitionId = "core.cube",
                TypeId = "core.cube",
                ZoneId = "test-dorothy-markers-zone",
                OwnerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 },
                ControllerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 }
            });
            baseView.StateRevision = 101;

            var obsWithDorothy = BotObservationBuilder.Build(baseView, 1);
            ctx = stratSvc.UpdateIfNeeded(ctx, obsWithDorothy, vp);
            AssertTrue(ctx.LastTriggerNode == StrategicTriggerNode.T4b_CharacterSetChanged &&
                       ctx.ComboSynergy != null &&
                       ctx.ComboSynergy.HasActiveRemoveOwnEngine &&
                       ctx.ComboSynergy.RemoveOwnTriggerBonusPerUse >= 5.0,
                $"Mid-round Dorothy activation must trigger T4b and set RemoveOwnTriggerBonusPerUse >= 5.0, got node={ctx.LastTriggerNode}, bonus={ctx.ComboSynergy?.RemoveOwnTriggerBonusPerUse:F2}");

            var vpWithDorothy = DynamicMarginalPricingService.BindObservation(vp, obsWithDorothy, ctx);
            var condSumWithDorothy = analyzer.AnalyzeSpecs(new[] { marginalCondSpec }, baseView, 1, 3, vpWithDorothy, cacheKey: "test_dorothy_cond");
            double condNetWithDorothy = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(condSumWithDorothy, vpWithDorothy, baseView, 1, 3);
            AssertTrue(condSumWithDorothy.SelfDelta.RemoveOwnInfluenceCount == 1 && condNetWithDorothy > 1.0,
                $"With Dorothy active, self-remove condition must flip positive and execute (got remOwn={condSumWithDorothy.SelfDelta.RemoveOwnInfluenceCount}, net={condNetWithDorothy:F2})");

            // 空间拔子：拔自己城脚冗余废子在有/无多萝西下的空间净值变化，且在对手仅有城脚废子时优先拔自己废子喂多萝西
            var remSelfCand = new BotCandidate { CandidateId = "rem:self", RequestKind = "effect.influence.remove.target", TargetId = "inf-p1-city" };
            var remOppCityCand = new BotCandidate { CandidateId = "rem:opp", RequestKind = "effect.influence.remove.target", TargetId = "inf-p2-city" };
            double spSelfNoDor = spatial.EvaluateCandidateSpatialDelta(obsNoDorothy, remSelfCand, vpNoDorothy);
            double spSelfWithDor = spatial.EvaluateCandidateSpatialDelta(obsWithDorothy, remSelfCand, vpWithDorothy);
            double spOppWithDor = spatial.EvaluateCandidateSpatialDelta(obsWithDorothy, remOppCityCand, vpWithDorothy);
            AssertTrue(spSelfNoDor < 0.0 && spSelfWithDor > 3.0 && spSelfWithDor > spOppWithDor,
                $"Spatial self-removal of redundant city cube must flip positive with Dorothy and beat useless opp city cube (noDor={spSelfNoDor:F2}, withDor={spSelfWithDor:F2}, opp={spOppWithDor:F2})");

            // 多萝西初始装标供应保护：仅剩 4 枚供应子时，装 2 枚（留 2 枚当回合行动）评分必须高于抽干全部 4 枚
            var supplyTightView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(baseView));
            supplyTightView.Players[0].InfluenceSupply = 4;
            var supplyZone = supplyTightView.ItemZones.Zones.First(z => z?.Zone != null && z.Zone.OwnerPlayerId == 1 && z.Zone.TemplateId == "core.zone.player_supply").Zone;
            EffectSpec MakeDorothyLoadSpec(int count) => EffectSpec.Create(ItemTransferEffectExecutor.TypeId, ItemTransferEffectExecutor.Object(
                "apiVersion", NormalizedValue.CreateInteger(3),
                "player", NormalizedValue.CreateString("p1"),
                "expectedSource", ItemTransferEffectExecutor.Object("zoneId", NormalizedValue.CreateString(supplyZone.ZoneId)),
                "destination", ItemTransferEffectExecutor.Object("zoneId", NormalizedValue.CreateString("test-dorothy-markers-zone")),
                "operationProfileId", NormalizedValue.CreateString("core.cube_storage"),
                "requiredCount", NormalizedValue.CreateInteger(count)));
            double load2Val = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                analyzer.AnalyzeSpecs(new[] { MakeDorothyLoadSpec(2) }, supplyTightView, 1, 3, vp), vp, supplyTightView, 1, 3);
            double load4DrainVal = EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(
                analyzer.AnalyzeSpecs(new[] { MakeDorothyLoadSpec(4) }, supplyTightView, 1, 3, vp), vp, supplyTightView, 1, 3);
            AssertTrue(load2Val > load4DrainVal,
                $"Dorothy initial load with 4 supply cubes should prefer 2 cubes over draining all 4 (load2={load2Val:F2}, load4={load4DrainVal:F2})");

            // 2. 泥岩（operator.mudrock）持续收尾出口：抬高前 2 源岩边际价值，对溢出源岩不盲目抬价，且收尾本身保持正净值
            var mudrockView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(view0));
            mudrockView.Interactions?.Clear();
            mudrockView.Round = 4;
            mudrockView.Phase = GamePhase.ActionRound1;
            mudrockView.StateRevision = 200;
            mudrockView.Players[0].InfluenceSupply = 8;
            mudrockView.Players[0].Resources = new ResourceSet { Originium = 0, Iron = 0, OriginiumShard = 2, GoldVoucher = 8 };
            var mudPersistZone = mudrockView.ItemZones.Zones.First(z => z?.Zone != null && z.Zone.OwnerPlayerId == 1 &&
                (z.Zone.TemplateId == "core.zone.character_persistent" || z.Zone.LocalZoneId == "persistent")).Zone;
            mudrockView.ItemZones.Items.Add(new ItemInstanceState
            {
                ItemId = "test-mudrock-persist",
                DefinitionId = "operator.mudrock",
                TypeId = "core.operator_card",
                ZoneId = mudPersistZone.ZoneId,
                OwnerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 },
                ControllerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 }
            });
            var obsMud0 = BotObservationBuilder.Build(mudrockView, 1);
            var ctxMud = stratSvc.UpdateIfNeeded(new StrategicContext { SeatPlayerId = 1 }, obsMud0, vp);
            var vpMud0 = DynamicMarginalPricingService.BindObservation(vp, obsMud0, ctxMud);

            double static2Orig = vp.EvaluateDelta(new AssetDelta { Originium = 2 }, 4, false).TotalValue;
            double mudFirst2Orig = vpMud0.EvaluateDelta(new AssetDelta { Originium = 2 }, 4, false).TotalValue;

            mudrockView.Players[0].Resources.Originium = 5;
            var vpMud5 = DynamicMarginalPricingService.BindObservation(vp, BotObservationBuilder.Build(mudrockView, 1), ctxMud);
            double mudExcess2Orig = vpMud5.EvaluateDelta(new AssetDelta { Originium = 2 }, 4, false).TotalValue;

            mudrockView.Players[0].Resources.Originium = 2;
            var vpMud2 = DynamicMarginalPricingService.BindObservation(vp, BotObservationBuilder.Build(mudrockView, 1), ctxMud);
            double mudCleanupNet = vpMud2.EvaluateDelta(new AssetDelta { Originium = -2, PlaceInfluenceCount = 1 }, 4, true).TotalValue;

            AssertTrue(mudFirst2Orig > static2Orig + 2.0 && mudFirst2Orig > mudExcess2Orig + 2.0 && mudCleanupNet > 1.5,
                $"Mudrock persistent outlet must elevate first 2 Originium without self-vetoing cleanup (static={static2Orig:F2}, first2={mudFirst2Orig:F2}, excess2={mudExcess2Orig:F2}, cleanupNet={mudCleanupNet:F2})");

            // 3. 阿米娅（infected.character.amiya）持续双发：双优角色牌盖牌估值显著提升
            var amiyaView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(view0));
            amiyaView.Interactions?.Clear();
            amiyaView.Round = 3;
            amiyaView.Phase = GamePhase.CharacterCover;
            amiyaView.Players[0].InfluenceSupply = 8;
            amiyaView.Players[0].Resources = new ResourceSet { GoldVoucher = 12, Originium = 3, OriginiumShard = 3, Iron = 3 };
            var previewAmiya = GameStateViewProjector.ToClientState(amiyaView);
            previewAmiya.ContentDefinitions = defs;
            if (previewAmiya.EffectRuntime == null) previewAmiya.EffectRuntime = new EffectRuntimeState();

            double oneSidedBeforeAmiya = inspector.EstimateCharacterDefinitionValue(previewAmiya, amiyaView, 1, "elysium", vp, checkCurrentAffordability: true);
            double dualCardBeforeAmiya = inspector.EstimateCharacterDefinitionValue(previewAmiya, amiyaView, 1, "mountain", vp, checkCurrentAffordability: true);
            var amiyaPersistZone = amiyaView.ItemZones.Zones.First(z => z?.Zone != null && z.Zone.OwnerPlayerId == 1 &&
                (z.Zone.TemplateId == "core.zone.character_persistent" || z.Zone.LocalZoneId == "persistent")).Zone;
            amiyaView.ItemZones.Items.Add(new ItemInstanceState
            {
                ItemId = "test-amiya-persist",
                DefinitionId = "infected.character.amiya",
                TypeId = "core.operator_card",
                ZoneId = amiyaPersistZone.ZoneId,
                OwnerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 },
                ControllerSubject = new ItemSubjectRef { Kind = ItemSubjectKind.Player, PlayerId = 1 }
            });
            double oneSidedAfterAmiya = inspector.EstimateCharacterDefinitionValue(previewAmiya, amiyaView, 1, "elysium", vp, checkCurrentAffordability: true);
            double dualCardAfterAmiya = inspector.EstimateCharacterDefinitionValue(previewAmiya, amiyaView, 1, "mountain", vp, checkCurrentAffordability: true);
            AssertTrue(Math.Abs(oneSidedAfterAmiya - oneSidedBeforeAmiya) < 1e-6 && dualCardAfterAmiya > dualCardBeforeAmiya + 1.0,
                $"Amiya persistent double-use must leave one-sided card unchanged and boost dual-mode playable character value (elysium:{oneSidedBeforeAmiya:F2}->{oneSidedAfterAmiya:F2}, mountain:{dualCardBeforeAmiya:F2}->{dualCardAfterAmiya:F2})");

            // 4. R8 终局凑整阶跃（5 -> 6 异铁跨整分线 vs 6 -> 7 异铁废零头）
            var r8View = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(view0));
            r8View.Interactions?.Clear();
            r8View.Round = 8;
            r8View.Phase = GamePhase.ActionRound2;
            r8View.StateRevision = 800;
            r8View.Players[0].ActedMainActionThisTurn = true;
            r8View.Players[0].Resources = new ResourceSet { Iron = 5, GoldVoucher = 11 };
            var obsR8Iron5 = BotObservationBuilder.Build(r8View, 1);
            var ctxR8 = stratSvc.UpdateIfNeeded(new StrategicContext { SeatPlayerId = 1 }, obsR8Iron5, vp);
            var vpR8Iron5 = DynamicMarginalPricingService.BindObservation(vp, obsR8Iron5, ctxR8);
            double r8Step5To6 = vpR8Iron5.EvaluateDelta(new AssetDelta { Iron = 1 }, 8, false).TotalValue;

            r8View.Players[0].Resources.Iron = 6;
            var vpR8Iron6 = DynamicMarginalPricingService.BindObservation(vp, BotObservationBuilder.Build(r8View, 1), ctxR8);
            double r8Step6To7 = vpR8Iron6.EvaluateDelta(new AssetDelta { Iron = 1 }, 8, false).TotalValue;
            double r8ExcessGold = vpR8Iron6.EvaluateDelta(new AssetDelta { GoldVoucher = 2 }, 8, false).TotalValue;

            AssertTrue(r8Step5To6 > 7.5 && r8Step6To7 < 1.5 && r8Step5To6 > r8Step6To7 * 5.0 && r8ExcessGold < 0.3,
                $"R8 endgame step rounding must reward 5->6 Iron threshold and discount 6->7 Iron & unspendable Gold (5->6={r8Step5To6:F2}, 6->7={r8Step6To7:F2}, +2G={r8ExcessGold:F2})");
        }
    }
}
