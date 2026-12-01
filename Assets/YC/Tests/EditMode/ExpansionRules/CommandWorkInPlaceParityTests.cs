using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using NUnit.Framework;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;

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

        private static int CreateSessionStateCheck(GameState _, GameState state) => state.Players[0].Score;
    }
}
