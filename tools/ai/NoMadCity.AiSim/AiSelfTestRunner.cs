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
    }
}
