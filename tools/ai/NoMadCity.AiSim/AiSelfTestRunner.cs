using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using YC.AI.Adapters;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Ledger;
using YC.AI.Observation;
using YC.AI.Persistence;
using YC.AI.Tactical;
using YC.AI.Valuation;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Effects;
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
    }
}
