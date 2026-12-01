using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using YC.Application.Sessions;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Application.Interactions;
using YC.Domain.Commands;
using YC.Domain.Effects;
#if !YC_CONFIRMATION_OFFLINE
using NUnit.Framework;
#endif

namespace YC.Tests.EditMode
{
    // 只验证原窗口协议的明确yield/Ready/确认，不是正常界面或R6命令重放。
    public sealed class WindowConfirmationValidationTests
    {
        internal static Action<object> Observation;
        private static void Require(bool value, string reason) { if (!value) throw new InvalidOperationException(reason); }
        private sealed class Fixture
        {
            internal GameSession Session;
            internal WindowLocalExecution Stream;
            internal WindowExecutionSeal Seal;
        }
        private static Fixture Create(bool executeOne = false) => CreateStream(executeOne, true);

        private static GameSession CreateActionSession(bool pendingAnswer)
        {
            var state = new GameState { GameId = "r26-confirmation-unit", ContentPackHash = "r26-content", Phase = GamePhase.ActionRound1,
                Round = 1, CurrentPlayerId = 1, StartPlayerId = 1, UseSeatTurnOrder = true, LaunchPlayerOrder = new List<int> { 1, 2, 3 }, MapId = StaticMapDefinitions.FourPlayerMapId };
            for (int player = 1; player <= 3; player++) state.Players.Add(new PlayerState { PlayerId = player });
            state.RuleConfiguration = new GameRuleConfiguration { MapId = state.MapId, PlayerCount = 3, ContentPackHash = state.ContentPackHash };
            var registry = new EffectRegistry(); var round = new RoundExecutionService(registry);
            Require(round.PrepareActionWindowForSmoke(state, 1).IsValid, "隔离主窗未建立");
            if (pendingAnswer)
            {
                registry.Register(new EffectRegistration("test.r26.confirmation.input", context => context.GetLatestInteractionAnswer() != null
                    ? EffectStepResult.Completed() : EffectStepResult.Continue("awaiting").AddInteraction(new EffectInteractionSpec {
                        InteractionTypeId = "test.r26.confirmation.answer", AnsweringPlayerId = 1, AnswerSchema = "boolean_accept" }), EffectExecutorKind.IntrinsicFlow));
                var executor = round.CreateCommandExecutor(state);
                Require(executor.TryCreatePlayerActionEffect(1, EffectSpec.Create("test.r26.confirmation.input", playerId: 1), "1", "test.r26", out _), "原行动效果未建立");
                Require(!executor.RunUntilQuiescent().Faulted, "原请求未产生");
            }
            var session = new GameSession(state);
            session.RegisterHandler(new AnswerInteractionCommandHandler(registry, round));
            return session;
        }

        private static Fixture CreateStream(bool executeOne, bool sealStream)
        {
            var session = CreateActionSession(executeOne);
            var state = session.State;
            var options = DeterministicSimulationSessionOptions.CreateInitial(true, 1, session, new[] { 1, 2, 3 });
            var host = new DeterministicSimulationCoordinator(session, options); WindowExecutionGrant grant = null;
            host.WindowPermitProduced += permit => {
                var root = OperationWindowService.ReadOpenWindows(session.State).Single(w => w.WindowKind == RoundMainlineNodeTypeIds.PlayerActionWindow);
                grant = WindowExecutionCodec.CreateGrant(session, options, permit, 1, root.OperationWindowId, 1, 1);
            };
            host.Begin(); var boundary = host.ReadBoundary(0); Require(boundary != null, "真实边界未生成");
            foreach (int player in new[] { 2, 3 })
            {
                var replicaSession = new GameSession(GameStateCloneService.DeepClone(state));
                var replica = new DeterministicSimulationCoordinator(replicaSession, DeterministicSimulationSessionOptions.CreateInitial(false, player, replicaSession, new[] { 1, 2, 3 }));
                replica.Begin(); Require(replica.ReceiveBoundary(boundary), "副本边界不一致");
                Require(host.ReceiveWindowReady(player, new SimulationWindowReadyDto { GameId = boundary.GameId, SimulationEpoch = 1, MembershipVersion = 1,
                    PlayerId = player, ReplicaId = DeterministicSimulationSessionOptions.ReplicaIdForPlayer(player), Boundary = replica.ReadBoundary(0) }), "副本Ready未接纳");
            }
            Require(grant != null, "未获正式原许可");
            var sequencer = (OrderedCommandSequencer)typeof(DeterministicSimulationCoordinator).GetField("sequencer", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(host);
            var stream = new WindowLocalExecution(session, grant, 1, true, sequencer, retainStandaloneCheckpoint: false);
            if (executeOne)
            {
                var request = session.State.EffectRuntime.InteractionRequests.Single(r => r.Status == "open" && r.InteractionTypeId == "test.r26.confirmation.answer");
                var command = new GameCommand { CommandId = "r26-original-unit-answer", PlayerId = 1, Kind = GameCommandKind.AnswerInteraction };
                command.Parameters["interactionId"] = request.GetStableInteractionId(); command.Parameters["expectedRevision"] = session.State.EffectRuntime.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
                command.Parameters["answerValue"] = "true";
                var result = stream.ExecuteLocal(command);
                Require(result.Status == "applied_locally" && result.RuleResult.Succeeded && stream.ActualRuleExecutions == 1 && stream.Tail == 1, "正式原规则答案没有执行一次");
            }
            return new Fixture { Session = session, Stream = stream, Seal = sealStream ? stream.Seal(true) : null };
        }

#if !YC_CONFIRMATION_OFFLINE
        [Test]
#endif
        public void LatePermitCanConfirmHistoryButOnlyTheCurrentStateCanGrantExecution()
        {
            var seats = new[] { 1, 2, 3 };
            var sessions = seats.Select(_ => CreateActionSession(true)).ToArray();
            var nodes = seats.Select((seat, i) => new DeterministicSimulationCoordinator(sessions[i],
                DeterministicSimulationSessionOptions.CreateInitial(i == 0, seat, sessions[i], seats))).ToArray();
            var host = nodes[0];
            var ready = new List<SimulationWindowReadyDto>();
            var grants = new List<WindowExecutionGrant>();
            var permits = new List<long>();
            var ordered = new List<OrderedOperationCommandDto>();
            foreach (var node in nodes) node.ConfigureWindowExecution(WindowExecutionGrant.Version);
            foreach (var peer in nodes.Skip(1)) peer.WindowReadyProduced += ready.Add;
            host.WindowExecutionGranted += grants.Add;
            host.OrderedCommandProduced += ordered.Add;
            host.WindowPermitProduced += permit =>
            {
                long fence = permit.Boundary.GlobalFenceSequence;
                permits.Add(fence);
                foreach (var peer in nodes.Skip(1)) Require(peer.ReceiveWindowPermit(permit), "副本未接受原边界许可");
                if (fence != 0) return;
                // 在已许可的窗口内执行真实回答。待旧边界尝试发 grant 时，房主已推进一条。
                var state = sessions[0].State;
                var request = state.EffectRuntime.InteractionRequests.Single(r => r.Status == "open" && r.InteractionTypeId == "test.r26.confirmation.answer");
                var command = new GameCommand { CommandId = "late-permit-answer", PlayerId = 1, Kind = GameCommandKind.AnswerInteraction };
                command.Parameters["interactionId"] = request.GetStableInteractionId();
                command.Parameters["expectedRevision"] = state.EffectRuntime.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
                command.Parameters["answerValue"] = "true";
                Require(host.TryCreateLocalProposal(command, out var proposal, out var invalid), invalid?.Reason);
                var admitted = host.AdmitProposal(1, proposal);
                Require(admitted.Status == OperationAdmissionStatus.Accepted, admitted.Reason);
                host.ReceiveProposalResult(admitted);
                host.Pump(1);
            };
            foreach (var node in nodes) node.Begin();
            foreach (var initial in ready.Where(r => r.Boundary.GlobalFenceSequence == 0).ToArray())
                host.ReceiveWindowReady(initial.PlayerId, initial);
            Require(host.LastAppliedSequence == 1 && host.IsBoundaryPermitted(0) && !host.IsStopped,
                "较早的合法许可在房主推进后触发了停止：" + host.LastFault?.Diagnostic);
            Require(permits.SequenceEqual(new long[] { 0 }) && grants.Count == 0, "过期许可创建了独占流");
            foreach (var peer in nodes.Skip(1))
            {
                peer.ReceiveOrdered(ordered.Single());
                peer.Pump(1);
                Require(peer.ReceiveBoundary(host.ReadBoundary(1)), "当前边界与副本不一致：" + peer.LastFault?.Diagnostic);
            }
            foreach (var current in ready.Where(r => r.Boundary.GlobalFenceSequence == 1).ToArray())
                host.ReceiveWindowReady(current.PlayerId, current);
            Require(host.IsBoundaryPermitted(1) && permits.SequenceEqual(new long[] { 0, 1 }) &&
                grants.Count == 1 && grants[0].BaseGlobalSequence == 1, "当前已确认边界未得到唯一独占授权");
            foreach (var peer in nodes.Skip(1)) peer.ReceiveWindowExecutionGrant(grants.Single());
            Require(nodes.All(n => !n.IsStopped), "当前独占授权未被所有副本接受");
        }

#if (UNITY_EDITOR || ENABLE_IL2CPP) && !YC_CONFIRMATION_OFFLINE
        [Test]
        public void FreshLocalSealProducesTheSameReadyAndOldSealRevalidatesChangedState()
        {
            var reference = CreateStream(true, false);
            int referenceBefore = reference.Stream.FullRuleDigestComputations;
            var referenceSeal = reference.Stream.Seal(true);
            var referenceReady = reference.Stream.BuildReady(referenceSeal);
            Require(referenceReady != null && reference.Stream.FullRuleDigestComputations == referenceBefore + 2,
                "独立的封口和 Ready 应分别核对本地状态");

            var local = CreateStream(true, false);
            var publish = typeof(WindowLocalExecution).GetMethod("SealForLocalReady", BindingFlags.Instance | BindingFlags.NonPublic);
            var args = new object[] { null, true };
            int before = local.Stream.FullRuleDigestComputations;
            var seal = (WindowExecutionSeal)publish.Invoke(local.Stream, args);
            var ready = (WindowExecutionSeal)args[0];
            Require(ready != null && !ReferenceEquals(seal, ready) && seal.SealDigest == referenceSeal.SealDigest &&
                ready.SealDigest == referenceReady.SealDigest && ready.RuleDigest == referenceReady.RuleDigest &&
                local.Stream.FullRuleDigestComputations == before + 1, "首次本地封口与 Ready 的事实或摘要次数不符");

            // 同序号、同封口对象，后一次调用仍须检测其间的本地状态变化。
            local.Session.State.FindPlayer(1).Score++;
            args[0] = null;
            var previous = (WindowExecutionSeal)publish.Invoke(local.Stream, args);
            Require(args[0] == null && local.Stream.BuildReady(previous) == null &&
                local.Stream.IsStopped && local.Stream.FirstFault == "boundary_digest_conflict",
                "旧封口被当成本次完整本地校验");

            var observed = CreateStream(false, false);
            using (GameStateCloneService.BeginTimingScope((phase, ticks) =>
            {
                if (phase == "rule.digest") observed.Session.State.FindPlayer(1).Score++;
            }))
            {
                args[0] = null;
                var captured = (WindowExecutionSeal)publish.Invoke(observed.Stream, args);
                Require(args[0] == null && observed.Stream.BuildReady(captured) == null && observed.Stream.IsStopped,
                    "诊断回调改变规则状态后仍沿用封口时的校验");
            }
        }
#endif
        private static void ReadyAll(Fixture fixture)
        { foreach (int player in new[] { 1, 2, 3 }) Require(fixture.Stream.ReceiveReady(player, fixture.Seal), "原正确Ready被拒绝"); }

#if !YC_CONFIRMATION_OFFLINE
        [Test]
#endif
        public void EligibleConfirmationValidatesCurrentStateOnceAndKeepsExactSeal()
        {
            var fixture = Create(true); ReadyAll(fixture); int before = fixture.Stream.FullRuleDigestComputations;
            string stateBefore = RuleStateDigestService.Compute(fixture.Session.State);
            var result = fixture.Stream.TryConfirm(); int calls = fixture.Stream.FullRuleDigestComputations - before;
            string stateAfter = RuleStateDigestService.Compute(fixture.Session.State);
            Require(result != null && fixture.Stream.HasConfirmedSeal && !fixture.Stream.IsStopped, "原全部Ready后未确认");
            Require(result.Seal.SealDigest == fixture.Seal.SealDigest && result.ReadyReplicaIds.SequenceEqual(new[] { "player.1", "player.2", "player.3" }) && stateBefore == stateAfter,
                "确认改变原封口/副本集合/规则图");
            Require(fixture.Stream.ConfirmedGlobalSequence == 1 && fixture.Stream.ActualRuleExecutions == 1, "确认丢失原规则尾号或重新执行");
            Observation?.Invoke(new { Case = "eligible", DigestCalls = calls, SealDigest = result.Seal.SealDigest, StateDigest = stateAfter, Confirmed = fixture.Stream.HasConfirmedSeal,
                fixture.Stream.ConfirmedGlobalSequence, fixture.Stream.ActualRuleExecutions });
            Require(calls == 1, "全部Ready后的同次确认重复完整规则摘要：" + calls);
        }

#if !YC_CONFIRMATION_OFFLINE
        [Test]
#endif
        public void MissingOrForeignReadyStillWaitsAndStillDetectsLocalCorruption()
        {
            var fixture = Create(); Require(!fixture.Stream.ReceiveReady(4, fixture.Seal), "接纳非规定副本");
            Require(fixture.Stream.ReceiveReady(1, fixture.Seal), "本人Ready失败"); int before = fixture.Stream.FullRuleDigestComputations;
            Require(fixture.Stream.TryConfirm() == null && !fixture.Stream.HasConfirmedSeal && !fixture.Stream.IsStopped, "缺副本时提前确认");
            Require(fixture.Stream.FullRuleDigestComputations == before + 1, "等待期间原本地校验被移除");
            // 有意破坏隔离状态作负例，不能计作正常合法推进。
            fixture.Session.State.FindPlayer(1).Score++;
            Require(fixture.Stream.TryConfirm() == null && fixture.Stream.IsStopped && fixture.Stream.FirstFault == "boundary_digest_conflict", "等待期间未保留本地损坏检测");
            Observation?.Invoke(new { Case = "waiting_corruption", Fault = fixture.Stream.FirstFault, Confirmed = fixture.Stream.HasConfirmedSeal });
        }

#if !YC_CONFIRMATION_OFFLINE
        [Test]
#endif
        public void FullReadinessStillRejectsChangedStateAndConflictingSeal()
        {
            var fixture = Create(); ReadyAll(fixture); fixture.Session.State.FindPlayer(1).Score++;
            Require(fixture.Stream.TryConfirm() == null && fixture.Stream.IsStopped && fixture.Stream.FirstFault == "boundary_digest_conflict" && !fixture.Stream.HasConfirmedSeal,
                "全部Ready后跳过最终状态校验");
            var conflict = Create(); var wrong = WindowExecutionCodec.Copy(conflict.Seal); wrong.RuleDigest = new string('0', 64); wrong.SealDigest = WindowExecutionCodec.SealDigest(wrong);
            Require(!conflict.Stream.ReceiveReady(2, wrong) && conflict.Stream.IsStopped && conflict.Stream.FirstFault == "ready_digest_conflict", "错误封口被接纳");
            Observation?.Invoke(new { Case = "eligible_corruption", Fault = fixture.Stream.FirstFault, ConflictingSealFault = conflict.Stream.FirstFault, Confirmed = fixture.Stream.HasConfirmedSeal });
        }
    }
}
