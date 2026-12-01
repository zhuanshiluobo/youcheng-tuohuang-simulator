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
        [Test]
        public void CeobeDiceGrantsBudgetBeforeTransferringTheCard()
        {
            var state = State(); diceFace = 5; StartCard(state, "ceobe", "tactic");
            var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
            Assert.That(YC.Domain.Effects.ItemTransferEffectExecutor.Text(action.NormalizedResult, "outcome"), Is.EqualTo("completed"));
            Assert.That(YC.Domain.Effects.ItemTransferEffectExecutor.Value(action.NormalizedResult, "executed").BooleanValue, Is.False);
            Assert.That(Open(state).PromptKey, Is.EqualTo("core:interaction.ceobe.transfer.choose"));
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(2));
            state = Restore(state); Answer(state, "2");
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(2));
            Assert.That(state.FindPlayer(1).CompletedMainActionsThisTurn, Is.Zero);
        }
        [TestCase(false)][TestCase(true)]
        public void CeobeStrategyGrantsNonSpecialBudgetOnlyAfterPayment(bool accept)
        {
            var state = State(); DockFixtureCity(state, 1); StartCard(state, "ceobe", "strategy");
            Assert.That(Open(state).CandidateIds, Does.Contain("continue"));
            Answer(state, accept ? "continue" : "decline");
            if (accept)
            {
                Assert.That(state.FindPlayer(1).Resources.OriginiumShard, Is.EqualTo(19));
                var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
                Assert.That(action.Status, Is.EqualTo(EffectNodeStatus.Completed));
                Assert.That(Open(state), Is.Null);
                Assert.That(state.FindPlayer(1).RestrictedMainActionsThisTurn, Is.EqualTo(1));
                Assert.That(state.FindPlayer(1).MainActionBudgetBatches.Last().AllowedActionTypes,
                    Is.EquivalentTo(new[] { "deploy", "dispatch", "explore", "move_city", "build" }));
            }
            else
            {
                Drain(state); Assert.That(state.FindPlayer(1).Resources.OriginiumShard, Is.EqualTo(20));
                Assert.That(state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction), Is.False);
            }
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(accept ? 2 : 1));
            Assert.That(state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions), Is.False);
            state = Restore(state); Assert.That(state.FindPlayer(1).Resources.OriginiumShard, Is.EqualTo(accept ? 19 : 20));
        }
        [TestCase(5)][TestCase(6)]
        public void CeobeDiceRecipientChoiceSurvivesRecoveryWithoutGrantingTwice(int face)
        {
            diceFace = face; var state = State(); DockFixtureCity(state, 1); StartCard(state, "ceobe", "tactic");
            var action = state.EffectRuntime.EffectNodes.Single(n => n.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction);
            Assert.That(Open(state).PromptKey, Is.EqualTo("core:interaction.ceobe.transfer.choose"));
            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == action.EffectId).Status, Is.EqualTo(EffectNodeStatus.Completed));
            state = Restore(state);
            Assert.That(state.EffectRuntime.InteractionRequests.Count(q => q.Status == "open" && q.PromptKey == "core:interaction.ceobe.transfer.choose"), Is.EqualTo(1));
            Assert.That(state.EffectRuntime.RuleEvents.Count(e => e.EventType == "EffectCompleted" && e.SourceEffectId == action.EffectId), Is.EqualTo(1));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(2));
            Assert.That(state.EffectRuntime.EffectNodes.Any(n => n.EffectTypeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions), Is.False);
            Answer(state, "2");
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(2));
            state = Restore(state);
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(2));
        }

        [Test]
        public void CeobeDoubleUseResolvesBothModesBeforeReturningThreeBudgetsToMainWindow()
        {
            var state = State(); diceFace = 5; var card = Card(state, "ceobe");
            Run(state, MoveSpec(1, new[] { card.ItemId }, card.ZoneId, FindZone(state, "hand", 1).ZoneId, "unordered", 1, "core.character_card_transfer"));
            Run(state, EffectSpec.Create(YC.Domain.Cards.CharacterCoverEffectExecutor.EffectTypeId, playerId: 1));
            Answer(state, card.ItemId);
            string root = Run(state, YC.Domain.Cards.CharacterLifecycleService.CreateUseSpec(1, card.ItemId, "both", "strategy-first")).EffectId;
            Assert.That(Open(state).CandidateIds, Does.Contain("continue"));
            Answer(state, "continue");
            Assert.That(state.FindPlayer(1).Resources.OriginiumShard, Is.EqualTo(19));
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(3));
            Assert.That(state.FindPlayer(1).RestrictedMainActionsThisTurn, Is.EqualTo(1));
            Assert.That(new YC.Domain.Rules.MainActionBudgetService().ValidateCanSpendSpecial(state, 1).IsValid, Is.True);
            Assert.That(Open(state).PromptKey, Is.EqualTo("core:interaction.ceobe.transfer.choose"));
            Assert.That(state.EffectRuntime.InteractionRequests.Any(q => q.Status == "open" &&
                q.Presentation?.Prompt?.Key == "core:interaction.main_action.choose"), Is.False);
            Answer(state, "2");
            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == root).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(state.CharacterUses.Last().CompletedModes, Is.EquivalentTo(new[] { "strategy", "tactic" }));
            Assert.That(state.FindPlayer(1).CompletedMainActionsThisTurn, Is.Zero);
            Assert.That(Card(state, "ceobe").ControllerSubject.PlayerId, Is.EqualTo(2));
            state = Restore(state);
            var budget = new YC.Domain.Rules.MainActionBudgetService();
            budget.SpendCompletedMainAction(state, 1, "deploy");
            Assert.That(state.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(2));
            Assert.That(state.FindPlayer(1).RestrictedMainActionsThisTurn, Is.Zero);
            Assert.That(budget.ValidateCanSpendSpecial(state, 1).IsValid, Is.True);
        }

        [Test]
        public void CeobeDoubleUseInMainlineAllowsNormalDeployAndSpendsRestrictedBudget()
        {
            // 隔离夹具预置手牌与主链停点；后续通过真实命令和结算处理器，不计正常对局验收。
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
            Assert.That(session.State.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(3));
            Assert.That(session.State.EffectRuntime.InteractionRequests.Last(q => q.Status == "open" && !q.IsInternalMainlineInteraction()).PromptKey,
                Is.EqualTo("core:interaction.ceobe.transfer.choose"));
            SubmitAnswer("2");
            Assert.That(session.State.EffectRuntime.ActiveMainNodeId, Is.EqualTo(window));
            Assert.That(session.State.CharacterUses.Last().CompletedModes, Is.EquivalentTo(new[] { "strategy", "tactic" }));
            Assert.That(session.State.HasPendingChoice(), Is.False);
            string target = influence.GetLegalPlacementSlotIds(session.State, 1).First();
            var deployed = session.Submit(new GameCommand { Kind = GameCommandKind.DeployInfluence, PlayerId = 1,
                TargetId = target, CommandId = "ceobe.extra.deploy" });
            Assert.That(deployed.Succeeded, Is.True, deployed.Validation?.Reason);
            Assert.That(session.State.EffectRuntime.ActiveMainNodeId, Is.EqualTo(window));
            Assert.That(session.State.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(2));
            Assert.That(session.State.FindPlayer(1).RestrictedMainActionsThisTurn, Is.Zero);
            Assert.That(new MainActionBudgetService().ValidateCanSpendSpecial(session.State, 1).IsValid, Is.True);
        }
    }
}
