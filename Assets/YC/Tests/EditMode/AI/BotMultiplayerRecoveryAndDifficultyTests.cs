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
using YC.AI.Valuation;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Effects;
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
            var unknownCandidates = candidates.Where(c => c.EffectSummary == null || !c.EffectSummary.IsDeclineOrEnd).ToList();
            Assert.That(unknownCandidates, Is.Not.Empty);
            foreach (var uc in unknownCandidates)
            {
                var ucBreakdown = tactical.ScoreCandidate(obs, uc, null, null, null);
                Assert.That(ucBreakdown.CoverageGaps, Is.Not.Empty);
            }
        }

        [Test]
        public void SerializableBotRandomRoundTripMatchesBitForBitAndCheckpointClampsAheadState()
        {
            var rng1 = new SerializableBotRandom(202604);
            for (int i = 0; i < 37; i++)
            {
                rng1.NextDouble();
                rng1.Next(1, 1000);
            }
            ulong savedState = rng1.State;
            var expected = Enumerable.Range(0, 50).Select(_ => rng1.NextDouble()).ToArray();
            var rng2 = SerializableBotRandom.FromRawState(savedState, 999);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.That(rng2.NextDouble(), Is.EqualTo(expected[i]));
            }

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
                EffectValueOverrides = new Dictionary<string, double>(StringComparer.Ordinal) { ["influence.place"] = 14.5 }
            }, mapQuery, "sync-save-test");

            var rt = host.Coordinator.Seats[2];
            rt.StrategicContext = new StrategicContext { SeatPlayerId = 2, LastUpdatedRevision = 99, Dirty = false };
            rt.OperationIntent.OperationId = "op-ahead";
            rt.OperationIntent.StartedRevision = 99;
            rt.Ledger.LastProcessedEventSequence = 120;

            string json = host.ExportBotStateJson("sync-save-test");
            var recovered = new BotMatchController(LaunchMode.Host, mapQuery);
            Assert.That(recovered.RestoreFromBotStateJson(json, mapQuery, restoredStateRevision: 50, maxEventSequence: 40), Is.True);

            Assert.That(recovered.TryGetSeatConfiguration(2, out var cfg), Is.True);
            Assert.That(cfg.EffectValueOverrides["influence.place"], Is.EqualTo(14.5).Within(1e-6));
            Assert.That(recovered.Coordinator.Seats[2].StrategicContext.Dirty, Is.True);
            Assert.That(recovered.Coordinator.Seats[2].OperationIntent.IsActive, Is.False);
            Assert.That(recovered.Coordinator.Seats[2].Ledger.LastProcessedEventSequence, Is.LessThanOrEqualTo(40));
        }

        [Test]
        public void OpenRequestRejectionBackoffAndStratifiedSoftmaxAndLedgerExtractorsWork()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var coord = new BotSeatCoordinator(mapQuery);
            var policy = BotDifficultyCatalog.CreatePolicy(BotDifficultyId.Hard, BotRelationStyleId.Neutral, BotRouteStrategyId.RedZone, mapQuery);
            coord.RegisterBotSeat(1, policy, botRngSeed: 123, gameId: "editmode-open-backoff");

            var view = new GameStateView
            {
                GameId = "editmode-open-backoff",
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

            Assert.That(coord.TryPrepareDecision(view, 1, out var p1, out _), Is.True);
            coord.RecordSubmissionOutcome(1, p1, accepted: false, errorCode: CommandErrorCode.InsufficientResource, reason: "test_reject", needsRefresh: false);
            Assert.That(coord.TryPrepareDecision(view, 1, out var p2, out _), Is.True);
            Assert.That(p2.SelectedCandidate.CandidateId, Is.Not.EqualTo(p1.SelectedCandidate.CandidateId));

            // InteractionLedgerService ReplaceInfluence / LoseScore + IsUnknownAmount guard
            var svc = new InteractionLedgerService();
            var vp = new ValueProfileService();
            var ledger = new InteractionLedger { GameId = "editmode-ledger", ObserverPlayerId = 1 };
            var ledgerView = new GameStateView
            {
                GameId = "editmode-ledger",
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
            Assert.That(svc.SyncFromView(ledger, ledgerView, vp), Is.EqualTo(2));
            Assert.That(ledger.GetRelation(2), Is.LessThan(-30.0));
            Assert.That(InteractionLedgerService.ComputeRelationBonus(
                ledger, 1,
                new List<DirectPlayerImpact> { new DirectPlayerImpact { TargetPlayerId = 2, TargetDelta = new AssetDelta { Score = -5 }, IsUnknownAmount = true } },
                vp, 3, 5.0, 30.0, 12.0), Is.EqualTo(0.0).Within(1e-9));

            // 2-stage category-stratified Softmax anti-dilution
            var tactical = new TacticalDecisionService(mapQuery, options: new TacticalScoringOptions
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
            var softObs = new BotObservation { GameId = "soft", SeatPlayerId = 1, Round = 3, Phase = GamePhase.ActionRound1, Self = new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } };
            var softCands = new List<BotCandidate>
            {
                new BotCandidate { CandidateId = "a_0", Category = "cat_a", CommandKind = GameCommandKind.ExploreLocation, EffectSummary = new CandidateEffectSummary { MechanismScoreBonus = 10.0 } }
            };
            for (int i = 0; i < 15; i++)
                softCands.Add(new BotCandidate { CandidateId = "b_" + i, Category = "cat_b", CommandKind = GameCommandKind.MoveCity, EffectSummary = new CandidateEffectSummary { MechanismScoreBonus = 10.0 } });

            var rng = new SerializableBotRandom(424242);
            int catACount = 0;
            for (int i = 0; i < 1000; i++)
            {
                if (tactical.SelectDecision(softObs, softCands, null, null, null, rng).SelectedCandidateId == "a_0")
                    catACount++;
            }
            Assert.That(catACount / 1000.0, Is.InRange(0.42, 0.58));

            var cleanupReq = new CleanupSourceRequestRef
            {
                WindowId = "settlement_window_editmode_1",
                OwnerEffectId = "effect_cleanup_owner_editmode_1",
                OptionId = "cleanup-source_opt_editmode_1",
                InteractionId = "interaction_cleanup_src_editmode_1",
                RequestGeneration = 1,
                CandidateSetVersion = 1,
                FactsDigest = new string('b', 64),
                AnsweringPlayerId = 1
            };
            var cleanupView = new GameStateView
            {
                GameId = "editmode-cleanup-src",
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

            Assert.That(coord.TryPrepareDecision(cleanupView, 1, out var cleanupPrepared, out _), Is.True);
            Assert.That(cleanupPrepared.SelectedCandidate.CommandKind, Is.EqualTo(GameCommandKind.InvokeSettlementOption));
            Assert.That(CleanupSourceCommand.TryRead(cleanupPrepared.MintedCommand, out var parsedCleanupReq, out _), Is.True);
            Assert.That(parsedCleanupReq.OptionId, Is.EqualTo(cleanupReq.OptionId));
            Assert.That(parsedCleanupReq.FactsDigest, Is.EqualTo(cleanupReq.FactsDigest));

            // 规则对齐新增验证：供应耗尽(0)时不计入放置、任意移除无对手强制拔己方、非玩家公共标记(-1)不参与区控竞争、负分可选分支在高温下被裁剪
            Assert.That(BotRequestRegistry.TryGet("operator.replace.choose", out _), Is.True);
            Assert.That(BotRequestRegistry.TryGet("effect.map.location.target", out _), Is.True);
            Assert.That(BotRequestRegistry.TryGet("enterprise.special.order", out _), Is.True);
            Assert.That(BotDifficultyCatalog.CreateBundle(BotDifficultyId.Hard, BotRelationStyleId.Neutral).ScoringOptions.EnableDynamicRouteStance, Is.True);

            var analyzer = new EffectSpecValuationAnalyzer();
            var vpZero = new ValueProfileService(ValueProfileFactory.CreateDefault());
            var zeroSupplyView = new GameStateView
            {
                GameId = "editmode-supply-zero",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 5,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, InfluenceSupply = 0, Resources = new ResourceSet() },
                    new PlayerStateView { PlayerId = 2, InfluenceSupply = 3 }
                },
                Map = new PublicMapStateView
                {
                    Influences = new List<InfluencePlacementView>
                    {
                        new InfluencePlacementView { InfluenceId = "own_inf_1", PlayerId = 1, LocationId = "A-01", SlotId = "location:A-01:0" }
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
            var regSpecs = new List<EffectSpec>
            {
                YC.Domain.Effects.CityMoveEffectSpecFactory.Move(1, "A-02", waiveBaseCost: true, consumeMainAction: false),
                replaceAnySpec,
                remAnySpec
            };
            var regSum = analyzer.AnalyzeSpecs(regSpecs, zeroSupplyView, 1, 5, vpZero);
            Assert.That(regSum.SelfDelta.PlaceInfluenceCount, Is.EqualTo(0));
            Assert.That(regSum.SelfDelta.ReplaceInfluenceCount, Is.EqualTo(0));
            Assert.That(regSum.SelfDelta.RemoveInfluenceCount, Is.EqualTo(1));
            Assert.That(regSum.SelfDelta.RemoveOwnInfluenceCount, Is.EqualTo(1));

            // CompanyControl 快捷路径：即使未预建 RegionControlById 快照，也要计入对手公司契约区控贡献
            var spatialSvc = new SpatialValuationService(mapQuery);
            var companyReg = mapQuery.Map.Regions.First(r => r.LocationIds != null && r.LocationIds.Count > 0 && r.ScoreValue > 0);
            string companyLoc = companyReg.LocationIds[0];
            var baseRegView = new GameStateView
            {
                GameId = "editmode-company-fast-1",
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
                Map = new PublicMapStateView()
            };
            var rivalCompanyView = new GameStateView
            {
                GameId = "editmode-company-fast-2",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 8,
                Phase = GamePhase.ActionRound1,
                Players = baseRegView.Players,
                Map = new PublicMapStateView(),
                CompanyControl = new List<CompanyControlView>
                {
                    new CompanyControlView
                    {
                        RegionId = companyReg.RegionId,
                        PlayerId = 2,
                        CompanyMarkerCount = 4,
                        Contribution = 2
                    }
                }
            };
            var companyDeployCand = new BotCandidate
            {
                CandidateId = "deploy:location:" + companyLoc + ":0",
                Category = "deploy_influence",
                TargetId = "location:" + companyLoc + ":0"
            };
            double baseDelta = spatialSvc.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(baseRegView, 1), companyDeployCand, vpZero);
            double compDelta = spatialSvc.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(rivalCompanyView, 1), companyDeployCand, vpZero);
            Assert.That(compDelta, Is.LessThan(baseDelta - 1.0));
        }

        [Test]
        public void CleanupOrderDeferredResponseBlocksClosureAndUsageResetWithoutNoProgressFault()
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

            registry.RegisterEventHandler(new EffectEventHandlerRegistration(
                subId, InfluenceEventTypeIds.InfluenceRemoved, "*", "handler.test.cleanup_dep",
                _ => Array.Empty<EffectSpec>(),
                abilityId: "test.ability.dep",
                definitionVersion: "v1",
                contentHash: "h1")
            {
                AttachmentKind = EventResponseAttachmentKind.DeferredPlayerResponse
            });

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
                GameId = "editmode-cleanup-barrier",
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

            rt.EffectNodes.AddRange(new[] { ownerNode, cleanupChild, opNode, roundEndNode, resetNode, depRoot, depBody });
            rt.MainNodes.AddRange(new[]
            {
                new MainlineNodeRuntimeState
                {
                    NodeId = "main_cleanup_1",
                    RoundExecutionId = "round_4",
                    RoundNumber = 4,
                    NodeTypeId = RoundMainlineNodeTypeIds.PlayerCleanupWindow,
                    PlayerId = 1,
                    ExecutionEffectId = ownerId,
                    Status = EffectNodeStatus.Completed
                },
                new MainlineNodeRuntimeState
                {
                    NodeId = "main_cleanup_2",
                    RoundExecutionId = "round_4",
                    RoundNumber = 4,
                    NodeTypeId = RoundMainlineNodeTypeIds.PlayerCleanupWindow,
                    PlayerId = 2,
                    ExecutionEffectId = ownerId,
                    Status = EffectNodeStatus.Completed
                },
                new MainlineNodeRuntimeState
                {
                    NodeId = "main_round_end_4",
                    RoundExecutionId = "round_4",
                    RoundNumber = 4,
                    NodeTypeId = RoundMainlineNodeTypeIds.RoundEnded,
                    PlayerId = 1,
                    ExecutionEffectId = roundEndId,
                    Status = EffectNodeStatus.Blocked
                }
            });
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
                PendingBody = new List<EffectSpecRuntimeState> { EffectSpec.Create(waitBodyType, playerId: 2).ToPersistentDefinition() },
                VersionRef = new AbilityVersionRef { ContentPackHash = registry.ContentPackHash, ExecutorVersion = InfluenceDepartureProtocol.Version }
            });

            EffectNodeRuntimeState LiveNode(string id) => rt.EffectNodes.Single(n => n.EffectId == id);
            var exec = new EffectTreeExecutor(state, registry);
            var run1 = exec.RunUntilQuiescent();
            Assert.That(run1.Faulted, Is.False);
            Assert.That(rt.Status, Is.EqualTo(EffectRuntimeStatus.Active));
            Assert.That(LiveNode(childId).Status, Is.EqualTo(EffectNodeStatus.Blocked));
            Assert.That(LiveNode(ownerId).SettlementWindow.IsClosed, Is.False);
            Assert.That(rt.Blockers.Any(b => b.OwnerEffectId == childId && b.BlockerKind == "deferred_response_dependency" && !b.IsResolved), Is.True);
            Assert.That(LiveNode(resetId).Status, Is.EqualTo(EffectNodeStatus.Blocked));
            Assert.That(rt.Blockers.Any(b => b.OwnerEffectId == resetId && b.BlockerKind == "deferred_response_dependency" && !b.IsResolved), Is.True);

            var openReq = rt.InteractionRequests.Single(r => r.Status == "open" && r.InteractionTypeId == "test.deferred.confirm");
            Assert.That(exec.TrySubmitInteraction(openReq.GetStableInteractionId(), 2, NormalizedValue.CreateBoolean(true), out _), Is.True);
            var run2 = exec.RunUntilQuiescent();
            Assert.That(run2.Faulted, Is.False);
            Assert.That(LiveNode(childId).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(LiveNode(ownerId).SettlementWindow.IsClosed, Is.True);
            Assert.That(LiveNode(resetId).Status, Is.EqualTo(EffectNodeStatus.Completed));
        }

        [Test]
        public void SecondPassAuditFixesSupplyIsolationDiyStylesBuildPaymentModeAndDecline()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var analyzer = new EffectSpecValuationAnalyzer();
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());

            // 1. 跳过条件式与互斥分支不能泄漏 VirtualSupplyRemaining 给后续节点
            var sup1View = new GameStateView
            {
                GameId = "editmode-supply-branch",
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
            Assert.That(condPlusPlace.SelfDelta.PlaceInfluenceCount, Is.EqualTo(1));

            var choiceSpec = EffectSpec.Create(LuaDomainEffectTypeIds.Choice, ItemTransferEffectExecutor.Object(
                "minSelections", NormalizedValue.CreateInteger(1),
                "maxSelections", NormalizedValue.CreateInteger(1)), 1);
            choiceSpec.NestedEffectGroups.Add(new List<EffectSpec> { placeSpec });
            choiceSpec.NestedEffectGroups.Add(new List<EffectSpec> { placeSpec });
            Assert.That(analyzer.AnalyzeSpecs(new List<EffectSpec> { choiceSpec, placeSpec }, sup1View, 1, 3, vp).SelfDelta.PlaceInfluenceCount, Is.EqualTo(1));

            var sup2View = new GameStateView
            {
                GameId = "editmode-supply-branch-2",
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
            Assert.That(analyzer.AnalyzeSpecs(new List<EffectSpec> { choiceSpec, placeSpec }, sup2View, 1, 3, vp).SelfDelta.PlaceInfluenceCount, Is.EqualTo(2));

            // 2. DIY ContentDefinitions + 9格满盘叠放样式匹配
            var diyBlue = new YC.Domain.Facilities.FacilityCardDefinition { FacilityId = "editmode_diy_blue", Color = "blue", Score = 3, GoldVoucherCost = 2 };
            var diyRed = new YC.Domain.Facilities.FacilityCardDefinition { FacilityId = "editmode_diy_red", Color = "red", Score = 1 };
            var diyStyle = new YC.Domain.CityStyles.CityStyleDefinition
            {
                CityStyleId = "editmode_diy_style",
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
                Facilities = new List<YC.Domain.Facilities.FacilityCardDefinition> { diyBlue, diyRed },
                CityStyles = new List<YC.Domain.CityStyles.CityStyleDefinition> { diyStyle }
            };
            var diyView = new GameStateView
            {
                GameId = "editmode-diy-style",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 5,
                Phase = GamePhase.ActionRound1,
                Decks = new PublicDeckStateView { PublicCityStyleSupplyIds = new List<string> { diyStyle.CityStyleId } },
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } },
                Map = new PublicMapStateView
                {
                    Facilities = Enumerable.Range(0, YC.Domain.Facilities.BuildFacilityService.CityBoardSlotCount).Select(slot => new FacilityPlacementView
                    {
                        PlayerId = 1,
                        FacilityCardId = slot == 0 ? diyBlue.FacilityId : diyRed.FacilityId,
                        CityBoardSlotIndex = slot
                    }).ToList()
                }
            };
            var styleEval = new OneStepCityStyleEvaluator(diyDefs).EvaluateBestSlotForFacility(diyView, 1, diyBlue.FacilityId);
            Assert.That(styleEval.ImmediateDeclarationReady, Is.True);
            Assert.That(styleEval.BonusScore, Is.GreaterThan(1.0));

            // 3. facility.build.normal 限定 paymentMode = gold 与 payment_confirmation canPay=false
            var buildDefs = new GameContentDefinitions
            {
                Facilities = new List<YC.Domain.Facilities.FacilityCardDefinition>
                {
                    new YC.Domain.Facilities.FacilityCardDefinition
                    {
                        FacilityId = diyBlue.FacilityId,
                        Color = "blue",
                        Score = 3,
                        GoldVoucherCost = 2,
                        ResourceCost = new ResourceSet { Originium = 1 }
                    }
                }
            };
            var buildView = new GameStateView
            {
                GameId = "editmode-build-mode",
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
                        EffectId = "eff_editmode_build_gold",
                        EffectTypeId = YC.Domain.Facilities.FacilityEntryEffectTypeIds.Build,
                        PlayerId = 1,
                        NormalizedArguments = ItemTransferEffectExecutor.Object(
                            "paymentMode", NormalizedValue.CreateString("gold"),
                            "sourceKind", NormalizedValue.CreateString("supply"))
                    }
                },
                ItemZones = new YC.Domain.Items.ItemZoneStateView
                {
                    Items = new List<YC.Domain.Items.ItemInstanceState>
                    {
                        new YC.Domain.Items.ItemInstanceState { ItemId = "fac_inst_1", DefinitionId = diyBlue.FacilityId, ZoneId = "z_fac_sup" }
                    }
                },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_editmode_build_gold",
                        OwnerEffectId = "eff_editmode_build_gold",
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
            Assert.That(buildCands.Any(c => c.CandidateId == "effect_build:fac_inst_1:gold"), Is.True);
            Assert.That(buildCands.Any(c => c.CandidateId == "effect_build:fac_inst_1:resources"), Is.False);
            var unpayableView = new GameStateView
            {
                GameId = "editmode-unpay",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } },
                Interactions = new List<InteractionView>
                {
                    new InteractionView
                    {
                        InteractionId = "req_unpay_1",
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
            Assert.That(unpayDecision.SelectedCandidateId, Does.Contain("decline"));
        }

        [Test]
        public void BasicCharacterDiscardSignAndBoardHarvestValuationMatchRules()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);
            var analyzer = new EffectSpecValuationAnalyzer(mapQuery);
            var vp = new ValueProfileService(ValueProfileFactory.CreateDefault());

            // 1. 第二层实际采集收益应根据盘面真实矿产变化（无矿为 0，2 纯源石 >> 1 源石）
            var harvestSpec = EffectSpec.Create(ResourceCollectionEffectExecutor.TypeId, ItemTransferEffectExecutor.Object(
                "apiVersion", NormalizedValue.CreateInteger(1),
                "player", NormalizedValue.CreateString("1"),
                "scope", NormalizedValue.CreateString("extra")), 1);
            var sampleLoc = mapQuery.Map.Locations.First();

            var emptyView = new GameStateView
            {
                GameId = "editmode-harvest-empty",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = new List<PlayerStateView>
                {
                    new PlayerStateView { PlayerId = 1, CityLocationId = sampleLoc.LocationId, Resources = new ResourceSet() }
                },
                Map = new PublicMapStateView()
            };
            var emptySum = analyzer.AnalyzeSpecs(new[] { harvestSpec }, emptyView, 1, 4, vp);
            Assert.That(EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(emptySum, vp, emptyView, 1, 4), Is.EqualTo(0.0).Within(1e-6));

            var richView = new GameStateView
            {
                GameId = "editmode-harvest-rich",
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 4,
                Phase = GamePhase.ActionRound1,
                Players = emptyView.Players,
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
                }
            };
            var richSum = analyzer.AnalyzeSpecs(new[] { harvestSpec }, richView, 1, 4, vp);
            Assert.That(richSum.SelfDelta.PureOriginium, Is.EqualTo(2));
            Assert.That(EffectSpecValuationAnalyzer.EvaluateSummaryNetValue(richSum, vp, richView, 1, 4), Is.GreaterThan(20.0));

            // 2. 条件溯源断链预防 & 未绑定 ability_action 空间估值
            var spatial = new SpatialValuationService(mapQuery);
            var unboundMil = new BotCandidate
            {
                CandidateId = "ability:test_mil",
                Category = "ability_action",
                EffectSummary = new CandidateEffectSummary
                {
                    SourceCategory = "ability_action",
                    ConsumesMainAction = true,
                    SelfDelta = new AssetDelta { PlaceInfluenceCount = 2 }
                }
            };
            Assert.That(spatial.EvaluateCandidateSpatialDelta(BotObservationBuilder.Build(richView, 1), unboundMil, vp), Is.GreaterThan(1.0));
        }

        [Test]
        public void RoomBotPolicies_ResolveLatestTrainedL3ModeAndRouteOverlays_PreserveEasyOverrides_AndRefreshStaleSaves()
        {
            var map = StaticMapDefinitions.Resolve(StaticMapDefinitions.FourPlayerMapId);
            var mapQuery = new MapQueryService(map);

            GameStateView MakeModeView(string ruleModeId, params string[] expansions) => new GameStateView
            {
                GameId = "l3-room-check-" + ruleModeId,
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                MapId = StaticMapDefinitions.FourPlayerMapId,
                Round = 8,
                Phase = GamePhase.ActionRound1,
                RuleConfiguration = new GameRuleConfiguration
                {
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    RuleModeId = ruleModeId,
                    EnabledExpansionIds = new List<string>(expansions),
                    PlayerCount = 4
                },
                Players = new List<PlayerStateView> { new PlayerStateView { PlayerId = 1, Resources = new ResourceSet() } }
            };

            // 1. 困难 + 自动搭配：在企业家模式下命中 2026-12-09 盲测优胜包 proto_liquid_endgame
            var hardAuto = (TacticalDecisionService)BotDifficultyCatalog.CreatePolicy(
                BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, mapQuery);
            Assert.That(hardAuto.Options.EnableDynamicRouteStance, Is.True);
            var entObs = BotObservationBuilder.Build(MakeModeView("entrepreneur", "core", "enterprise", "infected"), 1);
            var entProfile = hardAuto.ResolveProfileForObservation(entObs, new StrategicContext { SeatPlayerId = 1, RouteStance = StrategicRouteStance.RedZone }).Profile;
            Assert.That(entProfile.StrategicTuning.LiquidationPressureScale, Is.EqualTo(1.65).Within(1e-6));
            Assert.That(entProfile.StrategicTuning.ScoreConversionScale, Is.EqualTo(1.55).Within(1e-6));
            Assert.That(entProfile.StrategicTuning.ReservationWeightScale, Is.EqualTo(1.25).Within(1e-6));
            Assert.That(entProfile.RoundConversionCurves[AssetValueKind.GoldVoucher][7], Is.EqualTo(-0.60).Within(1e-6));

            // 2. 显式指定稳健基建(camp) / 积极拓荒(redzone) 时，仍复用当前规则环境训练出的第三层路线方向盘
            var hardCamp = (TacticalDecisionService)BotDifficultyCatalog.CreatePolicy(
                BotDifficultyId.Hard, BotRelationStyleId.Balanced, BotRouteStrategyId.Camp, mapQuery);
            Assert.That(hardCamp.Options.EnableDynamicRouteStance, Is.False);
            Assert.That(hardCamp.Options.FixedRouteStance, Is.EqualTo(StrategicRouteStance.Camp));
            var coreObs = BotObservationBuilder.Build(MakeModeView("standard", "core"), 1);
            var coreCampProfile = hardCamp.ResolveProfileForObservation(coreObs, new StrategicContext { SeatPlayerId = 1 }).Profile;
            Assert.That(coreCampProfile.BuildFacilityBoardProgressBonus, Is.EqualTo(5.2252).Within(1e-4));
            Assert.That(coreCampProfile.CityStyleGapScale, Is.EqualTo(1.7744).Within(1e-4));
            Assert.That(coreCampProfile.StrategicTuning.StyleCellPenalty, Is.EqualTo(6.5020).Within(1e-4));

            var enterpriseObs = BotObservationBuilder.Build(MakeModeView("standard", "core", "enterprise"), 1);
            var enterpriseCtx = new StrategicContext
            {
                SeatPlayerId = 1,
                RouteStance = StrategicRouteStance.RedZone,
                EnterpriseFocus = new EnterpriseFocusPlan { PrimaryEnterpriseDefId = "enterprise.mama_johns" },
                PrimaryStyleDirection = new StyleDirectionPlan { CityStyleId = "city_style_core_commercial_area" }
            };
            var enterpriseProfile = hardAuto.ResolveProfileForObservation(enterpriseObs, enterpriseCtx).Profile;
            Assert.That(enterpriseProfile.BuildFacilityBoardProgressBonus, Is.EqualTo(11.5000).Within(1e-4));
            Assert.That(enterpriseProfile.RoundConversionCurves[AssetValueKind.Iron][0], Is.EqualTo(0.1500).Within(1e-4));
            Assert.That(enterpriseProfile.RoundConversionCurves[AssetValueKind.Iron][7], Is.EqualTo(-0.4600).Within(1e-4));
            Assert.That(enterpriseProfile.ActiveSeatEnterpriseOverlay, Is.Not.Null);
            Assert.That(enterpriseProfile.ActiveSeatEnterpriseOverlay.UpgradeFocusBias, Is.EqualTo(5.0).Within(1e-4));
            Assert.That(enterpriseProfile.ActiveSeatEnterpriseOverlay.LateGoldCurveDelta, Is.EqualTo(0.65).Within(1e-4));
            Assert.That(enterpriseProfile.ActiveSeatEnterpriseOverlay.SaleAggressionMult, Is.EqualTo(1.65).Within(1e-4));
            Assert.That(enterpriseProfile.RoundConversionCurves[AssetValueKind.GoldVoucher][7], Is.EqualTo(-0.7693 + 0.65).Within(1e-4));
            Assert.That(enterpriseProfile.ActiveSeatCityStyleOverlay, Is.Not.Null);
            Assert.That(enterpriseProfile.ActiveSeatCityStyleOverlay.CityStyleId, Is.EqualTo("city_style_core_commercial_area"));

            var hardRedZone = (TacticalDecisionService)BotDifficultyCatalog.CreatePolicy(
                BotDifficultyId.Hard, BotRelationStyleId.Vindictive, BotRouteStrategyId.RedZone, mapQuery);
            Assert.That(hardRedZone.Options.FixedRouteStance, Is.EqualTo(StrategicRouteStance.RedZone));
            var infObs = BotObservationBuilder.Build(MakeModeView("standard", "core", "enterprise", "infected"), 1);
            var infRedProfile = hardRedZone.ResolveProfileForObservation(infObs, new StrategicContext { SeatPlayerId = 1 }).Profile;
            Assert.That(infRedProfile.CityMoveBaseBonus, Is.EqualTo(0.8179).Within(1e-4));
            Assert.That(infRedProfile.CityStyleGapScale, Is.EqualTo(0.2375).Within(1e-4));
            Assert.That(infRedProfile.StrategicTuning.EnterpriseCoopBonusScale, Is.EqualTo(1.5858).Within(1e-4));
            Assert.That(infRedProfile.FormulaTuning.RedZoneLocationHarvestMult, Is.EqualTo(1.3241).Within(1e-4));
            Assert.That(infRedProfile.FormulaTuning.T1InitialLevel1Weight, Is.EqualTo(1.9001).Within(1e-4));
            Assert.That(infRedProfile.FormulaTuning.T1SharedPoolPreference, Is.EqualTo(-3.7484).Within(1e-4));

            // 3. 简单难度保留玩家自定义 EffectValueOverrides，同时不泄露第三层回合转化曲线
            var easyCustom = (TacticalDecisionService)BotDifficultyCatalog.CreatePolicy(
                BotDifficultyId.Easy, BotRelationStyleId.Balanced, BotRouteStrategyId.Auto, mapQuery,
                new Dictionary<string, double>(StringComparer.Ordinal) { ["influence.place"] = 18.5 });
            var easyResolved = easyCustom.ResolveProfileForObservation(entObs, new StrategicContext { SeatPlayerId = 1 });
            Assert.That(easyResolved.GetEffectReferenceValue("influence.place"), Is.EqualTo(18.5).Within(1e-6));
            Assert.That(easyResolved.GetConversionRatio(AssetValueKind.GoldVoucher, 8), Is.EqualTo(0.0).Within(1e-9));
            var easyCand = new BotCandidate
            {
                CandidateId = "easy_place",
                Category = "deploy_influence",
                EffectSummary = new CandidateEffectSummary { SelfDelta = new AssetDelta { PlaceInfluenceCount = 1 } }
            };
            var easyBreakdown = easyCustom.ScoreCandidate(entObs, easyCand, null, null, null);
            Assert.That(easyBreakdown.BaseNetValue, Is.EqualTo(18.5).Within(1e-6));

            // 4. 自动搭配(Auto) 存读档保持动态路线姿态，且加载旧版参数快照时自动置 Dirty 重建战略上下文
            var host = new BotMatchController(LaunchMode.Host, mapQuery);
            host.ConfigureBotSeat(new BotSeatConfiguration
            {
                PlayerId = 2,
                Difficulty = BotDifficultyId.Normal,
                Style = BotRelationStyleId.Balanced,
                RouteStrategy = BotRouteStrategyId.Auto,
                BotRngSeed = 404
            }, mapQuery, "auto-persist-test");
            host.Coordinator.Seats[2].StrategicContext = new StrategicContext
            {
                SeatPlayerId = 2,
                LastUpdatedRevision = 10,
                Dirty = false
            };

            string savedJson = host.ExportBotStateJson("auto-persist-test");
            var recovered = new BotMatchController(LaunchMode.Host, mapQuery);
            Assert.That(recovered.RestoreFromBotStateJson(savedJson, mapQuery, restoredStateRevision: 10), Is.True);
            Assert.That(recovered.TryGetSeatConfiguration(2, out var recCfg), Is.True);
            Assert.That(recCfg.RouteStrategy, Is.EqualTo(BotRouteStrategyId.Auto));
            Assert.That(((TacticalDecisionService)recovered.Coordinator.Seats[2].Policy).Options.EnableDynamicRouteStance, Is.True);
            Assert.That(recovered.Coordinator.Seats[2].StrategicContext.Dirty, Is.False);

            // 模拟旧版本存档（ValueProfileVersion 变化）：恢复后自动触发战略上下文刷新
            var staleDto = BotPersistenceState.Deserialize(savedJson);
            staleDto.Seats[0].ValueProfileVersion = "yc.value_profile.l3_20261209";
            var upgraded = new BotMatchController(LaunchMode.Host, mapQuery);
            Assert.That(upgraded.RestoreFromBotStateJson(Newtonsoft.Json.JsonConvert.SerializeObject(staleDto), mapQuery, restoredStateRevision: 10), Is.True);
            Assert.That(upgraded.Coordinator.Seats[2].StrategicContext.Dirty, Is.True);
        }
    }
}
