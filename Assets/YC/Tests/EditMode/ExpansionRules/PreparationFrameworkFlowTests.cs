using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YC.Application.Sessions;
using YC.Application.Interactions;
using YC.Application.Gameplay;
using YC.Domain.Effects;
using YC.Domain.Commands;
using YC.Domain.Enterprises;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;
using YC.Infrastructure.Multiplayer;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Tests.EditMode.ExpansionRules
{
    /// <summary>真实实体和效果树的隔离夹具；不代替从菜单进入的完整游戏验收。</summary>
    public sealed class PreparationFrameworkFlowTests
    {
       private const string StepHandler = "fixture.preparation", Choice = "fixture.preparation.choice";
        private sealed class WindowFixtureHandler : IGameCommandHandler
        {
            public bool CanHandle(GameCommand command) => command?.Kind == GameCommandKind.PreparePaymentDraft;
            public CommandResult Handle(GameState state, GameCommand command) =>
                CommandResult.SuccessResult(new List<YC.Domain.Events.GameEvent>(), "隔离窗口夹具");
        }
        private static PreparationStepDeclaration Step(string id) => new PreparationStepDeclaration { StepId = id,
            SourcePackId = "fixture.pack", SourcePackVersion = "1.0.0", Kind = "builtin", HandlerId = StepHandler,
            HandlerVersion = "1.0.0", Execution = "once" };

        private static GameState State(out EffectRegistry registry, List<string> calls, bool requireFixed = false, bool departmentWithWaitingUpgrade = false, bool withOperators = false)
        {
            var config = new GameRuleConfiguration { MapId = StaticMapDefinitions.FourPlayerMapId, PlayerCount = 3,
                EnabledExpansionIds = new List<string> { "core" } };
            var pack = ExternalContentPack.Load(Path.Combine(UnityEngine.Application.streamingAssetsPath, "Content/core"));
            var catalog = ActiveContentCatalogBuilder.Build(pack, config);
            config.ContentPackHash = catalog.ContentPackHash;
            var recipe = catalog.SetupRecipe;
            var definitions = catalog.ContentDefinitions;
            recipe.EnterpriseEntrance = true;
            var enterprise = new PreparationEnterprisePlan { PlayerCounts = new List<PreparationEnterpriseCountRule> {
                new PreparationEnterpriseCountRule { PlayerCount = 3, Draw = 2, Keep = 1, ExtraRandom = 1, FinalCount = 4 }
            } };
            if (requireFixed) enterprise.Fixed.Add(new PreparationFixedEnterprise { DefinitionId = "fixture.company.0", OwnerOrderIndex = 0, RequireConfirmation = true });
            recipe.Preparation = new PreparationFlowPlan { ModeId = config.RuleModeId, Enterprise = enterprise,
                BeforeDistribution = new List<PreparationStepDeclaration> { Step("before") },
                BetweenDistributionAndConfirmation = new List<PreparationStepDeclaration> { Step("middle") },
                AfterConfirmation = new List<PreparationStepDeclaration> { Step("after") } };
            var boards = new EnterpriseDefinitions();
            foreach (string id in Enumerable.Range(0, 8).Select(i => "fixture.company." + i))
            {
                recipe.Add(id, id, "core.board_card", "reserve");
                definitions.EnterpriseDefinitionIds.Add(id);
                boards.Register(new EnterpriseDefinition { DefinitionId = id, RuntimeId = id, DisplayNameKey = "示例企业" + id.Substring(id.LastIndexOf('.') + 1),
                    DepartmentRewardPolicy = departmentWithWaitingUpgrade && id == "fixture.company.0" ? "active_department" : "",
                    Levels = Enumerable.Range(0, 6).Select(level => new EnterpriseLevelDefinition { Level = level,
                        Kind = level == 0 ? "empty" : "reward", AbilityId = level == 0 ? "" : id + ".reward." + level }).ToList() });
                foreach (int level in Enumerable.Range(1, 5))
                    if (departmentWithWaitingUpgrade && id == "fixture.company.0" && level == 1)
                        boards.BindAbility(id + ".reward." + level, context => new[] {
                            EffectSpec.Create(Choice, playerId: context.Event.PlayerId), ResourceEffectSpecFactory.GainScore(context.Event.PlayerId, 1) });
                    else
                        boards.BindAbility(id + ".reward." + level, context => new[] { ResourceEffectSpecFactory.GainScore(context.Event.PlayerId, 1) });
            }
            if (departmentWithWaitingUpgrade)
                foreach (string id in Enumerable.Range(0, 3).Select(index => "fixture.department." + index))
                {
                    recipe.Entries.Add(new SetupRecipeEntry { EntryId = id, DefinitionId = id, TypeId = "core.board_card",
                        InitialZoneRole = "departments", Quantity = 1,
                        Condition = new SetupRecipeCondition { Kind = "enterprise_selected", RuntimeId = "fixture.company.0" } });
                    boards.Register(new DepartmentDefinition { DefinitionId = id, EnterpriseRuntimeId = "fixture.company.0",
                        Rewards = Enumerable.Range(2, 4).Select(level => new DepartmentRewardDefinition { Level = level, AbilityId = id + ".reward." + level }).ToList() });
                }
            if (withOperators)
                recipe.Entries.Add(new SetupRecipeEntry { EntryId = "fixture.initial_operators", DefinitionId = definitions.Characters[0].CardId,
                    TypeId = "core.operator_card", InitialZoneRole = "operator_deck", Quantity = 4,
                    Condition = new SetupRecipeCondition { Kind = "enterprise_selected", RuntimeId = "fixture.company.0" } });
            boards.Freeze();
            var seats = Enumerable.Range(1, 3).Select(id => new PlayerSeat { PlayerId = id }).ToList();
            var state = GameLaunchStateFactory.CreateInitialState(LaunchMode.Local, 1, seats, config, 321,
                recipe, definitions, null, "preparation-framework-fixture",
                null, catalog);
            state.EffectRuntime.PlayerOrderSnapshot = new List<int> { 1, 2, 3 };
            registry = new EffectRegistry { SetupRecipe = GameStateCloneService.DeepClone(recipe), ContentDefinitions = definitions, EnterpriseDefinitions = boards };
            ResourceEffectExecutor.Register(registry);
            GenericLuaEffectExecutor.Register(registry);
            ExpansionSetupFlow.Register(registry);
            PreparationFrameworkFlow.Register(registry, maximum => 0);
            registry.RegisterPreparationStep(new PreparationStepRegistration(Step("before"), (context, args) => {
                string id = Text(context.Node.NormalizedArguments, "stepId");
                calls.Add(id + ":" + context.State.PreparationRuntime.Stage);
                if (id == "before") Assert.That(context.State.PreparationRuntime.Distribution, Is.Null);
                if (id == "middle") Assert.That(context.State.PreparationRuntime.Distribution.Assignments.All(item => !item.Confirmed), Is.True);
                if (id == "after") Assert.That(context.State.PreparationRuntime.Distribution.Assignments.All(item => item.Confirmed), Is.True);
                return new List<EffectSpec> { EffectSpec.Create(Choice, playerId: context.Node.PlayerId) };
            }));
            registry.Register(Choice, context => context.GetLatestInteractionAnswer() != null
                ? EffectStepResult.Completed()
                : EffectStepResult.Continue("waiting").AddInteraction(new EffectInteractionSpec {
                    InteractionTypeId = Choice, AnsweringPlayerId = context.Node.PlayerId, Visibility = "owner", AnswerSchema = "boolean" }));
            return state;
        }

        private static void Run(EffectTreeExecutor engine)
        {
            var report = engine.RunUntilQuiescent();
            Assert.That(report.Faulted, Is.False, engine.Runtime.LastFaultMessage);
        }
        private static InteractionRequest Request(GameState state, int player, string type) => state.EffectRuntime.InteractionRequests
            .Single(item => item.Status == "open" && item.AnsweringPlayerId == player && item.InteractionTypeId == type);

        [Test]
        public void NetworkFixtureDoesNotRepeatedlyCancelCharacterMode()
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().First(value => value.GetName().Name == "Assembly-CSharp");
            var type = assembly.GetType("YC.Presentation.NetworkGameValidationDriver", true);
            var method = type.GetMethod("Answer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var request = new InteractionView { Kind = "character.use.mode", InteractionId = "choice",
                StateRevision = 12, CandidateIds = new List<string> { "cancel", "strategy", "tactic" }, MinSelections = 1 };
            var command = (GameCommand)method.Invoke(null, new object[] { request, 3, new GameStateView() });
            Assert.That(command.OptionIds, Is.EqualTo(new[] { "strategy" }));
            Assert.That(command.PlayerId, Is.EqualTo(3));
            Assert.That(command.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter], Is.EqualTo("12"));
        }

        [Test]
        public void NetworkFixtureDeclinesOptionalBuildWithoutForgingPayment()
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().First(value => value.GetName().Name == "Assembly-CSharp");
            var type = assembly.GetType("YC.Presentation.NetworkGameValidationDriver", true);
            var method = type.GetMethod("Answer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var request = new InteractionView { Kind = "facility.build.normal", InteractionId = "build-choice",
                StateRevision = 14, CandidateIds = new List<string> { "facility" }, MinSelections = 1, AllowDecline = true };
            var command = (GameCommand)method.Invoke(null, new object[] { request, 2, new GameStateView() });
            Assert.That(command.OptionIds, Is.Empty);
            Assert.That(command.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter], Is.EqualTo("false"));
            Assert.That(command.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter], Is.EqualTo("14"));
        }

        private static void Answer(GameState state, EffectRegistry registry, InteractionRequest request, NormalizedValue answer)
        {
            request.StateRevision = state.EffectRuntime.StateRevision; // 孤立夹具模拟正式发布刷新。
            var engine = new EffectTreeExecutor(state, registry);
            Assert.That(engine.TrySubmitInteraction(request.GetStableInteractionId(), request.AnsweringPlayerId, request.StateRevision, answer, out string reason), Is.True, reason);
            Run(engine);
        }

        [Test]
        public void WindowsWaitForDistributionConfirmationAndCompleteInitializationBeforeAfterWindow()
        {
            var calls = new List<string>();
            var state = State(out var registry, calls);
            var engine = new EffectTreeExecutor(state, registry);
            string rootId = engine.CreateRoot(PreparationFrameworkFlow.Spec(1));
            Run(engine);
            Assert.That(calls, Is.EqualTo(new[] { "before:before" }));
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(state, registry, out var recoveryReason, false), Is.True, recoveryReason);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Assert.That(calls.Last(), Is.EqualTo("middle:middle"));
            Assert.That(state.PreparationRuntime.Distribution.Assignments, Has.Count.EqualTo(3));
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(state, registry, out recoveryReason, false), Is.True, recoveryReason);
            var prematureOrder = GameStateCloneService.DeepClone(state);
            prematureOrder.EffectRuntime.PlayerOrderSnapshot = new List<int> { 2, 3, 1 };
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(prematureOrder, registry, out _, false), Is.False,
                "准备尚未结束时不能提前切换玩家顺序");
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("confirming"));
            Assert.That(state.PreparationRuntime.Distribution.Assignments.All(item => !item.Confirmed), Is.True);
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(state, registry, out recoveryReason, false), Is.True, recoveryReason);
            foreach (int player in new[] { 2, 1, 3 })
            {
                var request = Request(state, player, ExpansionSetupFlow.EnterpriseChoiceInteraction);
                Assert.That(request.MinSelections, Is.EqualTo(1));
                Answer(state, registry, request, NormalizedValue.CreateString(request.CandidateIds[0]));
                Assert.That(PreparationFrameworkFlow.TryValidateRuntime(state, registry, out recoveryReason, false), Is.True, recoveryReason);
            }
            Assert.That(calls, Is.EqualTo(new[] { "before:before", "middle:middle", "after:after" }));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("after"));
            string zone = FindZone(state, "enterprises").ZoneId;
            var boards = state.ItemZones.Items.Where(item => item.ZoneId == zone).ToList();
            Assert.That(boards, Has.Count.EqualTo(4));
            Assert.That(state.ItemZones.Zones.Count(item => item.TemplateId == "core.zone.board_marker_track" && boards.Any(board => board.ItemId == item.ParentId)), Is.EqualTo(12));
            Assert.That(state.EffectRuntime.EffectNodes.Count(item => item.EffectTypeId == LuaDomainEffectTypeIds.UpgradeEnterprise && item.Status == EffectNodeStatus.Completed), Is.EqualTo(3));
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("complete"));
            Assert.That(state.EffectRuntime.EffectNodes.Single(item => item.EffectId == rootId).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(state, registry, out recoveryReason, false), Is.True, recoveryReason);
            var laterRound = GameStateCloneService.DeepClone(state);
            laterRound.EffectRuntime.PlayerOrderSnapshot = new List<int> { 2, 3, 1 };
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(laterRound, registry, out recoveryReason, false), Is.True,
                "后续回合起始玩家轮转不能改变历史准备阶段的原始分发顺序：" + recoveryReason);
            laterRound.PreparationRuntime.Distribution.PlayerOrder = new List<int> { 2, 3, 1 };
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(laterRound, registry, out _, false), Is.False,
                "不能把当前回合顺序伪装为历史企业分发顺序");
            Assert.That(new ItemZoneQuery().TryValidate(state, out string reason), Is.True, reason);
        }

        [Test]
        public void WrongFixedEnterpriseIsRejectedBeforeClosingTheRequest()
        {
            var state = State(out var registry, new List<string>(), true);
            var engine = new EffectTreeExecutor(state, registry);
            engine.CreateRoot(PreparationFrameworkFlow.Spec(1));
            Run(engine);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            var request = Request(state, 1, ExpansionSetupFlow.EnterpriseChoiceInteraction);
            var assignment = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 1);
            Assert.That(Value(request.PromptParameters, "requiredEnterpriseItemIds").Items.Select(item => item.StringValue), Is.EqualTo(assignment.RequiredItemIds));
            string wrong = request.CandidateIds.Single(id => !assignment.RequiredItemIds.Contains(id));
            request.StateRevision = state.EffectRuntime.StateRevision;
            engine = new EffectTreeExecutor(state, registry);
            Assert.That(engine.TrySubmitInteraction(request.GetStableInteractionId(), 1, request.StateRevision,
                NormalizedValue.CreateString(wrong), out _), Is.False);
            Assert.That(Request(state, 1, ExpansionSetupFlow.EnterpriseChoiceInteraction).Status, Is.EqualTo("open"));
            Assert.That(state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 1).Confirmed, Is.False);
            Answer(state, registry, Request(state, 1, ExpansionSetupFlow.EnterpriseChoiceInteraction),
                NormalizedValue.CreateString(assignment.RequiredItemIds.Single()));
            Assert.That(state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 1).Confirmed, Is.True);
        }

        [Test]
        public void MiddleRequestsProjectOnlyTheAnsweringPlayersOwnEnterpriseCandidates()
        {
            var state = State(out var registry, new List<string>());
            state.SetupRecipe.Preparation.BetweenDistributionAndConfirmation[0].Execution = "eachIndependent";
            var engine = new EffectTreeExecutor(state, registry);
            engine.CreateRoot(PreparationFrameworkFlow.Spec(1));
            Run(engine);
            Assert.That(GameStateViewProjector.Project(state, GameStateViewer.Player(1)).Preparation, Is.Null);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("middle"));

            foreach (int player in new[] { 1, 2, 3 })
            {
                var view = GameStateViewProjector.Project(state, GameStateViewer.Player(player));
                var assignment = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == player);
                var request = Request(state, player, Choice);
                Assert.That(view.Preparation, Is.Not.Null);
                Assert.That(view.Preparation.OwnEnterpriseCandidates.Select(item => item.ItemId), Is.EqualTo(assignment.CandidateItemIds));
                Assert.That(view.Preparation.OwnEnterpriseCandidates.Select(item => item.DefinitionId),
                    Is.EqualTo(assignment.CandidateItemIds.Select(id => state.ItemZones.Items.Single(item => item.ItemId == id).DefinitionId)));
                Assert.That(view.Preparation.Requests.Select(item => item.InteractionId), Is.EqualTo(new[] { request.GetStableInteractionId() }));
                Assert.That(view.Preparation.OwnEnterpriseCandidates.Select(item => item.ItemId).Intersect(
                    state.PreparationRuntime.Distribution.Assignments.Where(item => item.PlayerId != player)
                        .SelectMany(item => item.CandidateItemIds)), Is.Empty);
                string transmittedView = Newtonsoft.Json.JsonConvert.SerializeObject(view);
                foreach (var other in state.PreparationRuntime.Distribution.Assignments.Where(item => item.PlayerId != player)
                    .SelectMany(item => item.CandidateItemIds))
                    Assert.That(transmittedView, Does.Not.Contain(other), "其他玩家的企业实例不能出现在本人完整视图中。");
            }
            var spectator = GameStateViewProjector.Project(state, GameStateViewer.Spectator);
            Assert.That(spectator.Preparation, Is.Null);
            string spectatorView = Newtonsoft.Json.JsonConvert.SerializeObject(spectator);
            foreach (var item in state.PreparationRuntime.Distribution.Assignments.SelectMany(assignment => assignment.CandidateItemIds))
                Assert.That(spectatorView, Does.Not.Contain(item), "观众完整视图不能包含私密企业实例。");
            Assert.That(GameStateViewProjector.Project(state, GameStateViewer.Host).Preparation, Is.Null);

            var altered = GameStateCloneService.DeepClone(state);
            Request(altered, 1, Choice).OwnerEffectId = altered.PreparationRuntime.OwnerEffectId;
            Assert.That(GameStateViewProjector.Project(altered, GameStateViewer.Player(1)).Preparation, Is.Null);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Assert.That(GameStateViewProjector.Project(state, GameStateViewer.Player(1)).Preparation, Is.Null);
            Assert.That(GameStateViewProjector.Project(state, GameStateViewer.Player(2)).Preparation, Is.Not.Null);
            Answer(state, registry, Request(state, 2, Choice), NormalizedValue.CreateBoolean(true));
            Answer(state, registry, Request(state, 3, Choice), NormalizedValue.CreateBoolean(true));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("confirming"));
            Assert.That(GameStateViewProjector.Project(state, GameStateViewer.Player(3)).Preparation, Is.Null);
        }

        [Test]
        public void NestedMiddleCardRequestKeepsOwnCandidatesAcrossRecovery()
        {
            const string handler = "fixture.nested_prepare", parentType = "fixture.nested_parent", cardType = "fixture.nested_card";
            var state = State(out var registry, new List<string>());
            var step = Step("nested");
            step.HandlerId = handler;
            state.SetupRecipe.Preparation.BetweenDistributionAndConfirmation = new List<PreparationStepDeclaration> { step };
            registry.SetupRecipe = GameStateCloneService.DeepClone(state.SetupRecipe);
            registry.RegisterPreparationStep(new PreparationStepRegistration(step, (context, args) =>
                new List<EffectSpec> { EffectSpec.Create(parentType, playerId: context.Node.PlayerId) }));
            registry.Register(parentType, context => context.Node.FlowStage == string.Empty
                ? EffectStepResult.Continue("nested").AddChild(EffectSpec.Create(cardType, playerId: context.Node.PlayerId))
                : EffectStepResult.Completed());
            registry.Register(cardType, context => {
                if (context.GetLatestInteractionAnswer() != null) return EffectStepResult.Completed();
                var choice = new EffectInteractionSpec { InteractionTypeId = cardType, AnsweringPlayerId = context.Node.PlayerId,
                    Visibility = "owner", AnswerSchema = "candidate_ids", MinSelections = 1, MaxSelections = 1 };
                choice.CandidateIds.AddRange(new[] { "fixture.card.a", "fixture.card.b" });
                return EffectStepResult.Continue("waiting").AddInteraction(choice);
            });
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            var expected = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 1).CandidateItemIds.ToArray();
            var request = Request(state, 1, cardType);
            void AssertOwnProjection(GameState current)
            {
                var own = GameStateViewProjector.Project(current, GameStateViewer.Player(1));
                Assert.That(own.Preparation, Is.Not.Null);
                Assert.That(own.Preparation.OwnEnterpriseCandidates.Select(item => item.ItemId), Is.EqualTo(expected));
                Assert.That(own.Preparation.Requests.Single().InteractionId, Is.EqualTo(request.GetStableInteractionId()));
                Assert.That(GameStateViewProjector.Project(current, GameStateViewer.Player(2)).Preparation, Is.Null);
            }
            AssertOwnProjection(state);
            var restored = HostRecoveryService.RecoverJson(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state)), registry);
            Assert.That(restored.Succeeded, Is.True, restored.Diagnostic);
            state = restored.State;
            AssertOwnProjection(state);
            Answer(state, registry, Request(state, 1, cardType), NormalizedValue.CreateString("fixture.card.a"));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("confirming"));
            Assert.That(state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 1).CandidateItemIds, Is.EqualTo(expected));
            Assert.That(GameStateViewProjector.Project(state, GameStateViewer.Player(1)).Preparation, Is.Null);
        }

        [Test]
        public void PublicHistoryCannotExposeAnotherPlayersUnconfirmedEnterprise()
        {
            var state = State(out var registry, new List<string>());
            var engine = new EffectTreeExecutor(state, registry);
            engine.CreateRoot(PreparationFrameworkFlow.Spec(1));
            Run(engine);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            var otherItemId = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 2).CandidateItemIds[0];
            var otherDefinition = state.ItemZones.Items.Single(item => item.ItemId == otherItemId).DefinitionId;
            var otherName = registry.EnterpriseDefinitions.FindEnterprise(otherDefinition).DisplayNameKey;
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState { EffectId = "fixture.public-history",
                EffectTypeId = "fixture.public", PlayerId = -1, Visibility = "public", Status = EffectNodeStatus.Completed,
                NormalizedArguments = Object("item", NormalizedValue.CreateString(otherItemId)),
                NormalizedResult = Object("definition", NormalizedValue.CreateString(otherDefinition)) });
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState { EffectId = "fixture.public-display",
                EffectTypeId = "fixture.public", PlayerId = -1, Visibility = "public", Status = EffectNodeStatus.Completed,
                Presentation = new YC.Domain.Presentation.EffectPresentationDefinition { Succeeded = new YC.Domain.Presentation.GameplayTextRef("fixture.message",
                    new YC.Domain.Presentation.GameplayTextArgument { Name = "name", Kind = "text", Value = NormalizedValue.CreateString(otherName) }) } });
            state.EffectRuntime.RuleEvents.Add(new RuleEvent { EventId = "fixture.public-event", EventType = "fixture.public",
                Visibility = "public", TargetEntityId = otherName });
            state.Logs.Add(new GameLogEntry { Visibility = "public", Message = "夹具公开记录 " + otherItemId });
            state.Logs.Add(new GameLogEntry { Visibility = "public", Message = "夹具公开记录企业名称：" + otherName });

            var ownView = GameStateViewProjector.Project(state, GameStateViewer.Player(1), null, null, registry);
            var serialized = Newtonsoft.Json.JsonConvert.SerializeObject(ownView);
            Assert.That(ownView.Preparation, Is.Not.Null);
            Assert.That(serialized, Does.Not.Contain(otherItemId));
            Assert.That(serialized, Does.Not.Contain(otherDefinition));
            Assert.That(serialized, Does.Not.Contain(otherName));
            var ownerView = GameStateViewProjector.Project(state, GameStateViewer.Player(2), null, null, registry);
            Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(ownerView), Does.Contain(otherItemId));
            Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(ownerView), Does.Contain(otherName));
            var spectator = Newtonsoft.Json.JsonConvert.SerializeObject(GameStateViewProjector.Project(state, GameStateViewer.Spectator, null, null, registry));
            Assert.That(spectator, Does.Not.Contain(otherItemId));
            Assert.That(spectator, Does.Not.Contain(otherName));
            var duplicateNames = new EnterpriseDefinitions();
            foreach (string id in Enumerable.Range(0, 8).Select(index => "fixture.company." + index))
            {
                var definition = registry.EnterpriseDefinitions.FindEnterprise(id);
                definition.DisplayNameKey = "示例同名企业";
                duplicateNames.Register(definition);
            }
            duplicateNames.Freeze();
            registry.EnterpriseDefinitions = duplicateNames;
            state.Logs.Add(new GameLogEntry { Visibility = "public", Message = "本人可见的同名内容：示例同名企业" });
            var sameNameView = GameStateViewProjector.Project(state, GameStateViewer.Player(1), null, null, registry);
            Assert.That(sameNameView.Logs.Any(log => log.Message.Contains("示例同名企业")), Is.True);
        }

        [Test]
        public void UnselectedEnterpriseNameRemainsPrivateAfterConfirmation()
        {
            var state = State(out var registry, new List<string>());
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            foreach (int player in new[] { 1, 2, 3 })
            {
                var request = Request(state, player, ExpansionSetupFlow.EnterpriseChoiceInteraction);
                Answer(state, registry, request, NormalizedValue.CreateString(request.CandidateIds[0]));
            }
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("after"));
            var assignment = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 2);
            var unselected = assignment.CandidateItemIds.Single(id => !assignment.SelectedItemIds.Contains(id));
            var definition = state.ItemZones.Items.Single(item => item.ItemId == unselected).DefinitionId;
            var name = registry.EnterpriseDefinitions.FindEnterprise(definition).DisplayNameKey;
            state.Logs.Add(new GameLogEntry { Visibility = "public", Message = "夹具记录未选择的企业：" + name });
            string View(GameStateViewer viewer) => Newtonsoft.Json.JsonConvert.SerializeObject(GameStateViewProjector.Project(state, viewer, null, null, registry));
            Assert.That(View(GameStateViewer.Player(1)), Does.Not.Contain(name));
            Assert.That(View(GameStateViewer.Spectator), Does.Not.Contain(name));
            Assert.That(View(GameStateViewer.Player(2)), Does.Contain(name));
            var session = new GameSession(state);
            Assert.Throws<InvalidOperationException>(() => session.ProjectForPlayerWithContent(1, registry));
            registry.ContentPackHash = state.ContentPackHash;
            Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(session.ProjectForPlayerWithContent(1, registry)), Does.Not.Contain(name));
            var incomplete = new EffectRegistry { ContentPackHash = state.ContentPackHash };
            var error = Assert.Throws<InvalidOperationException>(() => session.ProjectForPlayerWithContent(1, incomplete));
            Assert.That(error.Message, Is.EqualTo("private_view_enterprise_catalog_incomplete"));
        }

        [Test]
        public void PreparationPlayersSeeOnlyTheirOwnEnterpriseCandidates()
        {
            var state = State(out var registry, new List<string>());
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            registry.ContentPackHash = state.ContentPackHash;
            var session = new GameSession(state);
            var before = GameStateCloneService.DeepClone(state);
            var ownItem = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 1).CandidateItemIds[0];
            var otherItem = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 2).CandidateItemIds[0];
            var first = Newtonsoft.Json.JsonConvert.SerializeObject(session.ProjectForPlayerWithContent(1, registry));
            var second = Newtonsoft.Json.JsonConvert.SerializeObject(session.ProjectForPlayerWithContent(2, registry));
            Assert.That(first, Does.Contain(ownItem));
            Assert.That(first, Does.Not.Contain(otherItem));
            Assert.That(second, Does.Not.Contain(ownItem));
            Assert.That(GameStateCloneService.AreEquivalent(state, before), Is.True);
        }

        [Test]
        public void UnconfirmedEnterpriseCannotBeMovedOutOfReserve()
        {
            var state = State(out var registry, new List<string>());
            var engine = new EffectTreeExecutor(state, registry);
            engine.CreateRoot(PreparationFrameworkFlow.Spec(1));
            Run(engine);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            void RejectMovedCandidate(GameState actual)
            {
                Assert.That(PreparationFrameworkFlow.TryValidateRuntime(actual, registry, out _, false), Is.True);
                var changed = GameStateCloneService.DeepClone(actual);
                var itemId = changed.PreparationRuntime.Distribution.Assignments[0].CandidateItemIds[0];
                changed.ItemZones.Items.Single(item => item.ItemId == itemId).ZoneId = FindZone(changed, "enterprises").ZoneId;
                Assert.That(PreparationFrameworkFlow.TryValidateRuntime(changed, registry, out _, false), Is.False);
            }
            RejectMovedCandidate(state);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            RejectMovedCandidate(state);
        }

        [Test]
        public void MainlineRestoresPendingWindowsWithoutRepeatingDistributionOrSelection()
        {
            var calls = new List<string>();
            var state = State(out var registry, calls);
            var mainline = new RoundExecutionService(registry);
            var started = mainline.StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            GameState Restore(GameState current)
            {
                Assert.That(RoundExecutionService.TryValidateSetupTasks(current, registry, out string reason), Is.True, reason);
                var archive = HostRecoveryService.CreateArchive(current);
                var restored = HostRecoveryService.RecoverJson(HostRecoveryService.SerializeArchive(archive), registry);
                Assert.That(restored.Succeeded, Is.True, restored.Diagnostic);
                return restored.State;
            }
            Assert.That(state.EffectRuntime.EffectNodes.Count(node => node.EffectTypeId == PreparationFrameworkFlow.TypeId), Is.EqualTo(1));
            state = Restore(state);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            var assignments = state.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds).ToArray();
            state = Restore(state);
            Assert.That(state.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds), Is.EqualTo(assignments));
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            var first = Request(state, 1, ExpansionSetupFlow.EnterpriseChoiceInteraction);
            Answer(state, registry, first, NormalizedValue.CreateString(first.CandidateIds[0]));
            state = Restore(state);
            Assert.That(state.PreparationRuntime.Distribution.Assignments.Count(item => item.Confirmed), Is.EqualTo(1));
            Assert.That(state.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds), Is.EqualTo(assignments));
            foreach (int player in new[] { 2, 3 })
            {
                var request = Request(state, player, ExpansionSetupFlow.EnterpriseChoiceInteraction);
                Answer(state, registry, request, NormalizedValue.CreateString(request.CandidateIds[0]));
            }
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("after"));
            state = Restore(state);
            Assert.That(calls, Is.EqualTo(new[] { "before:before", "middle:middle", "after:after" }));
            Assert.That(state.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds), Is.EqualTo(assignments));
            Assert.That(state.EffectRuntime.EffectNodes.Count(node => node.EffectTypeId == LuaDomainEffectTypeIds.UpgradeEnterprise && node.Status == EffectNodeStatus.Completed), Is.EqualTo(3));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RecoveryDuringDepartmentAndInitialUpgradeDoesNotRepeatInitialization(bool withOperators)
        {
            var calls = new List<string>();
            var state = State(out var registry, calls, requireFixed: true, departmentWithWaitingUpgrade: true, withOperators: withOperators);
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            var distributed = state.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds).ToArray();
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            foreach (int player in new[] { 1, 2, 3 })
            {
                var assignment = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == player);
                var selected = player == 1 ? assignment.RequiredItemIds.Single() : assignment.CandidateItemIds[0];
                Answer(state, registry, Request(state, player, ExpansionSetupFlow.EnterpriseChoiceInteraction), NormalizedValue.CreateString(selected));
            }
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("initializing"));
            var departmentChoice = Request(state, 1, "setup.department.choose");
            var departments = departmentChoice.CandidateIds.ToArray();
            Assert.That(departments.Length, Is.EqualTo(3));
            string[] Markers(GameState current) => current.ItemZones.Items
                .Where(item => item.TypeId == "core.player_marker")
                .Select(item => item.ItemId + ":" + item.ZoneId + ":" + item.SlotId).OrderBy(value => value).ToArray();
            var markersAtDepartment = Markers(state);
            GameState Restore(GameState current)
            {
                var recovered = HostRecoveryService.RecoverJson(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(current)), registry);
                Assert.That(recovered.Succeeded, Is.True, recovered.Diagnostic);
                return recovered.State;
            }
            state = Restore(state);
            Assert.That(Request(state, 1, "setup.department.choose").CandidateIds, Is.EquivalentTo(departments));
            Assert.That(Markers(state), Is.EqualTo(markersAtDepartment));
            Assert.That(state.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds), Is.EqualTo(distributed));
            Answer(state, registry, Request(state, 1, "setup.department.choose"), NormalizedValue.CreateString(departments[0]));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("initializing"));
            Assert.That(Request(state, 1, Choice), Is.Not.Null);
            string company = state.ItemZones.Items.Single(i => i.DefinitionId == "fixture.company.0").ItemId;
            void AssertSelectedDepartment(GameState current)
            {
                var slot = current.ItemZones.Zones.Single(z => z.ParentId == company && z.TemplateId == EnterpriseStateQuery.DepartmentSlotTemplate);
                Assert.That(new ItemZoneQuery().GetItemIds(current, slot.ZoneId), Is.EqualTo(new[] { departments[0] }));
                Assert.That(new EnterpriseStateQuery(registry.EnterpriseDefinitions).GetActiveDepartmentItemId(current, company), Is.EqualTo(departments[0]));
            }
            AssertSelectedDepartment(state);
            var markersAtUpgrade = Markers(state);
            int scoreAtUpgrade = state.FindPlayer(1).Score;
            var deckAtUpgrade = new ItemZoneQuery().GetItemIds(state, FindZone(state, "operator_deck").ZoneId).ToArray();
            Assert.That(state.EffectRuntime.EffectNodes.Count(node => node.EffectTypeId == DeckShuffleEffectExecutor.TypeId), Is.EqualTo(withOperators ? 1 : 0));
            var missingUpgrade = GameStateCloneService.DeepClone(state);
            var owner = missingUpgrade.EffectRuntime.EffectNodes.Single(node => node.EffectTypeId == PreparationFrameworkFlow.TypeId);
            var omitted = missingUpgrade.EffectRuntime.EffectNodes.Last(node => node.ParentEffectId == owner.EffectId &&
                node.EffectTypeId == LuaDomainEffectTypeIds.UpgradeEnterprise && node.ChildEffectIds.Count == 0);
            owner.ChildEffectIds.Remove(omitted.EffectId);
            missingUpgrade.EffectRuntime.EffectNodes.Remove(omitted);
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(missingUpgrade, registry, out _), Is.False,
                "缺少应执行的初始升级时不能恢复到后置流程。");
            var missingShuffleFact = GameStateCloneService.DeepClone(state);
            var missingFactOwner = missingShuffleFact.EffectRuntime.EffectNodes.Single(node => node.EffectTypeId == PreparationFrameworkFlow.TypeId);
            missingFactOwner.ContinuationData.Properties.RemoveAll(entry => entry.Name == "initialOperatorShuffleRequired");
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(missingShuffleFact, registry, out _), Is.False);
            if (withOperators)
            {
                var missingShuffle = GameStateCloneService.DeepClone(state);
                var missingShuffleOwner = missingShuffle.EffectRuntime.EffectNodes.Single(node => node.EffectTypeId == PreparationFrameworkFlow.TypeId);
                var shuffle = missingShuffle.EffectRuntime.EffectNodes.Single(node => node.ParentEffectId == missingShuffleOwner.EffectId && node.EffectTypeId == DeckShuffleEffectExecutor.TypeId);
                missingShuffleOwner.ChildEffectIds.Remove(shuffle.EffectId);
                missingShuffle.EffectRuntime.EffectNodes.Remove(shuffle);
                Assert.That(PreparationFrameworkFlow.TryValidateRuntime(missingShuffle, registry, out _), Is.False);
            }
            state = Restore(state);
            Assert.That(Markers(state), Is.EqualTo(markersAtUpgrade));
            Assert.That(new ItemZoneQuery().GetItemIds(state, FindZone(state, "operator_deck").ZoneId), Is.EqualTo(deckAtUpgrade));
            Assert.That(state.FindPlayer(1).Score, Is.EqualTo(scoreAtUpgrade));
            AssertSelectedDepartment(state);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("after"));
            Assert.That(state.FindPlayer(1).Score, Is.EqualTo(scoreAtUpgrade + 1));
            Assert.That(state.EffectRuntime.EffectNodes.Count(node => node.EffectTypeId == LuaDomainEffectTypeIds.UpgradeEnterprise && node.Status == EffectNodeStatus.Completed), Is.EqualTo(3));
            Assert.That(state.EffectRuntime.EffectNodes.Count(node => node.EffectTypeId == DeckShuffleEffectExecutor.TypeId), Is.EqualTo(withOperators ? 1 : 0));
            Assert.That(new ItemZoneQuery().GetItemIds(state, FindZone(state, "operator_deck").ZoneId), Is.EqualTo(deckAtUpgrade));
            Assert.That(calls, Is.EqualTo(new[] { "before:before", "middle:middle", "after:after" }));
        }

        [Test]
        public void RecoveryRejectsMissingFrozenPlanOrDistributionFieldsBeforeApplyingDefaults()
        {
            var state = State(out var registry, new List<string>());
            var result = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(result.IsValid, Is.True, result.Reason);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            string json = HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state));
            var baseline = HostRecoveryService.RecoverJson(json, registry);
            Assert.That(baseline.Succeeded, Is.True, baseline.Diagnostic);
            foreach (string path in new[] {
                "Snapshot.State.SetupRecipe.Preparation.Version",
                "Snapshot.State.SetupRecipe.Preparation.BeforeDistribution[0].Completion",
                "Snapshot.State.SetupRecipe.Preparation.BeforeDistribution[0].Arguments.Kind",
                "Snapshot.State.SetupRecipe.Preparation.Enterprise.PlayerCounts[0].Draw",
                "Snapshot.State.PreparationRuntime.Version",
                "Snapshot.State.PreparationRuntime.EffectiveEnterprise.PlayerCounts[0].Keep",
                "Snapshot.State.PreparationRuntime.Distribution.Assignments[0].Confirmed",
                "Snapshot.State.PreparationRuntime.Distribution.Assignments[0].CandidateItemIds"
            })
            {
                var raw = JObject.Parse(json);
                var token = raw.SelectToken(path);
                Assert.That(token?.Parent, Is.TypeOf<JProperty>(), path);
                ((JProperty)token.Parent).Remove();
                var rejected = HostRecoveryService.RecoverJson(raw.ToString(), registry);
                Assert.That(rejected.Succeeded, Is.False, path);
                Assert.That(rejected.FaultCode, Is.EqualTo(HostRecoveryService.SnapshotInvalid), path);
                Assert.That(rejected.Diagnostic, Is.EqualTo("preparation_flow.v1:raw_fields_missing"), path);
            }
        }

        [Test]
        public void FrozenLuaStepRunsThroughExistingEffectAndCompletionBeforeTheMiddleWindow()
        {
            var state = State(out var registry, new List<string>());
            var pack = ExternalContentPack.Load(Path.Combine(UnityEngine.Application.streamingAssetsPath, "Content/core"));
            const string path = "lua/departments/enterprise.department.engineering.level_3.reward.lua";
            string hash = LuaContentHasher.ComputeSha256(pack.GetScript(path));
            var step = new PreparationStepDeclaration { StepId = "lua_before", SourcePackId = "core",
                SourcePackVersion = (string)pack.Manifest["version"], Kind = "lua", HandlerId = "fixture.lua_prepare",
                HandlerVersion = "1.0.0", Execution = "once", ScriptPath = path, ScriptHash = hash,
                Completion = new PreparationCompletionDeclaration { HandlerId = "fixture.lua_prepare_done", HandlerVersion = "1.0.0",
                    ScriptPath = path, ScriptHash = hash } };
            state.SetupRecipe.Preparation.BeforeDistribution = new List<PreparationStepDeclaration> { step };
            registry.SetupRecipe = GameStateCloneService.DeepClone(state.SetupRecipe);
            PreparationLuaCatalog.Register(registry, pack, state.SetupRecipe.Preparation);
            int original = state.FindPlayer(1).Resources.Iron;
            var result = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(result.IsValid, Is.True, result.Reason);
            Assert.That(state.EffectRuntime.Status, Is.EqualTo(EffectRuntimeStatus.Active), state.EffectRuntime.LastFaultMessage);
            Assert.That(state.FindPlayer(1).Resources.Iron, Is.EqualTo(original + 4));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("middle"));
            Assert.That(state.EffectRuntime.ContinuationBindings.Count(binding => binding.HandlerId == step.Completion.HandlerId &&
                binding.Status == ContinuationBindingStatus.Completed), Is.EqualTo(1));
            var restored = HostRecoveryService.RecoverJson(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state)), registry);
            Assert.That(restored.Succeeded, Is.True, restored.Diagnostic);
            Assert.That(restored.State.FindPlayer(1).Resources.Iron, Is.EqualTo(original + 4));
        }

        [Test]
        public void AuthorExampleLoadsFromItsPackAndGrantsEachPlayerIronThroughThePreparationFlow()
        {
            // 真实示例包和 Lua 经正常冻结装配；规则状态为隔离夹具，不计可见程序验收。
            string path = Path.Combine(Directory.GetCurrentDirectory(), "tools", "packaging", "examples", "准备阶段模式");
            var example = DiyPackSnapshot.Load(path);
            var core = ExternalContentPack.Load(Path.Combine(UnityEngine.Application.streamingAssetsPath, "Content/core"));
            string version = (string)core.Manifest["version"];
            var resolved = DiyContentResolution.Resolve("example.preparation.mode", new[] { "core" }, "map-three-players",
                new[] { example }, version, core.ContentHash, RuleModeReadiness.ImplementedCapabilities, GameplayOptionsCatalog.CoreOnly(core));
            var configuration = new GameRuleConfiguration { RuleModeId = "example.preparation.mode", PlayerCount = 3,
                MapId = "map-three-players", EnabledExpansionIds = new List<string> { "core" },
                OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion, LockedContentPacks = resolved.CreateRuleLocks() };
            var catalog = ActiveContentCatalogBuilder.Build(core, configuration, resolved);
            var examplePlan = catalog.SetupRecipe.Preparation;
            Assert.That(examplePlan.BeforeDistribution.Single().Execution, Is.EqualTo("eachInOrder"));

            var state = State(out var registry, new List<string>());
            state.RuleConfiguration.RuleModeId = configuration.RuleModeId;
            state.SetupRecipe.Preparation.ModeId = configuration.RuleModeId;
            state.SetupRecipe.Preparation.BeforeDistribution = examplePlan.BeforeDistribution;
            registry.SetupRecipe = GameStateCloneService.DeepClone(state.SetupRecipe);
            PreparationLuaCatalog.Register(registry, catalog.FrozenPack, state.SetupRecipe.Preparation);
            var before = state.Players.ToDictionary(player => player.PlayerId, player => player.Resources.Iron);
            var result = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(result.IsValid, Is.True, result.Reason);
            Assert.That(state.EffectRuntime.Status, Is.EqualTo(EffectRuntimeStatus.Active), state.EffectRuntime.LastFaultMessage);
            foreach (var player in state.Players)
                Assert.That(player.Resources.Iron, Is.EqualTo(before[player.PlayerId] + 1), "玩家 " + player.PlayerId);
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("middle"));
        }

        [Test]
        public void JsonRecoveryMatchesDetachedArchiveRecoveryWithoutMutatingTheSource()
        {
            var state = State(out var registry, new List<string>());
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            var archive = HostRecoveryService.CreateArchive(state);
            string before = HostRecoveryService.SerializeArchive(archive);
            var detached = HostRecoveryService.Recover(archive, registry);
            var streamed = HostRecoveryService.RecoverJson(before, registry);
            Assert.That(detached.Succeeded, Is.True, detached.Diagnostic);
            Assert.That(streamed.Succeeded, Is.True, streamed.Diagnostic);
            Assert.That(RuleStateDigestService.Compute(streamed.State), Is.EqualTo(RuleStateDigestService.Compute(detached.State)));
            Assert.That(HostRecoveryService.SerializeArchive(archive), Is.EqualTo(before), "公开 DTO 恢复不得修改调用方存档");
            streamed.State.FindPlayer(1).Resources.Iron++;
            Assert.That(RuleStateDigestService.Compute(streamed.State), Is.Not.EqualTo(RuleStateDigestService.Compute(detached.State)));
            Assert.That(HostRecoveryService.SerializeArchive(archive), Is.EqualTo(before), "恢复结果也不得共享调用方的可变状态");
        }

        [Test]
        public void PublicRecoveryPreparationCopiesInputWhileBootstrapCanTransferAnOwnedState()
        {
            var initial = State(out var registry, new List<string>());
            var started = new RoundExecutionService(registry).StartEntrance(initial);
            Assert.That(started.IsValid, Is.True, started.Reason);
            var owned = GameStateCloneService.DeepClone(initial);
            var callerInput = GameStateCloneService.DeepClone(initial);
            var callerSession = new GameSession(GameStateCloneService.DeepClone(initial));
            int originalIron = callerInput.FindPlayer(1).Resources.Iron;
            Assert.That(callerSession.TryPrepareLocalRecoveryState(callerInput, new GameSessionLogContinuationDto(),
                out var copied, out var fault), Is.True, fault);
            callerInput.FindPlayer(1).Resources.Iron++;
            Assert.That(callerSession.TryCommitPreparedRecovery(copied, out fault), Is.True, fault);
            Assert.That(callerSession.State.FindPlayer(1).Resources.Iron, Is.EqualTo(originalIron));

            var ownerSession = new GameSession(GameStateCloneService.DeepClone(initial));
            var method = typeof(GameSession).GetMethod("TryPrepareOwnedRecoveryState",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.That(method, Is.Not.Null);
            var arguments = new object[] { owned, new GameSessionLogContinuationDto(), null, null, null };
            Assert.That((bool)method.Invoke(ownerSession, arguments), Is.True, (string)arguments[4]);
            Assert.That(ownerSession.TryCommitPreparedRecovery((PreparedGameSessionRecovery)arguments[3], out fault), Is.True, fault);
            Assert.That(ownerSession.State, Is.SameAs(owned), "启动装配独占移交不应再复制整份状态");
            Assert.That(RuleStateDigestService.Compute(ownerSession.State), Is.EqualTo(RuleStateDigestService.Compute(callerSession.State)));
        }

        [Test]
        public void HistoryProjectionKeepsRecoveryAndMalformedArchiveDecisionsIdentical()
        {
            var state = State(out var registry, new List<string>());
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            string original = HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state));
            var method = typeof(HostRecoveryService).GetMethod("RecoverJsonCore",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.That(method, Is.Not.Null);
            void Compare(string json, string label)
            {
                HostRecoveryResult Run(bool projected) => (HostRecoveryResult)method.Invoke(null,
                    new object[] { json, registry, null, null, projected, false });
                var old = Run(false); var current = Run(true);
                Assert.That(current.Succeeded, Is.EqualTo(old.Succeeded), label);
                Assert.That(current.FaultCode, Is.EqualTo(old.FaultCode), label);
                if (old.Succeeded)
                {
                    Assert.That(RuleStateDigestService.Compute(current.State), Is.EqualTo(RuleStateDigestService.Compute(old.State)), label);
                    Assert.That(JsonConvert.SerializeObject(current.State.EffectRuntime.Journal),
                        Is.EqualTo(JsonConvert.SerializeObject(old.State.EffectRuntime.Journal)), label + "：完整命令历史");
                    Assert.That(JsonConvert.SerializeObject(current.State.EffectRuntime.RuleEvents),
                        Is.EqualTo(JsonConvert.SerializeObject(old.State.EffectRuntime.RuleEvents)), label + "：完整事件历史");
                }
            }
            Compare(original, "有效归档");
            Compare("/*前置注释*/" + original + " /*尾部注释*/", "注释");
            var raw = JObject.Parse(original);
            ((JObject)raw["Snapshot"]["State"]).Remove("InfluenceLocks");
            Compare(raw.ToString(Newtonsoft.Json.Formatting.None), "缺少必需的锁定字段");
            raw = JObject.Parse(original);
            ((JObject)raw["Snapshot"]["State"]["ItemZones"]).Remove("FacilityLayerVersion");
            Compare(raw.ToString(Newtonsoft.Json.Formatting.None), "缺少必需的设施叠放版本");
            raw = JObject.Parse(original);
            raw["Snapshot"]["State"]["EffectRuntime"]["Journal"] = "不是数组";
            Compare(raw.ToString(Newtonsoft.Json.Formatting.None), "历史数组类型错误");
            raw = JObject.Parse(original);
            raw["Snapshot"]["State"]["EffectRuntime"]["RuleEvents"] = new JArray(new JObject { ["UnknownEventField"] = true });
            Compare(raw.ToString(Newtonsoft.Json.Formatting.None), "历史事件含未知字段");
            raw = JObject.Parse(original);
            raw["Snapshot"]["State"]["EffectRuntime"]["Journal"] = new JArray(new JObject { ["DuplicateProbe"] = 1 });
            string duplicate = raw.ToString(Newtonsoft.Json.Formatting.None)
                .Replace("\"DuplicateProbe\":1", "\"DuplicateProbe\":1,\"DuplicateProbe\":2");
            Assert.That(duplicate, Does.Contain("\"DuplicateProbe\":2"));
            Compare(duplicate, "被省略历史中的重复键");
            Compare(original.Substring(0, original.Length - 1), "截断归档");
        }

        [Test]
        public void ConcurrentEnterpriseRequestsRetainTheirOwnAuthorityAndEnforceRequiredCandidates()
        {
            var state = State(out var registry, new List<string>(), true);
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            var first = Request(state, 1, ExpansionSetupFlow.EnterpriseChoiceInteraction);
            var own = state.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 1);
            var command = new GameCommand { Kind = GameCommandKind.AnswerInteraction, CommandId = "preparation-original", PlayerId = 1 };
            command.Parameters["interactionId"] = first.GetStableInteractionId();
            command.Parameters["expectedRevision"] = first.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
            command.OptionIds.Add(own.RequiredItemIds.Single());
            Assert.That(InteractionRequestValidity.TryReadRequestAuthority(state, command, out var original, out var validation), Is.True, validation.Reason);
            var second = Request(state, 2, ExpansionSetupFlow.EnterpriseChoiceInteraction);
            Answer(state, registry, second, NormalizedValue.CreateString(second.CandidateIds[0]));
            Assert.That(InteractionRequestValidity.TryReadRequestAuthority(state, command, out var current, out validation), Is.True, validation.Reason);
            Assert.That(current.Digest, Is.EqualTo(original.Digest));
            Assert.That(InteractionRequestValidity.TryValidateAnswer(state, command, original.Digest, out validation), Is.True, validation.Reason);
            command.OptionIds[0] = own.CandidateItemIds.Single(id => !own.RequiredItemIds.Contains(id));
            Assert.That(InteractionRequestValidity.TryValidateAnswer(state, command, original.Digest, out validation), Is.False);
            Assert.That(validation.Reason, Is.EqualTo("enterprise_required_candidate_missing"));
            var changed = GameStateCloneService.DeepClone(state);
            changed.PreparationRuntime.Distribution.Assignments.Single(item => item.PlayerId == 1).CandidateItemIds.Clear();
            Assert.That(InteractionRequestValidity.TryReadRequestAuthority(changed, command, out _, out _), Is.False);
        }

        [TestCase(PlayerStageSchedulingMode.Sequential)]
        [TestCase(PlayerStageSchedulingMode.Concurrent)]
        public void EmptyPreparationWindowsPublishInitialEnterpriseRequestsAtCurrentRevision(PlayerStageSchedulingMode mode)
        {
            var state = State(out var registry, new List<string>());
            state.RuleConfiguration.PlayerStageSchedulingMode = mode;
            state.SetupRecipe.Preparation.BeforeDistribution.Clear();
            state.SetupRecipe.Preparation.BetweenDistributionAndConfirmation.Clear();
            state.SetupRecipe.Preparation.AfterConfirmation.Clear();
            var round = new RoundExecutionService(registry);
            var started = round.StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            var requests = state.EffectRuntime.InteractionRequests.Where(item => item.Status == "open" &&
                item.InteractionTypeId == ExpansionSetupFlow.EnterpriseChoiceInteraction).ToArray();
            Assert.That(requests, Has.Length.EqualTo(3));
            Assert.That(requests.Select(item => item.StateRevision), Is.All.EqualTo(state.EffectRuntime.StateRevision),
                "正式启动后每个玩家的企业选择都应能按当前请求版本提交。");
            if (mode == PlayerStageSchedulingMode.Sequential)
            {
                var detached = GameStateCloneService.DeepClone(state);
                var detachedRequest = detached.EffectRuntime.InteractionRequests.Single(item => item.InteractionId == requests[0].InteractionId);
                var owner = detached.EffectRuntime.EffectNodes.Single(item => item.EffectId == detachedRequest.OwnerEffectId);
                var parent = detached.EffectRuntime.EffectNodes.Single(item => item.EffectId == owner.ParentEffectId);
                parent.ChildSchedulingGroups.Single(item => item.StableGroupKey == PreparationFrameworkFlow.GroupKey).ChildEffectIds.Remove(owner.EffectId);
                int oldRevision = detachedRequest.StateRevision;
                detached.EffectRuntime.StateRevision++;
                RoundExecutionService.RefreshConcurrentInteractionRevisions(detached);
                Assert.That(detachedRequest.StateRevision, Is.EqualTo(oldRevision), "脱离原分发任务的请求不能获得新版本。");
            }
            var session = new GameSession(state);
            session.RegisterHandler(new AnswerInteractionCommandHandler(registry, round));
            var first = requests.Single(item => item.AnsweringPlayerId == 1);
            var command = new GameCommand { CommandId = "preparation-initial-selection", Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
            command.Parameters["interactionId"] = first.GetStableInteractionId();
            command.Parameters["expectedRevision"] = first.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
            command.OptionIds.Add(first.CandidateIds[0]);
            var result = session.Submit(command);
            Assert.That(result.Succeeded, Is.True, result.Validation.Reason);
            var second = Request(state, 2, ExpansionSetupFlow.EnterpriseChoiceInteraction);
            Assert.That(second.StateRevision, Is.EqualTo(state.EffectRuntime.StateRevision));
            var secondCommand = new GameCommand { CommandId = "preparation-second-selection", Kind = GameCommandKind.AnswerInteraction, PlayerId = 2 };
            secondCommand.Parameters["interactionId"] = second.GetStableInteractionId();
            secondCommand.Parameters["expectedRevision"] = second.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
            secondCommand.OptionIds.Add(second.CandidateIds[0]);
            var secondResult = session.Submit(secondCommand);
            Assert.That(secondResult.Succeeded, Is.True, secondResult.Validation.Reason);
        }

        [TestCase(PlayerStageSchedulingMode.Sequential)]
        [TestCase(PlayerStageSchedulingMode.Concurrent)]
        public void FrameworkEnterpriseRequestsPublishCurrentRevisionsThroughNormalSession(PlayerStageSchedulingMode mode)
        {
            var state = State(out var registry, new List<string>());
            state.RuleConfiguration.PlayerStageSchedulingMode = mode;
            var round = new RoundExecutionService(registry);
            Assert.That(round.StartEntrance(state).IsValid, Is.True);
            var session = new GameSession(state);
            session.RegisterHandler(new AnswerInteractionCommandHandler(registry, round));
            for (int step = 0; step < 2; step++)
            {
                var request = Request(session.State, 1, Choice);
                var command = new GameCommand { CommandId = "preparation-window-" + step,
                    Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                command.Parameters["interactionId"] = request.GetStableInteractionId();
                command.Parameters["expectedRevision"] = request.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
                command.Parameters["answerValue"] = "true";
                var result = session.Submit(command);
                Assert.That(result.Succeeded, Is.True, result.Validation.Reason);
            }
            var requests = state.EffectRuntime.InteractionRequests.Where(item => item.Status == "open" &&
                item.InteractionTypeId == ExpansionSetupFlow.EnterpriseChoiceInteraction).ToArray();
            Assert.That(requests, Has.Length.EqualTo(3));
            Assert.That(requests.Select(item => item.StateRevision), Is.All.EqualTo(state.EffectRuntime.StateRevision),
                "正式会话发布的并行选择请求必须可按各自显示版本提交。");
            var first = requests.Single(item => item.AnsweringPlayerId == 1);
            var selection = new GameCommand { CommandId = "preparation-selection-first",
                Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
            selection.Parameters["interactionId"] = first.GetStableInteractionId();
            selection.Parameters["expectedRevision"] = first.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture);
            selection.OptionIds.Add(first.CandidateIds[0]);
            var answer = session.Submit(selection);
            Assert.That(answer.Succeeded, Is.True, answer.Validation.Reason);
        }

        [Test]
        public void CompletedBeforeEffectDeterminesFiveEnterprisesAndRestoresWithoutRedrawing()
        {
            const string handler = "fixture.output_handler", effect = "fixture.output_effect", requestType = "fixture.output_request";
            var state = State(out var registry, new List<string>());
            var step = Step("choose_pool"); step.HandlerId = handler;
            var plan = state.SetupRecipe.Preparation;
            plan.BeforeDistribution = new List<PreparationStepDeclaration> { step };
            plan.DistributionInputs = new List<PreparationOutputBinding> {
                new PreparationOutputBinding { StepId = step.StepId, EffectTypeId = effect, EffectStableKey = "pool:0",
                    ResultField = "definitions", PlayerScope = "once", Target = "candidateDefinitionIds" },
                new PreparationOutputBinding { StepId = step.StepId, EffectTypeId = effect, EffectStableKey = "pool:0",
                    ResultField = "extra", PlayerScope = "once", Target = "extraRandomCount" } };
            registry.SetupRecipe = GameStateCloneService.DeepClone(state.SetupRecipe);
            registry.RegisterPreparationStep(new PreparationStepRegistration(step, (context, args) => {
                var output = EffectSpec.Create(effect, playerId: context.Node.PlayerId); output.StableKey = "pool:0";
                return new List<EffectSpec> { output };
            }));
            registry.Register(effect, context => {
                if (context.GetLatestInteractionAnswer() != null)
                    return EffectStepResult.Completed(Object("definitions", Strings(Enumerable.Range(0, 8).Select(index => "fixture.company." + index)),
                        "extra", NormalizedValue.CreateInteger(2)));
                var interaction = new EffectInteractionSpec { InteractionTypeId = requestType, AnsweringPlayerId = context.Node.PlayerId,
                    Visibility = "owner", AnswerSchema = "candidate_ids", MinSelections = 1, MaxSelections = 1 };
                interaction.CandidateIds.Add("confirm");
                return EffectStepResult.Continue("waiting").AddInteraction(interaction);
            });
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(started.IsValid, Is.True, started.Reason);
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("before"));
            Assert.That(state.PreparationRuntime.Distribution, Is.Null);
            Answer(state, registry, Request(state, 1, requestType), NormalizedValue.CreateString("confirm"));
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("middle"));
            Assert.That(state.PreparationRuntime.EffectiveEnterprise.Pool.Kind, Is.EqualTo("fixed"));
            Assert.That(state.PreparationRuntime.EffectiveEnterprise.PlayerCounts.Single().FinalCount, Is.EqualTo(5));
            var drawn = state.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds).ToArray();
            var resumed = HostRecoveryService.RecoverJson(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state)), registry);
            Assert.That(resumed.Succeeded, Is.True, resumed.Diagnostic);
            state = resumed.State;
            Assert.That(state.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds), Is.EqualTo(drawn));
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            foreach (int player in new[] { 1, 2, 3 })
            {
                var choice = Request(state, player, ExpansionSetupFlow.EnterpriseChoiceInteraction);
                Answer(state, registry, choice, NormalizedValue.CreateString(choice.CandidateIds[0]));
            }
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("after"));
            string zone = FindZone(state, "enterprises").ZoneId;
            var boards = state.ItemZones.Items.Where(item => item.ZoneId == zone).ToArray();
            Assert.That(boards.Length, Is.EqualTo(5));
            Assert.That(state.ItemZones.Zones.Count(item => item.TemplateId == "core.zone.board_marker_track" && boards.Any(board => board.ItemId == item.ParentId)), Is.EqualTo(15));
            resumed = HostRecoveryService.RecoverJson(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state)), registry);
            Assert.That(resumed.Succeeded, Is.True, resumed.Diagnostic);
            Assert.That(resumed.State.PreparationRuntime.Distribution.Assignments.SelectMany(item => item.CandidateItemIds), Is.EqualTo(drawn));
            PlayerEntranceEffectExecutor.Register(registry, new MapQueryService(StaticMapDefinitions.Resolve(state.MapId)));
            Answer(state, registry, Request(state, 1, Choice), NormalizedValue.CreateBoolean(true));
            var rotated = GameStateCloneService.DeepClone(state);
            rotated.EffectRuntime.PlayerOrderSnapshot = new List<int> { 2, 3, 1 };
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(rotated, registry, out var rotationReason), Is.True,
                "复核前置输出时也必须使用原准备顺序：" + rotationReason);
            var altered = GameStateCloneService.DeepClone(state);
            altered.PreparationRuntime.EffectiveEnterprise.PlayerCounts.Single().ExtraRandom = 1;
            Assert.That(PreparationFrameworkFlow.TryValidateRuntime(altered, registry, out _), Is.False);
        }

        [TestCase(7, true)]
        [TestCase(6, false)]
        public void BeforeOutputIsValidatedAgainstTheActualPlayerCount(int supplied, bool sufficient)
        {
            const string handler = "fixture.player_count_pool", effect = "fixture.player_count_result";
            var state = State(out var registry, new List<string>());
            var plan = state.SetupRecipe.Preparation;
            plan.Enterprise.PlayerCounts.Add(new PreparationEnterpriseCountRule { PlayerCount = 2, Draw = 4, Keep = 2, FinalCount = 4 });
            plan.Enterprise.PlayerCounts.Add(new PreparationEnterpriseCountRule { PlayerCount = 4, Draw = 2, Keep = 1, FinalCount = 4 });
            var step = Step("choose_seven"); step.HandlerId = handler;
            plan.BeforeDistribution = new List<PreparationStepDeclaration> { step };
            plan.DistributionInputs = new List<PreparationOutputBinding> { new PreparationOutputBinding {
                StepId = step.StepId, EffectTypeId = effect, EffectStableKey = "pool:seven", ResultField = "definitions",
                PlayerScope = "once", Target = "candidateDefinitionIds" } };
            registry.SetupRecipe = GameStateCloneService.DeepClone(state.SetupRecipe);
            registry.RegisterPreparationStep(new PreparationStepRegistration(step, (context, args) => {
                var result = EffectSpec.Create(effect, playerId: context.Node.PlayerId); result.StableKey = "pool:seven";
                return new List<EffectSpec> { result };
            }));
            registry.Register(effect, context => EffectStepResult.Completed(Object("definitions",
                Strings(Enumerable.Range(0, supplied).Select(index => "fixture.company." + index)))));
            var started = new RoundExecutionService(registry).StartEntrance(state);
            Assert.That(plan.Enterprise.PlayerCounts.Select(rule => rule.PlayerCount), Is.EquivalentTo(new[] { 2, 3, 4 }));
            if (!sufficient)
            {
                Assert.That(started.IsValid, Is.False);
                Assert.That(started.Reason, Does.Contain("preparation_enterprise_count_invalid:3"));
                return;
            }
            Assert.That(started.IsValid, Is.True, started.Reason);
            Assert.That(state.EffectRuntime.Status, Is.EqualTo(EffectRuntimeStatus.Active), state.EffectRuntime.LastFaultMessage);
            Assert.That(state.PreparationRuntime.Stage, Is.EqualTo("middle"));
            Assert.That(state.PreparationRuntime.EffectiveEnterprise.PlayerCounts.Select(rule => rule.PlayerCount), Is.EqualTo(new[] { 3 }));
            Assert.That(state.PreparationRuntime.Distribution.Assignments.SelectMany(assignment => assignment.CandidateItemIds).Count(), Is.EqualTo(6));
            Assert.That(state.PreparationRuntime.Distribution.ExtraItemIds, Has.Count.EqualTo(1));
            var recovered = HostRecoveryService.RecoverJson(HostRecoveryService.SerializeArchive(HostRecoveryService.CreateArchive(state)), registry);
            Assert.That(recovered.Succeeded, Is.True, recovered.Diagnostic);
            Assert.That(recovered.State.PreparationRuntime.Distribution.Assignments.SelectMany(assignment => assignment.CandidateItemIds),
                Is.EqualTo(state.PreparationRuntime.Distribution.Assignments.SelectMany(assignment => assignment.CandidateItemIds)));
        }
    }
}
