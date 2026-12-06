using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Events;
using YC.Domain.Facilities;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;
using YC.Presentation.Workflows;

namespace YC.Tests.EditMode.ExpansionRules
{
    // Bug 1（保罗第5回合第2行动轮用减价标识 M01 建设开采电铲）隔离复现测试。
    public sealed class PaulDiscountBuildReproTests
    {
        private const string ShovelEffectId = "choose_five_basic_resources";
        private static readonly string[] ShovelDefinitionIds = { "building_029", "building_030", "building_031" };
        private const string M01DefinitionId = "entrepreneur.award.M01";
        private const string PaulDefinitionId = "entrepreneur.ability.P09";
        private const string MartinDefinitionId = "entrepreneur.ability.M13";

        [TestCase(1, 1, 1, "OriginiumShard", TestName = "PathA1_ShortOneShard_WithOneGold_DiscountBuildShovelSucceeds")]
        [TestCase(2, 0, 1, "Iron", TestName = "PathA2_ShortOneIron_WithOneGold_DiscountBuildShovelSucceeds")]
        [TestCase(2, 1, 1, "OriginiumShard", TestName = "PathA4_EnoughResources_WithOneGold_DiscountBuildShovelSucceeds")]
        public void PathA_PaulR5AR2_MainActionBuildShovel_WithM01Discount_Succeeds(
            int shards, int iron, int gold, string discountResource)
        {
            var f = new ReproFixture(actionRound: 2, new ResourceSet
            {
                OriginiumShard = shards,
                Iron = iron,
                GoldVoucher = gold
            });
            var workflow = f.StartMainBuildWorkflow();

            workflow.SelectFacility(f.Shovel.ItemId);
            Assert.That(f.Visible.PreparedActionPayments.Count, Is.EqualTo(1));
            var initialPayment = f.Visible.PreparedActionPayments[0];
            bool expectedInitialCanConfirm = shards >= 2 && iron >= 1;
            Assert.That(initialPayment.CanConfirm, Is.EqualTo(expectedInitialCanConfirm));
            Assert.That(f.View.Last.PaymentPreparation.PaymentId, Is.EqualTo(initialPayment.PaymentId));
            Assert.That(CanUseBuildPayment(f.View.Last, BuildFacilityService.PaymentModeResources), Is.EqualTo(expectedInitialCanConfirm));

            var m01Option = f.Visible.CharacterSettlementOptions.SingleOrDefault(o => o.SourceDefinitionId == M01DefinitionId);
            Assert.That(m01Option, Is.Not.Null, "保罗在 R5 AR2 建设准备期应看到 M01 减价标识入口");
            Assert.That(m01Option.IsEnabled, Is.True, m01Option.DisabledReasonCode);

            f.InvokeSettlementAndAllocate(m01Option, discountResource, 1);

            var discountedPayment = f.Visible.PreparedActionPayments.Single();
            Assert.That(discountedPayment.CanConfirm, Is.True, "减价并保留 1 金券时应满足确认支付条件");
            var refreshedModel = RefreshBuildDraftModel(workflow);
            Assert.That(CanUseBuildPayment(refreshedModel, BuildFacilityService.PaymentModeResources), Is.True,
                "FacilityBuildDialogView 资源支付按钮应为可点击状态");
            Assert.That(discountedPayment.RemainingCost.GoldVoucher, Is.EqualTo(1));

            f.SelectResourcesPaymentAndConfirmPlacement(workflow, 0);

            Assert.That(f.State.Map.Facilities.Any(p => p.PlayerId == 2 && p.ContentInstanceId == f.Shovel.ItemId), Is.True);
            var after = f.State.FindPlayer(2).Resources;
            Assert.That(after.GoldVoucher, Is.EqualTo(0));
            Assert.That(after.OriginiumShard, Is.EqualTo(discountResource == "OriginiumShard" ? shards - 1 : shards - 2));
            Assert.That(after.Iron, Is.EqualTo(discountResource == "Iron" ? iron : iron - 1));
        }

        [Test]
        public void PathA3_PaulR5AR1UsedM01_ThenR5AR2StillUsesM01ForShovel()
        {
            var f = new ReproFixture(actionRound: 1, new ResourceSet
            {
                Originium = 5,
                OriginiumShard = 5,
                Iron = 5,
                GoldVoucher = 5
            });
            var firstFacility = f.State.ItemZones.Items.First(item =>
                item.ItemId != f.Shovel.ItemId &&
                f.State.ItemZones.Zones.Any(z => z.ZoneId == item.ZoneId && z.TemplateId == "core.zone.facility_supply_slot") &&
                !FacilityCardDatabase.Get(f.State, item.DefinitionId).HasEntryEffect &&
                FacilityCardDatabase.Get(f.State, item.DefinitionId).ResourceCost.Originium +
                FacilityCardDatabase.Get(f.State, item.DefinitionId).ResourceCost.OriginiumShard +
                FacilityCardDatabase.Get(f.State, item.DefinitionId).ResourceCost.Iron > 0);
            var firstCost = FacilityCardDatabase.Get(f.State, firstFacility.DefinitionId).ResourceCost;
            string firstDiscountRes = firstCost.Originium > 0 ? "Originium" : firstCost.OriginiumShard > 0 ? "OriginiumShard" : "Iron";

            // AR1 建第一座设施并消耗一次 M01
            var w1 = f.StartMainBuildWorkflow();
            w1.SelectFacility(firstFacility.ItemId);
            var m01Ar1 = f.Visible.CharacterSettlementOptions.Single(o => o.SourceDefinitionId == M01DefinitionId);
            Assert.That(m01Ar1.IsEnabled, Is.True);
            f.InvokeSettlementAndAllocate(m01Ar1, firstDiscountRes, 1);
            f.SelectResourcesPaymentAndConfirmPlacement(w1, 0);
            Assert.That(f.State.Map.Facilities.Any(p => p.PlayerId == 2 && p.ContentInstanceId == firstFacility.ItemId), Is.True);

            // 推进到第5回合第2行动轮保罗行动窗
            f.AdvanceToActionRound2ForPaul();
            f.State.FindPlayer(2).Resources = new ResourceSet { OriginiumShard = 1, Iron = 1, GoldVoucher = 1 };
            f.Refresh();

            var w2 = f.StartMainBuildWorkflow();
            w2.SelectFacility(f.Shovel.ItemId);
            Assert.That(f.Visible.PreparedActionPayments.Count, Is.EqualTo(1), "AR2 选中开采电铲应建立付款准备：" + f.View.LastPrompt);
            var m01Ar2 = f.Visible.CharacterSettlementOptions.Single(o => o.SourceDefinitionId == M01DefinitionId);
            Assert.That(m01Ar2.IsEnabled, Is.True, "R5 AR1 使用过 M01 后，AR2 新建开采电铲应仍可启用 M01");
            f.InvokeSettlementAndAllocate(m01Ar2, "OriginiumShard", 1);
            Assert.That(f.Visible.PreparedActionPayments.Single().CanConfirm, Is.True);
            f.SelectResourcesPaymentAndConfirmPlacement(w2, 1);
            Assert.That(f.State.Map.Facilities.Any(p => p.PlayerId == 2 && p.ContentInstanceId == f.Shovel.ItemId), Is.True);
        }

        [Test]
        public void PathB_PaulR5AR2_EffectBuildShovel_WithM01Discount_Succeeds()
        {
            var f = new ReproFixture(actionRound: 2, new ResourceSet
            {
                OriginiumShard = 1,
                Iron = 1,
                GoldVoucher = 1
            });
            var executor = new EffectTreeExecutor(f.State, f.Registry);
            string specOwner = executor.CreateRoot(EffectSpec.Create(FacilityEntryEffectTypeIds.Build,
                ItemTransferEffectExecutor.Object(
                    "apiVersion", NormalizedValue.CreateInteger(3),
                    "targetMode", NormalizedValue.CreateString("select"),
                    "player", NormalizedValue.CreateString("2"),
                    "sourceKind", NormalizedValue.CreateString("supply"),
                    "paymentMode", NormalizedValue.CreateString("auto"),
                    "consumeMainAction", NormalizedValue.CreateBoolean(false),
                    "allowDecline", NormalizedValue.CreateBoolean(true)),
                2));
            Assert.That(executor.RunUntilQuiescent().Faulted, Is.False, f.State.EffectRuntime.LastFaultMessage);
            f.Refresh();

            Assert.That(EffectBuildScope.TryReadEffectBuildScope(f.Public, f.Visible, 2, specOwner, out var scope), Is.True);
            var workflow = new BuildInteraction(f, f.Port, f.View, new InteractionFlowCoordinator(), () => false, _ => { });
            workflow.GetVisibleState = () => f.Visible;
            workflow.BeginEffectBuild(scope);

            workflow.SelectFacility(f.Shovel.ItemId);
            var m01 = f.Visible.CharacterSettlementOptions.Single(o => o.SourceDefinitionId == M01DefinitionId);
            Assert.That(m01.IsEnabled, Is.True);
            f.InvokeSettlementAndAllocate(m01, "OriginiumShard", 1);

            Assert.That(f.Visible.PreparedActionPayments.Single().CanConfirm, Is.True);
            Assert.That(CanUseBuildPayment(RefreshBuildDraftModel(workflow), BuildFacilityService.PaymentModeResources), Is.True);

            f.SelectResourcesPaymentAndConfirmPlacement(workflow, 0);
            Assert.That(f.State.Map.Facilities.Any(p => p.PlayerId == 2 && p.ContentInstanceId == f.Shovel.ItemId), Is.True);
        }

        [TestCase(1, 1, false, TestName = "PathC1_ZeroGold_ShortOneShard_DiscountEntryVisibleButCannotConfirm")]
        [TestCase(2, 1, true, TestName = "PathC2_ZeroGold_EnoughShards_ApplyingDiscountBlocksConfirm")]
        public void PathC_PaulR5AR2_ZeroGoldVoucher_BoundaryObservation(
            int shards, int iron, bool initialCanConfirm)
        {
            var f = new ReproFixture(actionRound: 2, new ResourceSet
            {
                OriginiumShard = shards,
                Iron = iron,
                GoldVoucher = 0
            });
            var workflow = f.StartMainBuildWorkflow();

            workflow.SelectFacility(f.Shovel.ItemId);
            Assert.That(f.Visible.PreparedActionPayments.Single().CanConfirm, Is.EqualTo(initialCanConfirm));
            Assert.That(CanUseBuildPayment(f.View.Last, BuildFacilityService.PaymentModeResources), Is.EqualTo(initialCanConfirm));

            // 观察 M01 规则本身：unitResourceCost = { GoldVoucher = 1 }，若玩家持有 0 金券，
            // ResourcePaymentInsertionService.Maximum 不检查 unitResourceCost，因此按钮可用，但分配后 CanConfirm 变为 false。
            var m01 = f.Visible.CharacterSettlementOptions.Single(o => o.SourceDefinitionId == M01DefinitionId);
            Assert.That(m01.IsEnabled, Is.True);
            f.InvokeSettlementAndAllocate(m01, "OriginiumShard", 1);

            var payment = f.Visible.PreparedActionPayments.Single();
            Assert.That(payment.RemainingCost.GoldVoucher, Is.EqualTo(1));
            Assert.That(payment.CanConfirm, Is.False);
            Assert.That(CanUseBuildPayment(RefreshBuildDraftModel(workflow), BuildFacilityService.PaymentModeResources), Is.False);
        }

        [Test]
        public void PathD_PaulR5AR2_SwitchPaymentModeGoldThenResources_AndM01_Succeeds()
        {
            var f = new ReproFixture(actionRound: 2, new ResourceSet
            {
                OriginiumShard = 1,
                Iron = 1,
                GoldVoucher = 1
            });
            var workflow = f.StartMainBuildWorkflow();

            workflow.SelectFacility(f.Shovel.ItemId);
            workflow.TryPreparePayment(BuildFacilityService.PaymentModeGold);
            Assert.That(f.Visible.PreparedActionPayments.Single().PaymentMode, Is.EqualTo(BuildFacilityService.PaymentModeGold));
            Assert.That(f.Visible.CharacterSettlementOptions.Any(o => o.SourceDefinitionId == M01DefinitionId && o.IsEnabled), Is.False,
                "金币模式下不应启用减基础资源的 M01");

            workflow.TryPreparePayment(BuildFacilityService.PaymentModeResources);
            Assert.That(f.Visible.PreparedActionPayments.Single().PaymentMode, Is.EqualTo(BuildFacilityService.PaymentModeResources));

            var m01 = f.Visible.CharacterSettlementOptions.Single(o => o.SourceDefinitionId == M01DefinitionId);
            Assert.That(m01.IsEnabled, Is.True);
            f.InvokeSettlementAndAllocate(m01, "OriginiumShard", 1);

            Assert.That(f.Visible.PreparedActionPayments.Single().CanConfirm, Is.True);
            f.SelectResourcesPaymentAndConfirmPlacement(workflow, 0);
            Assert.That(f.State.Map.Facilities.Any(p => p.PlayerId == 2 && p.ContentInstanceId == f.Shovel.ItemId), Is.True);
        }

        private static BuildFacilityDraftViewModel RefreshBuildDraftModel(BuildInteraction workflow) => (BuildFacilityDraftViewModel)
            typeof(BuildInteraction).GetMethod("BuildDraftViewModel", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Invoke(workflow, null);

        private static bool CanUseBuildPayment(BuildFacilityDraftViewModel model, string mode) => (bool)
            Type.GetType("YC.Presentation.FacilityBuildDialogView, Assembly-CSharp", true)
                .GetMethod("CanUseBuildPayment", BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, new object[] { model, mode });

        private sealed class ReproFixture : IWritableGameplayContext
        {
            public readonly GameState State;
            public readonly EffectRegistry Registry = new EffectRegistry();
            public readonly GameSession Session;
            public readonly ItemInstanceState Shovel;
            public readonly ReproPort Port;
            public readonly ReproView View = new ReproView();
            public GameStateView Visible;
            public GameState Public;
            public GameState CurrentState => Public;
            public int LocalPlayerId => 2;
            public bool ControlsCurrentPlayerLocally => true;
            public void SetLocalPlayerId(int playerId) { }

            public ReproFixture(int actionRound, ResourceSet paulResources)
            {
                var basePack = ExternalContentPack.Load(Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core"));
                var configuration = new GameRuleConfiguration
                {
                    RuleModeId = "entrepreneur",
                    PlayerCount = 3,
                    MapId = StaticMapDefinitions.FourPlayerMapId,
                    EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" }
                };
                var pack = basePack.CreateActiveSnapshot(configuration);
                var catalog = ActiveContentCatalogBuilder.Build(basePack, configuration);
                configuration.ContentPackHash = catalog.ContentPackHash;
                State = GameLaunchStateFactory.CreateInitialState(LaunchMode.Local, 1,
                    Enumerable.Range(1, 3).Select(id => new PlayerSeat { PlayerId = id }).ToList(),
                    configuration, 512, catalog.SetupRecipe, catalog.ContentDefinitions);
                catalog.Register(Registry);
                GenericLuaEffectExecutor.Register(Registry);
                ResourceEffectExecutor.Register(Registry);
                ResourcePaymentChoiceEffectExecutor.Register(Registry);
                ResourcePaymentSubstitutionEffectExecutor.Register(Registry);
                ItemTransferEffectExecutor.Register(Registry);
                FacilityBuildEffectExecutor.Register(Registry);
                FacilityEntryEffectExecutor.Register(Registry);
                FacilitySelectionEffectExecutor.Register(Registry);

                State.Round = 5;
                State.ActionRound = actionRound;
                State.Phase = actionRound == 1 ? GamePhase.ActionRound1 : GamePhase.ActionRound2;
                foreach (var player in State.Players) player.RemainingMainActionsThisTurn = 1;
                State.FindPlayer(2).Resources = paulResources;

                // 确保开采电铲（choose_five_basic_resources：building_029/030/031）位于供应槽
                bool IsShovel(ItemInstanceState item) =>
                    Array.IndexOf(ShovelDefinitionIds, item.DefinitionId) >= 0 ||
                    FacilityCardDatabase.Get(State, item.DefinitionId)?.EffectId == ShovelEffectId;
                Shovel = State.ItemZones.Items.FirstOrDefault(item =>
                    IsShovel(item) &&
                    State.ItemZones.Zones.Any(z => z.ZoneId == item.ZoneId && z.TemplateId == "core.zone.facility_supply_slot"));
                if (Shovel == null)
                {
                    var supplyZone = State.ItemZones.Zones.First(z => z.TemplateId == "core.zone.facility_supply_slot");
                    var existing = State.ItemZones.Items.FirstOrDefault(i => i.ZoneId == supplyZone.ZoneId);
                    if (existing != null)
                    {
                        var deckZone = State.ItemZones.Zones.First(z => z.LocalZoneId == "facility_deck");
                        Relocate(existing, deckZone.ZoneId);
                    }
                    Shovel = State.ItemZones.Items.First(IsShovel);
                    Relocate(Shovel, supplyZone.ZoneId);
                }

                // 为玩家1配置马丁（M13），为玩家2配置保罗（P09）与 M01（减价标识）
                Registry.Register("repro.grant_identities", c => EffectStepResult.Completed());
                var initExec = new EffectTreeExecutor(State, Registry);
                string initNode = initExec.CreateRoot(EffectSpec.Create("repro.grant_identities", playerId: 1));
                var factory = new ItemZoneStateFactory();

                var p1Active = State.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.entrepreneur_active" && z.OwnerPlayerId == 1);
                Assert.That(factory.TryCreateGrantedItem(State, initNode, "repro.m13", MartinDefinitionId,
                    "entrepreneur.ability_card", p1Active.ZoneId, ItemSubjectRef.Player(1), out string martinId, out string err), Is.True, err);
                foreach (var zone in pack.ActiveDefinitions.Single(d => d.DefinitionId == MartinDefinitionId).CardZones)
                    Assert.That(factory.TryCreateCardZone(State, martinId, zone, out _, out err), Is.True, err);

                var p2Active = State.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.entrepreneur_active" && z.OwnerPlayerId == 2);
                Assert.That(factory.TryCreateGrantedItem(State, initNode, "repro.p09", PaulDefinitionId,
                    "entrepreneur.ability_card", p2Active.ZoneId, ItemSubjectRef.Player(2), out string paulId, out err), Is.True, err);
                foreach (var zone in pack.ActiveDefinitions.Single(d => d.DefinitionId == PaulDefinitionId).CardZones)
                    Assert.That(factory.TryCreateCardZone(State, paulId, zone, out _, out err), Is.True, err);

                var p2Rewards = State.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.player_rewards" && z.OwnerPlayerId == 2);
                Assert.That(factory.TryCreateGrantedItem(State, initNode, "repro.m01", M01DefinitionId,
                    "core.award_card", p2Rewards.ZoneId, ItemSubjectRef.Player(2), out string m01Id, out err), Is.True, err);
                State.ItemZones.Items.Single(i => i.ItemId == m01Id).ControllerSubject = ItemSubjectRef.Player(2);
                Assert.That(initExec.RunUntilQuiescent().Faulted, Is.False, State.EffectRuntime.LastFaultMessage);

                SetPlayerWindow(5, actionRound, 2);

                Session = new GameSession(State);
                Session.RegisterHandler(new PreparePaymentDraftCommandHandler(Registry));
                Session.RegisterHandler(new BuildFacilityCommandHandler(new BuildFacilityService(), new RoundAdvanceService(), Registry));
                Session.RegisterHandler(new AnswerInteractionCommandHandler(Registry));
                Session.RegisterHandler(new InvokeSettlementOptionCommandHandler(Registry, new RoundExecutionService(Registry)));
                Port = new ReproPort(this);
                Refresh();
            }

            public void AdvanceToActionRound2ForPaul()
            {
                State.Round = 5;
                State.ActionRound = 2;
                State.Phase = GamePhase.ActionRound2;
                foreach (var p in State.Players)
                {
                    p.RemainingMainActionsThisTurn = 1;
                    p.RestrictedMainActionsThisTurn = 0;
                    p.CompletedMainActionsThisTurn = 0;
                    p.ActedMainActionThisTurn = false;
                    p.UsedCharacterThisTurn = false;
                    p.MainActionBudgetBatches = null;
                }
                SetPlayerWindow(5, 2, 2);
                Refresh();
            }

            private void SetPlayerWindow(int round, int actionRound, int playerId)
            {
                var runtime = State.EffectRuntime;
                runtime.MainNodes.Clear();
                runtime.OperationWindows.Clear();
                runtime.ActiveMainNodeId = string.Empty;
                var builder = new RoundMainChainBuilder();
                var order = new List<int> { 1, 2, 3 };
                var chain = builder.Build(State.GameId, builder.CreateRoundExecutionId(State.GameId, round, order), round, order, 1);
                var window = chain.Nodes.Single(node => node.NodeTypeId == RoundMainlineNodeTypeIds.PlayerActionWindow &&
                    node.ActionRound == actionRound && node.PlayerId == playerId);
                foreach (var node in chain.Nodes.Where(node => node.MainlineIndex < window.MainlineIndex))
                    node.Status = EffectNodeStatus.Completed;
                runtime.CurrentRoundExecutionId = chain.RoundExecutionId;
                runtime.CurrentRoundNumber = round;
                runtime.CurrentRoundStartPlayerId = 1;
                runtime.PlayerOrderSnapshot = order;
                runtime.FirstMainNodeId = chain.FirstNodeId;
                runtime.MainNodes.AddRange(chain.Nodes);
                runtime.ActiveMainNodeId = window.NodeId;
                window.Status = EffectNodeStatus.Ready;
                var validation = new RoundExecutionService(Registry).Advance(State);
                Assert.That(validation.IsValid, Is.True, validation.Reason);
            }

            private void Relocate(ItemInstanceState item, string targetZoneId)
            {
                foreach (var order in State.ItemZones.Orders)
                    if (order.ItemIds.Remove(item.ItemId)) order.OrderRevision++;
                item.ZoneId = targetZoneId;
                item.SlotId = "";
                var targetOrder = State.ItemZones.Orders.SingleOrDefault(o => o.ZoneId == targetZoneId);
                if (targetOrder != null) { targetOrder.ItemIds.Add(item.ItemId); targetOrder.OrderRevision++; }
            }

            public BuildInteraction StartMainBuildWorkflow()
            {
                var workflow = new BuildInteraction(this, Port, View, new InteractionFlowCoordinator(), () => true, _ => { });
                workflow.GetVisibleState = () => Visible;
                workflow.Begin();
                return workflow;
            }

            public void InvokeSettlementAndAllocate(CharacterSettlementOption option, string resourceKey, int amount)
            {
                var invokeResult = Session.Submit(new GameCommand
                {
                    Kind = GameCommandKind.InvokeSettlementOption,
                    PlayerId = 2,
                    Parameters = new Dictionary<string, string>
                    {
                        ["optionId"] = option.OptionId,
                        ["expectedRevision"] = State.EffectRuntime.StateRevision.ToString(CultureInfo.InvariantCulture)
                    }
                });
                Assert.That(invokeResult.Succeeded, Is.True, invokeResult.LogMessage);
                Refresh();

                var req = VisibleInteractionRequestSource.Read(null, Visible, 2)
                    .Single(r => r.Status == "open" && r.InteractionTypeId == ResourcePaymentSubstitutionEffectExecutor.InteractionTypeId);
                var proj = InteractionRequestProjector.ProjectForPlayer(req, 2);
                string encoded = resourceKey + "=" + amount.ToString(CultureInfo.InvariantCulture);
                var answer = EffectInteractionCommands.Answer(proj, 2, null);
                answer.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = encoded;
                var ansResult = Session.Submit(answer);
                Assert.That(ansResult.Succeeded, Is.True, ansResult.LogMessage);
                Refresh();
            }

            public void SelectResourcesPaymentAndConfirmPlacement(BuildInteraction workflow, int slotIndex)
            {
                Assert.That(workflow.TryPreparePayment(BuildFacilityService.PaymentModeResources), Is.True);
                workflow.Confirm();
                var placeReq = VisibleInteractionRequestSource.Read(null, Visible, 2)
                    .Single(r => r.Status == "open" && r.InteractionTypeId == "facility.build.placement");
                string slotCandidate = placeReq.CandidateIds.FirstOrDefault(id => id.Contains(slotIndex.ToString(CultureInfo.InvariantCulture)))
                    ?? placeReq.CandidateIds[slotIndex];
                var proj = InteractionRequestProjector.ProjectForPlayer(placeReq, 2);
                var ans = Session.Submit(EffectInteractionCommands.Answer(proj, 2, new[] { slotCandidate }));
                Assert.That(ans.Succeeded, Is.True, ans.LogMessage);
                Refresh();
            }

            public void Refresh()
            {
                Visible = Session.ProjectFor(GameStateViewer.Player(2));
                Public = (GameState)Type.GetType("YC.Presentation.PlayerUiReadStateFactory, Assembly-CSharp", true)
                    .GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new object[] { State, Visible, 2 });
                Assert.That(Public, Is.Not.Null);
            }
        }

        private sealed class ReproPort : IGameCommandPort
        {
            private readonly ReproFixture fixture;
            public ReproPort(ReproFixture fixture) { this.fixture = fixture; }
            public WorkflowSubmissionResult Submit(GameCommand command)
            {
                var result = fixture.Session.Submit(command);
                fixture.Refresh();
                return new WorkflowSubmissionResult(result, result.Succeeded);
            }
        }

        private sealed class ReproView : ITurnActionView
        {
            public BuildFacilityDraftViewModel Last { get; private set; }
            public string LastPrompt { get; private set; }
            public void SetHighlights(IReadOnlyList<WorkflowHighlight> highlights) { }
            public void ClearHighlights() { }
            public void RefreshFromState() { }
            public void ShowPrompt(string message) { LastPrompt = message; }
            public void RefreshInformation() { }
            public void RefreshActionPanel() { }
            public void ShowPendingChoice() { }
            public void CompleteMainActionPresentation(string name) { }
            public void ShowBuildFacilityDraft(BuildFacilityDraftViewModel model) { Last = model; }
            public void HideBuildFacilityDraft() { }
            public void ShowCityStyleOptions(CityStyleOptionsViewModel model) { }
        }
    }
}
