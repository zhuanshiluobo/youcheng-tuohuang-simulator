using System.Linq;
using NUnit.Framework;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Tests.EditMode.ExpansionRules
{
    public sealed partial class InfectedCharacterEffectsTests
    {
        private void DeclineOpenRequest(GameState state)
        {
            var request = Open(state);
            Assert.That(request, Is.Not.Null);
            var engine = new EffectTreeExecutor(state, registry);
            Assert.That(engine.TrySubmitInteraction(request.GetStableInteractionId(), request.AnsweringPlayerId,
                request.StateRevision, NormalizedValue.CreateBoolean(false), out string reason), Is.True, reason);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);
        }

        [Test]
        public void CeobeDiceExecutesImmediateActionBeforeTransferringTheCard()
        {
            var state = State(); diceFace = 5; DockFixtureCity(state, 1); StartCard(state, "ceobe", "tactic");
            var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
            Assert.That(action.Status, Is.Not.EqualTo(EffectNodeStatus.Completed));
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));

            // 先点进部署取消退回入口，再重新选择部署并完成
            Answer(state, "deploy");
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo("effect.influence.place.target"));
            DeclineOpenRequest(state);
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));

            Answer(state, "deploy");
            Answer(state, Open(state).CandidateIds.First());

            action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
            Assert.That(Text(action.NormalizedResult, "outcome"), Is.EqualTo("completed"));
            Assert.That(Value(action.NormalizedResult, "executed").BooleanValue, Is.True);
            Assert.That(Open(state).PromptKey, Is.EqualTo("core:interaction.ceobe.transfer.choose"));
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            state = Restore(state); Answer(state, "2");
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(2));
            Assert.That(state.FindPlayer(1).CompletedMainActionsThisTurn, Is.Zero);
        }

        [Test]
        public void CeobeDiceDecliningImmediateActionSkipsTransferringTheCard()
        {
            var state = State(); diceFace = 5; DockFixtureCity(state, 1); StartCard(state, "ceobe", "tactic");
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            DeclineOpenRequest(state);

            var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
            Assert.That(Text(action.NormalizedResult, "outcome"), Is.EqualTo("declined"));
            Assert.That(Value(action.NormalizedResult, "executed").BooleanValue, Is.False);
            Assert.That(Open(state), Is.Null);
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
        }

        [TestCase(false)][TestCase(true)]
        public void CeobeStrategyExecutesImmediateNonSpecialActionOnlyAfterPayment(bool accept)
        {
            var state = State(); DockFixtureCity(state, 1); StartCard(state, "ceobe", "strategy");
            Assert.That(Open(state).CandidateIds, Does.Contain("continue"));
            Answer(state, accept ? "continue" : "decline");
            if (accept)
            {
                Assert.That(state.FindPlayer(1).Resources.OriginiumShard, Is.EqualTo(19));
                var entry = Open(state);
                Assert.That(entry, Is.Not.Null);
                Assert.That(entry.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
                Assert.That(entry.CandidateIds, Is.EquivalentTo(new[] { "deploy", "dispatch", "explore", "move_city", "build" }));
                Answer(state, "deploy");
                Answer(state, Open(state).CandidateIds.First());

                var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
                Assert.That(action.Status, Is.EqualTo(EffectNodeStatus.Completed));
                Assert.That(Value(action.NormalizedResult, "executed").BooleanValue, Is.True);
                Assert.That(Open(state), Is.Null);
                Assert.That(state.FindPlayer(1).RestrictedMainActionsThisTurn, Is.Zero);
            }
            else
            {
                Drain(state); Assert.That(state.FindPlayer(1).Resources.OriginiumShard, Is.EqualTo(20));
                Assert.That(state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction), Is.False);
            }
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            Assert.That(state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions), Is.False);
            state = Restore(state); Assert.That(state.FindPlayer(1).Resources.OriginiumShard, Is.EqualTo(accept ? 19 : 20));
        }

        [TestCase(5)][TestCase(6)]
        public void CeobeDiceRecipientChoiceSurvivesRecoveryWithoutReexecutingImmediateAction(int face)
        {
            diceFace = face; var state = State(); DockFixtureCity(state, 1); StartCard(state, "ceobe", "tactic");
            var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Answer(state, "deploy");
            Answer(state, Open(state).CandidateIds.First());

            Assert.That(Open(state).PromptKey, Is.EqualTo("core:interaction.ceobe.transfer.choose"));
            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == action.EffectId).Status, Is.EqualTo(EffectNodeStatus.Completed));
            state = Restore(state);
            Assert.That(state.EffectRuntime.InteractionRequests.Count(q => q.Status == "open" && q.PromptKey == "core:interaction.ceobe.transfer.choose"), Is.EqualTo(1));
            Assert.That(state.EffectRuntime.RuleEvents.Count(e => e.EventType == "EffectCompleted" && e.SourceEffectId == action.EffectId), Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            Assert.That(state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions), Is.False);
            Answer(state, "2");
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(2));
            state = Restore(state);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
        }

        [Test]
        public void CeobeDoubleUseResolvesBothModesSequentiallyWithImmediateActions()
        {
            var state = State(); diceFace = 5; DockFixtureCity(state, 1); var card = Card(state, "ceobe");
            Run(state, MoveSpec(1, new[] { card.ItemId }, card.ZoneId, FindZone(state, "hand", 1).ZoneId, "unordered", 1, "core.character_card_transfer"));
            Run(state, EffectSpec.Create(YC.Domain.Cards.CharacterCoverEffectExecutor.EffectTypeId, playerId: 1));
            Answer(state, card.ItemId);
            string root = Run(state, YC.Domain.Cards.CharacterLifecycleService.CreateUseSpec(1, card.ItemId, "both", "strategy-first")).EffectId;

            // 先结算策略（付费 -> 即时非特殊主要行动）
            Assert.That(Open(state).CandidateIds, Does.Contain("continue"));
            Answer(state, "continue");
            Assert.That(state.FindPlayer(1).Resources.OriginiumShard, Is.EqualTo(19));
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Assert.That(Open(state).CandidateIds, Is.EquivalentTo(new[] { "deploy", "dispatch", "explore", "move_city", "build" }));
            Answer(state, "deploy");
            Answer(state, Open(state).CandidateIds.First());

            // 策略完成后才进入计谋（掷骰 -> 即时主要行动 -> 交牌）
            Assert.That(Open(state).InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.MainActionEntrySelectionInteraction));
            Answer(state, "deploy");
            Answer(state, Open(state).CandidateIds.First());

            Assert.That(Open(state).PromptKey, Is.EqualTo("core:interaction.ceobe.transfer.choose"));
            Answer(state, "2");
            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == root).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(state.CharacterUses.Last().CompletedModes, Is.EquivalentTo(new[] { "strategy", "tactic" }));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).CompletedMainActionsThisTurn, Is.Zero);
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(2));
            state = Restore(state);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));
        }

        [Test]
        public void CeobeDoubleUseInMainlineCompletesImmediateActionsThenAllowsNormalMainAction()
        {
            var state = State(); diceFace = 5; DockFixtureCity(state, 1); var card = Card(state, "ceobe");
            Run(state, MoveSpec(1, new[] { card.ItemId }, card.ZoneId, FindZone(state, "hand", 1).ZoneId,
                "unordered", 1, "core.character_card_transfer"));
            Run(state, EffectSpec.Create(CharacterCoverEffectExecutor.EffectTypeId, playerId: 1)); Answer(state, card.ItemId);
            var rounds = new RoundExecutionService(registry);
            var prepared = rounds.PrepareActionWindowForSmoke(state, 1);
            Assert.That(prepared.IsValid, Is.True, prepared.Reason);
            string window = state.EffectRuntime.ActiveMainNodeId;
            var influence = new InfluenceService(new MapQueryService(map));
            var session = new GameSession(state);
            session.RegisterHandler(new UseCharacterCardCommandHandler(new CharacterCardService(), registry));
            session.RegisterHandler(new AnswerInteractionCommandHandler(registry, rounds));
            session.RegisterHandler(new DeployInfluenceCommandHandler(influence, new RoundAdvanceService(rounds), registry));
            var begin = new GameCommand { Kind = GameCommandKind.UseCharacterCard, PlayerId = 1, TargetId = card.ItemId, CommandId = "ceobe.double.mainline" };
            begin.Parameters[UseCharacterCardCommandHandler.EffectModeParameter] = UseCharacterCardCommandHandler.Both;
            begin.Parameters[UseCharacterCardCommandHandler.EffectOrderParameter] = UseCharacterCardCommandHandler.StrategyFirst;
            var started = session.Submit(begin);
            Assert.That(started.Succeeded, Is.True, started.Validation?.Reason);

            void SubmitAnswer(string candidate)
            {
                var request = session.State.EffectRuntime.InteractionRequests.Last(q => q.Status == "open" && !q.IsInternalMainlineInteraction());
                var command = EffectInteractionCommands.Answer(InteractionRequestProjector.ProjectForPlayer(request, 1), 1, new[] { candidate });
                var result = session.Submit(command);
                Assert.That(result.Succeeded, Is.True, result.Validation?.Reason);
            }

            SubmitAnswer("continue");
            // 策略即时部署
            SubmitAnswer("deploy");
            SubmitAnswer(session.State.EffectRuntime.InteractionRequests.Last(q => q.Status == "open" && !q.IsInternalMainlineInteraction()).CandidateIds.First());
            // 计谋即时部署
            SubmitAnswer("deploy");
            SubmitAnswer(session.State.EffectRuntime.InteractionRequests.Last(q => q.Status == "open" && !q.IsInternalMainlineInteraction()).CandidateIds.First());
            // 移交刻俄柏
            Assert.That(session.State.EffectRuntime.InteractionRequests.Last(q => q.Status == "open" && !q.IsInternalMainlineInteraction()).PromptKey,
                Is.EqualTo("core:interaction.ceobe.transfer.choose"));
            SubmitAnswer("2");

            Assert.That(session.State.EffectRuntime.ActiveMainNodeId, Is.EqualTo(window));
            Assert.That(session.State.CharacterUses.Last().CompletedModes, Is.EquivalentTo(new[] { "strategy", "tactic" }));
            Assert.That(session.State.HasPendingChoice(), Is.False);
            Assert.That(session.State.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(1));

            string target = influence.GetLegalPlacementSlotIds(session.State, 1).First();
            var deployed = session.Submit(new GameCommand { Kind = GameCommandKind.DeployInfluence, PlayerId = 1,
                TargetId = target, CommandId = "ceobe.extra.deploy" });
            Assert.That(deployed.Succeeded, Is.True, deployed.Validation?.Reason);
            Assert.That(session.State.FindPlayer(1).RemainingMainActionsThisTurn, Is.Zero);
            Assert.That(session.State.FindPlayer(1).CompletedMainActionsThisTurn, Is.EqualTo(1));
        }
    }
}
