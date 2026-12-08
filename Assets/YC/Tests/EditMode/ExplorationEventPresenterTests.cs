using System.Collections.Generic;
using NUnit.Framework;
using YC.Application.Gameplay;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Events;
using YC.Domain.Exploration;
using YC.Domain.Influence;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.SpecialActions;
using YC.Domain.State;
using YC.Presentation;
using YC.Presentation.Workflows;

namespace YC.Tests.EditMode
{
    public sealed class ExplorationEventPresenterTests
    {
        [Test]
        public void ExploreInteraction_WrapsPresenterWithoutOwningMapInputSideEffects()
        {
            var fixture = CreateFixture();
            var interaction = new ExploreInteraction(fixture.Presenter);
            var routeSelectionStarted = 0;
            fixture.Presenter.BeginRouteSelection = () => routeSelectionStarted++;

            Assert.That(interaction.Id, Is.EqualTo("active.explore"));
            Assert.That(interaction.Priority, Is.EqualTo(InteractionPriority.ActiveAction));
            Assert.That(interaction.IsActive, Is.False);
            Assert.That(interaction.BuildPresentation().IsEmpty, Is.True);

            fixture.Presenter.BeginTargetSelection();
            Assert.That(routeSelectionStarted, Is.EqualTo(1));
            Assert.That(interaction.IsActive, Is.False);

            SetPending(fixture.Context.State, ExploreLocationCommandHandler.ExploreEventChoiceType, "event_green_01");
            fixture.Presenter.ShowPendingChoice();

            Assert.That(interaction.IsActive, Is.True);
            Assert.That(interaction.BuildPresentation().PanelMode, Is.EqualTo(InteractionMode.Busy));
            Assert.That(interaction.BuildPresentation().PromptText, Does.Contain("事件"));
            Assert.That(
                interaction.OnLocationClicked("B"),
                Is.SameAs(InteractionResult.Passthrough));
            interaction.Cancel();

            Assert.That(fixture.Presenter.IsActive, Is.False);
            Assert.That(interaction.BuildPresentation().IsEmpty, Is.True);
        }

        [Test]
        public void PendingExploreAndMoveCityChoicesBuildResolveCommands()
        {
            var fixture = CreateFixture();
            SetPending(fixture.Context.State, ExploreLocationCommandHandler.ExploreEventChoiceType, "event_green_01");
            fixture.Presenter.ShowPendingChoice();
            Assert.That(fixture.Presenter.Mode, Is.EqualTo(InteractionMode.Busy));
            Assert.That(fixture.Presenter.IsChoosingEventOption, Is.True);
            fixture.View.EventOptions.SelectChoice(0);
            Assert.That(fixture.Commands.LastCommand.Kind, Is.EqualTo(GameCommandKind.ResolvePendingChoice));
            Assert.That(fixture.Commands.LastCommand.OptionIds, Is.EqualTo(new[] { "0" }));

            fixture.Commands.LastCommand = null;
            SetPending(fixture.Context.State, MoveCityCommandHandler.MoveCityEventChoiceType, "event_green_01");
            fixture.Context.State.PendingSpecialAction = new PendingSpecialActionState
            {
                SessionId = "special-session",
                PlayerId = 1,
                SpecialActionId = SpecialActionDatabase.EfficientMobileManagementSystem,
                DeclarationMarkerId = "marker",
                Step = SpecialActionPendingSteps.AwaitMoveEvent,
                RemainingRepetitions = 1
            };
            fixture.Presenter.ShowPendingChoice();
            fixture.View.EventOptions.SelectChoice(1);
            Assert.That(fixture.Commands.LastCommand.Kind, Is.EqualTo(GameCommandKind.ResolvePendingChoice));
            Assert.That(fixture.Commands.LastCommand.TargetId, Is.EqualTo("B"));
            Assert.That(
                fixture.Commands.LastCommand.Parameters[UseSpecialActionCommandHandler.SessionIdParameter],
                Is.EqualTo("special-session"));
        }

        [Test]
        public void OneInfluenceTargetIsValidatedAndEncoded()
        {
            var fixture = CreateFixture();
            SetPending(fixture.Context.State, ExploreLocationCommandHandler.ExploreEventChoiceType, "event_red_01");
            fixture.Presenter.ShowPendingChoice();
            Assert.That(fixture.Presenter.IsChoosingEventOption, Is.True);

            fixture.View.EventOptions.SelectChoice(2);
            Assert.That(fixture.Presenter.IsChoosingEventOption, Is.False);
            Assert.That(fixture.Presenter.IsSelectingInfluenceTarget, Is.True);
            var slotId = fixture.View.FirstHighlightedSlot();
            Assert.That(slotId, Is.Not.Empty);
            fixture.Presenter.SelectInfluenceSlot(slotId);
            Assert.That(fixture.Presenter.SelectedInfluenceSlotIds, Is.Empty);
            fixture.Presenter.SelectInfluenceSlot(slotId);

            Assert.That(
                fixture.Commands.LastCommand.Parameters[ExploreLocationCommandHandler.EventInfluenceSlotIdsParameter],
                Is.EqualTo(slotId));
        }

        [Test]
        public void DuplicateInfluenceSlotIsRejectedWhilePendingSubmission()
        {
            var fixture = CreateFixture();
            SetPending(fixture.Context.State, ExploreLocationCommandHandler.ExploreEventChoiceType, "event_yellow_04");
            fixture.Presenter.ShowPendingChoice();
            Assert.That(fixture.Presenter.IsChoosingEventOption, Is.True);
            fixture.Presenter.SelectEventChoice(0);
            Assert.That(fixture.Presenter.IsSelectingInfluenceTarget, Is.True);

            var first = fixture.View.FirstHighlightedSlot();
            Assert.That(first, Is.Not.Empty);
            fixture.Presenter.SelectInfluenceSlot(first);
            fixture.Presenter.SelectInfluenceSlot(first);
            Assert.That(fixture.Presenter.SelectedInfluenceSlotIds.Count, Is.EqualTo(1));
            fixture.Presenter.SelectInfluenceSlot(first);
            Assert.That(fixture.View.Prompt, Does.Contain("重复"));

            var encoded = fixture.Commands.LastCommand.Parameters[
                ExploreLocationCommandHandler.EventInfluenceSlotIdsParameter];
            Assert.That(encoded, Is.EqualTo(first));
        }

        [Test]
        public void InvalidSlotAndSameFrameInputDoNotAdvanceSelection()
        {
            var fixture = CreateFixture();
            SetPending(fixture.Context.State, ExploreLocationCommandHandler.ExploreEventChoiceType, "event_yellow_04");
            fixture.Presenter.ShowPendingChoice();
            fixture.View.EventOptions.SelectChoice(0);
            fixture.Presenter.SelectInfluenceSlot("unknown", 10);
            Assert.That(fixture.Presenter.SelectedInfluenceSlotIds, Is.Empty);

            var first = fixture.View.FirstHighlightedSlot();
            fixture.Presenter.SelectInfluenceSlot(first, 11);
            var second = fixture.View.FirstHighlightedSlot();
            fixture.Presenter.SelectInfluenceSlot(second, 11);
            Assert.That(fixture.Presenter.SelectedInfluenceSlotIds, Is.Empty);
            fixture.Presenter.SelectInfluenceSlot(first, 12);
            Assert.That(fixture.Presenter.SelectedInfluenceSlotIds.Count, Is.EqualTo(1));
        }

        [Test]
        public void CancelClearsEveryTemporarySelectionAndView()
        {
            var fixture = CreateFixture();
            SetPending(fixture.Context.State, ExploreLocationCommandHandler.ExploreEventChoiceType, "event_yellow_04");
            fixture.Presenter.ShowPendingChoice();
            fixture.View.EventOptions.SelectChoice(0);

            fixture.Presenter.Cancel();

            Assert.That(fixture.Presenter.SelectedInfluenceSlotIds, Is.Empty);
            Assert.That(fixture.Presenter.Mode, Is.EqualTo(InteractionMode.ChooseAction));
            Assert.That(fixture.Presenter.IsChoosingEventOption, Is.False);
            Assert.That(fixture.Presenter.IsSelectingInfluenceTarget, Is.False);
            Assert.That(fixture.Presenter.CurrentPrompt, Is.Empty);
            Assert.That(fixture.View.Highlights, Is.Empty);
            Assert.That(fixture.View.HideCount, Is.GreaterThan(0));
        }

        private static Fixture CreateFixture()
        {
            var map = new GameMapDefinition
            {
                MapId = "exploration-presenter",
                Locations =
                {
                    new MapLocationDefinition { LocationId = "A", CanDockCity = true, InfluenceSlotCount = 5 },
                    new MapLocationDefinition { LocationId = "B", InfluenceSlotCount = 5 },
                    new MapLocationDefinition { LocationId = "C", InfluenceSlotCount = 5 }
                },
                Routes =
                {
                    new MapRouteDefinition
                    {
                        RouteId = "R1", FromLocationId = "A", ToLocationId = "B", InfluenceSlotCount = 2
                    },
                    new MapRouteDefinition
                    {
                        RouteId = "R2", FromLocationId = "B", ToLocationId = "C", InfluenceSlotCount = 2
                    }
                }
            };
            return BuildFixture(map, CreateState());
        }

        private static Fixture BuildFixture(GameMapDefinition map, GameState state)
        {
            var query = new MapQueryService(map);
            var context = new FakeContext { State = state };
            var commands = new FakeCommandPort { NextResult = Success(false) };
            var view = new FakeView();
            return new Fixture
            {
                Context = context,
                Commands = commands,
                View = view,
                Presenter = new ExplorationEventPresenter(
                    context,
                    commands,
                    view,
                    query,
                    new ExplorationService(query),
                    new InfluenceService(query))
            };
        }

        private static GameState CreateState()
        {
            return new GameState
            {
                Phase = GamePhase.ActionRound1,
                CurrentPlayerId = 1,
                Players =
                {
                    new PlayerState
                    {
                        PlayerId = 1,
                        CityLocationId = "A",
                        InfluenceSupply = 10,
                        Resources = { GoldVoucher = 30 }
                    },
                    new PlayerState { PlayerId = 2 },
                    new PlayerState { PlayerId = 3 }
                },
                Decks =
                {
                    EventDeckGreen = { "event_green_01" },
                    EventDeckYellow = { "event_yellow_04" },
                    EventDeckRed = { "event_red_01" }
                },
                Map = { OpenLocationIds = { "A" } }
            };
        }

        private static void SetPending(GameState state, string choiceType, string cardId)
        {
            state.PendingCardSession = null;
            state.PendingChoice = new PendingChoiceState
            {
                ChoiceId = "choice",
                PlayerId = 1,
                ChoiceType = choiceType,
                CardId = cardId,
                TargetId = "B",
                OptionIds = { "0", "1", "2" }
            };
        }

        private static WorkflowSubmissionResult Success(bool appliedLocally)
        {
            return new WorkflowSubmissionResult(
                CommandResult.SuccessResult(new List<GameEvent>(), "ok"),
                appliedLocally);
        }

        private sealed class Fixture
        {
            public FakeContext Context;
            public FakeCommandPort Commands;
            public FakeView View;
            public ExplorationEventPresenter Presenter;
        }

        private sealed class FakeContext : IGameplayContext
        {
            public GameState State;
            public GameState CurrentState { get { return State; } }
            public int LocalPlayerId { get { return 1; } }
        }

        private sealed class FakeCommandPort : IGameCommandPort
        {
            public GameCommand LastCommand;
            public WorkflowSubmissionResult NextResult;
            public WorkflowSubmissionResult Submit(GameCommand command)
            {
                LastCommand = command;
                return NextResult;
            }
        }

        private sealed class FakeView : IExplorationEventView
        {
            public readonly List<WorkflowHighlight> Highlights = new List<WorkflowHighlight>();
            public string Prompt = string.Empty;
            public EventCardOptionsViewModel EventOptions;
            public int HideCount;
            public InteractionMode Mode;

            public void SetInteractionMode(InteractionMode mode) { Mode = mode; }
            public void ShowPrompt(string message) { Prompt = message; }
            public void SetHighlights(IReadOnlyList<WorkflowHighlight> highlights)
            {
                Highlights.Clear();
                if (highlights != null) Highlights.AddRange(highlights);
            }
            public void ClearHighlights() { Highlights.Clear(); }
            public void ShowEventCardOptions(EventCardOptionsViewModel viewModel) { EventOptions = viewModel; }
            public void CollapseEventOptions() { }
            public void HideEventOptions() { HideCount += 1; EventOptions = null; }
            public string GetPlayerDisplayName(int playerId) { return "玩家" + playerId; }
            public void RefreshActionPanel() { }
            public void RefreshResourceAndInfluence() { }
            public void RefreshFromState() { }
            public void CompleteAction(string actionName) { }

            public string FirstHighlightedSlot()
            {
                for (var i = 0; i < Highlights.Count; i++)
                {
                    if (Highlights[i].TargetKind == WorkflowHighlightTargetKind.InfluenceSlot)
                    {
                        return Highlights[i].TargetId;
                    }
                }

                return string.Empty;
            }
        }
    }
}
