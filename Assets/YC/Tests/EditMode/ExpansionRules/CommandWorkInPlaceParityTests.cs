using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Multiplayer;

namespace YC.Tests.EditMode.ExpansionRules
{
    public sealed class CommandWorkInPlaceParityTests
    {
        private const string PromptWaitType = "test.cmd_work.wait";
        private const string NonClosedStepType = "test.cmd_work.non_closed";
        private const string ClosedTailType = "test.cmd_work.closed_tail";
        private const string MutateThenFaultType = "test.cmd_work.mutate_fault";

        private static GameState CreateSeedState()
        {
            var state = new GameState { GameId = "test.command_work.in_place" };
            state.Players.Add(new PlayerState { PlayerId = 1, Name = "P1" });
            state.Players.Add(new PlayerState { PlayerId = 2, Name = "P2" });
            return state;
        }

        private static EffectRegistry CreateRegistry(List<GameState> retainedByNonClosed, bool closedPrompt = true, bool includeNonClosed = true)
        {
            var registry = new EffectRegistry();
            Func<EffectExecutionContext, EffectStepResult> promptBody = context =>
            {
                if (context.Node.FlowStage == "done")
                {
                    context.State.Players[0].Score += 3;
                    string nextType = includeNonClosed ? NonClosedStepType : ClosedTailType;
                    return EffectStepResult.Completed()
                        .AddChild(EffectSpec.Create(nextType, playerId: 1));
                }

                return EffectStepResult.Continue("done").AddInteraction(new EffectInteractionSpec
                {
                    InteractionTypeId = "test.cmd_work.choice",
                    AnsweringPlayerId = 1,
                    PromptKey = "test.cmd_work.choice",
                    AnswerSchema = "candidate_id",
                    CandidateIds = { "ok" },
                    MinSelections = 1,
                    MaxSelections = 1
                });
            };
            if (closedPrompt)
            {
                typeof(EffectRegistry).GetMethod("RegisterWithoutStateRetention", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(registry, new object[]
                    {
                        PromptWaitType,
                        promptBody,
                        EffectExecutorKind.IntrinsicFlow,
                        "v1"
                    });
            }
            else
            {
                registry.Register(PromptWaitType, promptBody, EffectExecutorKind.IntrinsicFlow, "v1");
            }

            registry.Register(NonClosedStepType, context =>
            {
                retainedByNonClosed?.Add(context.State);
                context.State.Players[0].Score += 5;
                return EffectStepResult.Completed()
                    .AddChild(EffectSpec.Create(ClosedTailType, playerId: 1));
            }, EffectExecutorKind.Atomic, "v1");

            typeof(EffectRegistry).GetMethod("RegisterWithoutStateRetention", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(registry, new object[]
                {
                    ClosedTailType,
                    (Func<EffectExecutionContext, EffectStepResult>)(context =>
                    {
                        context.State.Players[0].Score += 2;
                        return EffectStepResult.Completed();
                    }),
                    EffectExecutorKind.Atomic,
                    "v1"
                });

            typeof(EffectRegistry).GetMethod("RegisterWithoutStateRetention", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(registry, new object[]
                {
                    MutateThenFaultType,
                    (Func<EffectExecutionContext, EffectStepResult>)(context =>
                    {
                        context.State.Players[0].Score = 777;
                        throw new InvalidOperationException("forced_mid_step_fault");
                    }),
                    EffectExecutorKind.Atomic,
                    "v1"
                });

            return registry;
        }

        private static GameCommand CreateAnswerCommand(GameState state, int playerId = 1)
        {
            var request = state.EffectRuntime.InteractionRequests.FindLast(r => r.Status == "open");
            Assert.That(request, Is.Not.Null);
            var command = new GameCommand
            {
                Kind = GameCommandKind.AnswerInteraction,
                PlayerId = playerId
            };
            command.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = request.GetStableInteractionId();
            command.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] =
                request.StateRevision.ToString(CultureInfo.InvariantCulture);
            command.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "ok";
            return command;
        }

        [Test]
        public void InPlaceCommandWorkEliminatesInternalClonesAndMatchesDualBufferDigest()
        {
            var seed = CreateSeedState();
            var baselineRetained = new List<GameState>();
            var candidateRetained = new List<GameState>();

            void PrepareSeed(EffectRegistry reg, GameState target)
            {
                var engine = new EffectTreeExecutor(target, reg);
                engine.CreateRoot(EffectSpec.Create(PromptWaitType, playerId: 1));
                Assert.That(engine.RunUntilQuiescent().WaitingForInput, Is.True);
            }

            var baselineRegistry = CreateRegistry(baselineRetained);
            PrepareSeed(baselineRegistry, seed);
            var command = CreateAnswerCommand(seed);
            string beforeDigest = RuleStateDigestService.Compute(seed);

            (CommandResult result, GameState finalState, int handlerClones, int handlerCopies, bool transferred) Run(
                EffectRegistry reg, bool ownWork)
            {
                var session = new GameSession(GameStateCloneService.DeepClone(seed));
                session.RegisterHandler(new AnswerInteractionCommandHandler(reg));
                void CallSession(string name, params object[] args) =>
                    typeof(GameSession).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(session, args);

                CallSession("BindBackgroundExecutionWithCommitMode", 501L, 1, ownWork);
                CallSession("ClaimBackgroundOwner", 501L);
                try
                {
                    session.EnableConfirmedRecoveryCapture();
                    session.ExecutionTimings.Enabled = true;
                    var res = session.Submit(GameCommandDto.FromCommand(command).ToCommand());
                    var snap = session.ExecutionTimings.Snapshot();
                    int clones = snap.TryGetValue("handler.clone.calls", out var cc) ? (int)cc : 0;
                    int copies = snap.TryGetValue("handler.copy.calls", out var cp) ? (int)cp : 0;
                    bool recoveryOwned = snap.ContainsKey("recovery.capture.owned_work.calls");
                    return (res, GameStateCloneService.DeepClone(session.State), clones, copies, recoveryOwned);
                }
                finally
                {
                    CallSession("ReleaseBackgroundOwner", 501L);
                }
            }

            var baseline = Run(CreateRegistry(baselineRetained, closedPrompt: true, includeNonClosed: false), ownWork: false);
            var candidateRegistry = CreateRegistry(candidateRetained, closedPrompt: true, includeNonClosed: false);
            var candidate = Run(candidateRegistry, ownWork: true);

            Assert.That(baseline.result.Succeeded, Is.True);
            Assert.That(candidate.result.Succeeded, Is.True);
            Assert.That(baseline.finalState.Players[0].Score, Is.EqualTo(5));
            Assert.That(candidate.finalState.Players[0].Score, Is.EqualTo(5));
            Assert.That(RuleStateDigestService.Compute(candidate.finalState),
                Is.EqualTo(RuleStateDigestService.Compute(baseline.finalState)));
            Assert.That(GameStateCloneService.AreEquivalent(baseline.finalState, candidate.finalState), Is.True);

            Assert.That(baseline.handlerClones, Is.GreaterThan(0));
            Assert.That(candidate.handlerClones, Is.EqualTo(0), "封闭链原地命令推进不应再在 Submit 内部执行 handler.clone。");
            Assert.That(candidate.handlerCopies, Is.EqualTo(0), "封闭链原地命令推进不应再在 Submit 内部执行 handler.copy。");
            Assert.That(candidate.transferred, Is.True, "封闭链完成后应允许直接转移恢复所有权。");
            Assert.That(candidateRetained, Is.Empty);

            var nonClosedBaseline = Run(CreateRegistry(new List<GameState>(), closedPrompt: true, includeNonClosed: true), ownWork: false);
            var nonClosedRetained = new List<GameState>();
            var nonClosedCandidate = Run(CreateRegistry(nonClosedRetained, closedPrompt: true, includeNonClosed: true), ownWork: true);
            Assert.That(nonClosedCandidate.result.Succeeded, Is.True);
            Assert.That(nonClosedCandidate.finalState.Players[0].Score, Is.EqualTo(10));
            Assert.That(GameStateCloneService.AreEquivalent(nonClosedBaseline.finalState, nonClosedCandidate.finalState), Is.True);
            Assert.That(nonClosedCandidate.transferred, Is.True, "非封闭子步骤应先脱离原图运行，而不应污染外层工作图所有权。");
            Assert.That(nonClosedRetained, Has.Count.EqualTo(1));
            nonClosedRetained[0].Players[0].Score = -999;
            var recovery = CreateSessionStateCheck(seed, nonClosedCandidate.finalState);
            Assert.That(recovery, Is.EqualTo(10));
            Assert.That(RuleStateDigestService.Compute(seed), Is.EqualTo(beforeDigest));
        }

        [Test]
        public void InPlaceMidStepFaultReplaysFromOriginalStateAndRollsBackMutations()
        {
            var seed = CreateSeedState();
            var reg = CreateRegistry(null);
            reg.Register(PromptWaitType + ".fault", context =>
            {
                if (context.Node.FlowStage == "fault_step")
                {
                    return EffectStepResult.Completed()
                        .AddChild(EffectSpec.Create(MutateThenFaultType, playerId: 1));
                }

                return EffectStepResult.Continue("fault_step").AddInteraction(new EffectInteractionSpec
                {
                    InteractionTypeId = "test.cmd_work.choice",
                    AnsweringPlayerId = 1,
                    PromptKey = "test.cmd_work.choice",
                    AnswerSchema = "candidate_id",
                    CandidateIds = { "ok" },
                    MinSelections = 1,
                    MaxSelections = 1
                });
            }, EffectExecutorKind.IntrinsicFlow, "v1");

            var engine = new EffectTreeExecutor(seed, reg);
            engine.CreateRoot(EffectSpec.Create(PromptWaitType + ".fault", playerId: 1));
            Assert.That(engine.RunUntilQuiescent().WaitingForInput, Is.True);
            var command = CreateAnswerCommand(seed);
            string beforeDigest = RuleStateDigestService.Compute(seed);

            (CommandResult result, GameState finalState) Run(bool ownWork)
            {
                var session = new GameSession(GameStateCloneService.DeepClone(seed));
                session.RegisterHandler(new AnswerInteractionCommandHandler(reg));
                void CallSession(string name, params object[] args) =>
                    typeof(GameSession).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(session, args);

                CallSession("BindBackgroundExecutionWithCommitMode", 502L, 1, ownWork);
                CallSession("ClaimBackgroundOwner", 502L);
                try
                {
                    session.EnableConfirmedRecoveryCapture();
                    var res = session.Submit(GameCommandDto.FromCommand(command).ToCommand());
                    return (res, GameStateCloneService.DeepClone(session.State));
                }
                finally
                {
                    CallSession("ReleaseBackgroundOwner", 502L);
                }
            }

            var baseline = Run(false);
            var candidate = Run(true);

            Assert.That(baseline.result.Succeeded, Is.False);
            Assert.That(candidate.result.Succeeded, Is.False);
            Assert.That(candidate.finalState.Players[0].Score, Is.EqualTo(0));
            Assert.That(GameStateCloneService.AreEquivalent(baseline.finalState, candidate.finalState), Is.True);
            Assert.That(RuleStateDigestService.Compute(seed), Is.EqualTo(beforeDigest));
        }

        [Test]
        public void ExpandedHandlersInPlaceCommandWorkMatchesDualBufferDigestOnSuccessAndFailure()
        {
            var contextType = Type.GetType("YC.Presentation.GameLaunchContext, Assembly-CSharp", true);
            var bootstrapperType = Type.GetType("YC.Presentation.GameSessionBootstrapper, Assembly-CSharp", true);
            var instanceProp = contextType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            var previousContext = instanceProp.GetValue(null);
            var setter = instanceProp.GetSetMethod(true);

            GameSession CreateActionRoundSession()
            {
                UnityEngine.GameObject contextObj = null;
                try
                {
                    setter.Invoke(null, new object[] { null });
                    contextObj = new UnityEngine.GameObject("InPlaceParityContext");
                    var context = contextObj.AddComponent(contextType);
                    var seats = new List<PlayerSeat>
                    {
                        new PlayerSeat { PlayerId = 1, PlayerName = "P1", Color = RoomConfigurationService.GetSeatColor(0) },
                        new PlayerSeat { PlayerId = 2, PlayerName = "P2", Color = RoomConfigurationService.GetSeatColor(1) },
                        new PlayerSeat { PlayerId = 3, PlayerName = "P3", Color = RoomConfigurationService.GetSeatColor(2) }
                    };
                    var order = new List<int> { 1, 2, 3 };
                    var cfg = new GameRuleConfiguration
                    {
                        MapId = YC.Domain.Maps.StaticMapDefinitions.ThreePlayerMapId,
                        PlayerCount = 3,
                        OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion,
                        EnabledExpansionIds = new List<string> { "core" }
                    };
                    const string fixedGameId = "inplace-parity-game";
                    var initRandom = GameplayRandomRuntime.Create(fixedGameId);
                    var configureMethod = contextType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .First(m => m.Name == "Configure" && m.GetParameters().Length == 9);
                    configureMethod.Invoke(context, new object[]
                    {
                        LaunchMode.Local, 1, "inplace-parity", seats, cfg, (IReadOnlyList<int>)order, fixedGameId, 77, initRandom
                    });
                    var built = bootstrapperType.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
                        .Invoke(null, new object[] { context, false, false });
                    var session = (GameSession)built.GetType().GetField("Session").GetValue(built);
                    for (int i = 0; i < 60 && session.State.Phase != GamePhase.ActionRound1; i++)
                    {
                        var req = session.State.EffectRuntime.InteractionRequests.FindLast(r => r.Status == "open");
                        if (req != null)
                        {
                            var ans = DeterministicSimulationCoordinatorTests.CreateCurrentAnswer(session, req.AnsweringPlayerId, "seed-ans-" + i);
                            Assert.That(session.Submit(ans).Succeeded, Is.True);
                        }
                        else if (session.State.Phase == GamePhase.CharacterCover)
                        {
                            var p = session.State.FindPlayer(session.State.CurrentPlayerId);
                            var cov = new GameCommand { CommandId = "seed-cov-" + i, Kind = GameCommandKind.CoverCharacterCard, PlayerId = p.PlayerId };
                            cov.Parameters[YC.Application.Gameplay.CoverCharacterCardCommandHandler.CardIdParameter] = p.HandCardIds[0];
                            Assert.That(session.Submit(cov).Succeeded, Is.True);
                        }
                        else
                        {
                            Assert.That(session.Submit(new GameCommand
                            {
                                CommandId = "seed-end-" + i,
                                Kind = GameCommandKind.EndAction,
                                PlayerId = session.State.CurrentPlayerId
                            }).Succeeded, Is.True);
                        }
                    }
                    Assert.That(session.State.Phase, Is.EqualTo(GamePhase.ActionRound1));
                    return session;
                }
                finally
                {
                    if (contextObj != null) UnityEngine.Object.DestroyImmediate(contextObj);
                    setter.Invoke(null, new[] { previousContext });
                }
            }

            string RunDeployAndBadDispatch(bool ownWork)
            {
                var session = CreateActionRoundSession();
                int curPlayer = session.State.CurrentPlayerId;
                var mapQuery = new YC.Domain.Maps.MapQueryService(YC.Domain.Maps.StaticMapDefinitions.Resolve(session.State.MapId));
                var influenceService = new YC.Domain.Influence.InfluenceService(mapQuery);
                var legalPlace = influenceService.GetLegalPlacementSlotIds(session.State, curPlayer)[0];
                var badDispatchCmd = new GameCommand
                {
                    CommandId = "parity-bad-dispatch",
                    Kind = GameCommandKind.DispatchInfluence,
                    PlayerId = curPlayer,
                    SourceId = "non-existent-source",
                    TargetId = legalPlace
                };
                var deployCmd = new GameCommand
                {
                    CommandId = "parity-deploy",
                    Kind = GameCommandKind.DeployInfluence,
                    PlayerId = curPlayer,
                    TargetId = legalPlace
                };

                void CallSession(string name, params object[] args) =>
                    typeof(GameSession).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(session, args);

                CallSession("BindBackgroundExecutionWithCommitMode", 601L, curPlayer, ownWork);
                CallSession("ClaimBackgroundOwner", 601L);
                try
                {
                    session.EnableConfirmedRecoveryCapture();
                    var badRes = session.Submit(GameCommandDto.FromCommand(badDispatchCmd).ToCommand());
                    Assert.That(badRes.Succeeded, Is.False);
                    var okRes = session.Submit(GameCommandDto.FromCommand(deployCmd).ToCommand());
                    Assert.That(okRes.Succeeded, Is.True, okRes.Validation?.Reason);

                    // 调遣刚部署的影响力应因行动力耗尽而失败，验证拒绝路径一致
                    var deployedInf = session.State.Map.Influences.LastOrDefault(x => x.PlayerId == curPlayer);
                    if (deployedInf != null)
                    {
                        string stableInfId = YC.Domain.Influence.InfluenceIdentity.GetStableId(session.State, deployedInf);
                        var moveTargets = influenceService.GetLegalMovementSlotIds(session.State, stableInfId);
                        foreach (var t in moveTargets)
                        {
                            if (!string.Equals(t, deployedInf.SlotId, StringComparison.Ordinal))
                            {
                                var secondRes = session.Submit(new GameCommand
                                {
                                    CommandId = "parity-dispatch-after-budget",
                                    Kind = GameCommandKind.DispatchInfluence,
                                    PlayerId = curPlayer,
                                    SourceId = stableInfId,
                                    TargetId = t
                                });
                                Assert.That(secondRes.Succeeded, Is.False);
                                break;
                            }
                        }
                    }
                    return RuleStateDigestService.Compute(session.State);
                }
                finally
                {
                    CallSession("ReleaseBackgroundOwner", 601L);
                }
            }

            string RunExplore(bool ownWork)
            {
                var session = CreateActionRoundSession();
                int curPlayer = session.State.CurrentPlayerId;
                var mapQuery = new YC.Domain.Maps.MapQueryService(YC.Domain.Maps.StaticMapDefinitions.Resolve(session.State.MapId));
                var routeService = new YC.Domain.Travel.RouteResourceSelectionService(mapQuery);
                Assert.That(routeService.TryCreateExplorationPreview(session.State, curPlayer, out var expSession, out var expDraft, out _).IsValid, Is.True);
                string targetLoc = null;
                string routeParam = string.Empty;
                string recipientParam = string.Empty;

                // 先尝试免费可达地点，若无则尝试 1 条边疆收费路线
                var baseProj = routeService.Query(session.State, expSession, expDraft, expSession.SelectableLocationUpperBound);
                foreach (var opt in baseProj.LocationOptions ?? Array.Empty<YC.Domain.Travel.RouteSelectionLocationOption>())
                {
                    if (!opt.IsReachableInOriginalDraft) continue;
                    var probe = routeService.Query(session.State, expSession,
                        expDraft.WithSelection(Array.Empty<string>(), new[] { opt.LocationId }, Array.Empty<YC.Domain.Travel.RouteRecipientChoice>()),
                        expSession.SelectableLocationUpperBound);
                    if (probe.Validation.IsValid && probe.Preview != null && probe.Preview.FinalizationValidation.IsValid)
                    {
                        targetLoc = opt.LocationId;
                        break;
                    }
                }
                if (targetLoc == null)
                {
                    foreach (var r in baseProj.RouteOptions ?? Array.Empty<YC.Domain.Travel.RouteSelectionRouteOption>())
                    {
                        if (!r.IsFrontier || !r.CanAffordIfCharged || r.EligibleRecipients.Count == 0) continue;
                        var rec = r.EligibleRecipients[0];
                        var routes = new[] { r.RouteId };
                        var recs = new[] { new YC.Domain.Travel.RouteRecipientChoice(r.RouteId, rec.SubjectKey) };
                        var rProj = routeService.Query(session.State, expSession,
                            expDraft.WithSelection(routes, Array.Empty<string>(), recs), expSession.SelectableLocationUpperBound);
                        foreach (var opt in rProj.LocationOptions ?? Array.Empty<YC.Domain.Travel.RouteSelectionLocationOption>())
                        {
                            if (!opt.IsReachableInOriginalDraft) continue;
                            var probe = routeService.Query(session.State, expSession,
                                expDraft.WithSelection(routes, new[] { opt.LocationId }, recs), expSession.SelectableLocationUpperBound);
                            if (probe.Validation.IsValid && probe.Preview != null && probe.Preview.FinalizationValidation.IsValid)
                            {
                                targetLoc = opt.LocationId;
                                routeParam = r.RouteId;
                                string encodedRec = string.Equals(rec.SubjectKey, "bank", StringComparison.OrdinalIgnoreCase)
                                    ? "-1"
                                    : rec.SubjectKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase)
                                        ? rec.SubjectKey.Substring("player:".Length) : rec.SubjectKey;
                                recipientParam = r.RouteId + "=" + encodedRec;
                                break;
                            }
                        }
                        if (targetLoc != null) break;
                    }
                }
                Assert.That(targetLoc, Is.Not.Null, "未能找到可执行 ExploreLocation 的目标地点。");

                void CallSession(string name, params object[] args) =>
                    typeof(GameSession).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(session, args);

                CallSession("BindBackgroundExecutionWithCommitMode", 602L, curPlayer, ownWork);
                CallSession("ClaimBackgroundOwner", 602L);
                try
                {
                    session.EnableConfirmedRecoveryCapture();
                    var exploreCmd = new GameCommand
                    {
                        CommandId = "parity-explore",
                        Kind = GameCommandKind.ExploreLocation,
                        PlayerId = curPlayer,
                        TargetId = targetLoc
                    };
                    if (!string.IsNullOrEmpty(routeParam))
                        exploreCmd.Parameters[YC.Application.Gameplay.ExploreLocationCommandHandler.RouteIdsParameter] = routeParam;
                    if (!string.IsNullOrEmpty(recipientParam))
                        exploreCmd.Parameters[YC.Application.Gameplay.ExploreLocationCommandHandler.PaymentRecipientsParameter] = recipientParam;
                    var exploreRes = session.Submit(exploreCmd);
                    Assert.That(exploreRes.Succeeded, Is.True, exploreRes.Validation?.Reason);
                    var openReq = session.State.EffectRuntime.InteractionRequests.FindLast(r => r.Status == "open");
                    if (openReq != null)
                    {
                        var ans = DeterministicSimulationCoordinatorTests.CreateCurrentAnswer(session, openReq.AnsweringPlayerId, "parity-exp-evt");
                        Assert.That(session.Submit(ans).Succeeded, Is.True);
                    }
                    return RuleStateDigestService.Compute(session.State);
                }
                finally
                {
                    CallSession("ReleaseBackgroundOwner", 602L);
                }
            }

            Assert.That(RunDeployAndBadDispatch(true), Is.EqualTo(RunDeployAndBadDispatch(false)));
            Assert.That(RunExplore(true), Is.EqualTo(RunExplore(false)));
        }

        private static int CreateSessionStateCheck(GameState _, GameState state) => state.Players[0].Score;
    }
}
