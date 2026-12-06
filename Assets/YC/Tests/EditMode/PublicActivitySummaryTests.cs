using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Presentation;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Presentation.Workflows;

namespace YC.Tests.EditMode
{
    public sealed class PublicActivitySummaryTests
    {
        private GameObject hud;
        private Component frame;
        private static Type FrameType => Type.GetType("YC.Presentation.GameplayHudFrame, Assembly-CSharp", true);

        private static object Call(object target, string method, params object[] args) =>
            target.GetType().GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(target, args);

        private static T Field<T>(object target, string name) =>
            (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);

        [SetUp]
        public void SetUp()
        {
            hud = UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(
                "Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab"));
            frame = hud.GetComponentInChildren(FrameType, true);
            if ((Component)FrameType.GetProperty("Active").GetValue(null) != frame) Call(frame, "Awake");
        }

        [TearDown]
        public void TearDown() => UnityEngine.Object.DestroyImmediate(hud);

        [Test]
        public void SetSettlementButtonsVisible_KeepsSummaryActiveAndRightAlignsWhenVisible()
        {
            var longSummaryGo = Field<GameObject>(frame, "longSummary");
            var summaryText = Field<Text>(frame, "summaryText");
            var defaultAlign = summaryText.alignment;

            Assert.That(longSummaryGo.activeSelf, Is.True);

            Call(frame, "SetSettlementButtonsVisible", true);
            Assert.That(longSummaryGo.activeSelf, Is.True);
            Assert.That(summaryText.alignment, Is.EqualTo(TextAnchor.MiddleRight));

            Call(frame, "SetSettlementButtonsVisible", false);
            Assert.That(longSummaryGo.activeSelf, Is.True);
            Assert.That(summaryText.alignment, Is.EqualTo(defaultAlign));
        }

        [Test]
        public void ProjectorAndSummary_ClassifyAllOtherPlayerActivityCategories()
        {
            var action = CreateActionModel(hasLocalPlayer: true, PlayerColor.Blue, canEnd: false);

            var state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            AssertSummary(state, action, 1, PublicActivityKind.MainActionSelect, "红色玩家正在执行主要行动");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: false);
            AssertSummary(state, action, 1, PublicActivityKind.ActionWindowIdle, "红色玩家正在行动");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "n.build",
                EffectTypeId = FacilityEntryEffectTypeIds.Build,
                PlayerId = 2,
                Status = EffectNodeStatus.Running,
                Payment = new ResourcePaymentRuntimeState
                {
                    OwnerEffectId = "n.build",
                    PlayerId = 2,
                    Preparation = new PreparedActionPaymentContext { ActionKind = "build", TargetId = "secret.facility.01" }
                }
            });
            AssertSummary(state, action, 1, PublicActivityKind.BuildFacility, "红色玩家正在执行建设");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "n.move",
                EffectTypeId = CityMoveEffectTypeIds.Move,
                PlayerId = 2,
                Status = EffectNodeStatus.Blocked
            });
            AssertSummary(state, action, 1, PublicActivityKind.MoveCity, "红色玩家正在移动城市");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "n.explore",
                EffectTypeId = ExplorationEffectTypeIds.Explore,
                PlayerId = 2,
                Status = EffectNodeStatus.Running
            });
            AssertSummary(state, action, 1, PublicActivityKind.Explore, "红色玩家正在执行探索");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "n.event",
                EffectTypeId = EventCardEffectTypeIds.Resolve,
                PlayerId = 2,
                Status = EffectNodeStatus.Blocked
            });
            AssertSummary(state, action, 1, PublicActivityKind.EventChoice, "红色玩家正在结算事件");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "n.inf",
                EffectTypeId = EffectTypeIds.PlaceInfluence,
                PlayerId = 2,
                Status = EffectNodeStatus.Running
            });
            AssertSummary(state, action, 1, PublicActivityKind.InfluenceOperation, "红色玩家正在执行影响力操作");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.CharacterUses.Add(new CharacterUseRuntimeState
            {
                UseId = "use.1",
                CardInstanceId = "secret.char.01",
                ExecutingPlayerId = 2,
                Finished = false,
                SelectionCancelled = false
            });
            AssertSummary(state, action, 1, PublicActivityKind.UseCharacterCard, "红色玩家正在使用角色牌");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "n.ent.up",
                EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise,
                PlayerId = 2,
                Status = EffectNodeStatus.Blocked
            });
            AssertSummary(state, action, 1, PublicActivityKind.EnterpriseUpgrade, "红色玩家正在选择企业升级");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "n.ent.sp",
                EffectTypeId = LuaDomainEffectTypeIds.ActivateEnterpriseSpecial,
                PlayerId = 2,
                Status = EffectNodeStatus.Blocked
            });
            AssertSummary(state, action, 1, PublicActivityKind.EnterpriseSpecial, "红色玩家正在选择企业特效");

            state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "n.quick",
                EffectTypeId = AbilityActionExecutor.TypeId,
                PlayerId = 2,
                Status = EffectNodeStatus.Running
            });
            AssertSummary(state, action, 1, PublicActivityKind.QuickAction, "红色玩家正在执行快速行动");

            state = CreateThreePlayerCleanupState(actingPlayerId: 2, activeTargetEffectId: string.Empty);
            AssertSummary(state, action, 1, PublicActivityKind.Cleanup, "红色玩家正在结算收尾阶段");

            state = CreateThreePlayerCleanupState(actingPlayerId: 2, activeTargetEffectId: "cleanup.effect.2");
            AssertSummary(state, action, 1, PublicActivityKind.CleanupEffect, "红色玩家正在结算收尾效果");
        }

        [Test]
        public void ProjectorAndSummary_HandleParallelAndThirdPartyResponseAndLocalCleanup()
        {
            var action = CreateActionModel(hasLocalPlayer: true, PlayerColor.Blue, canEnd: false);

            var coverState = CreateThreePlayerBaseState(GamePhase.CharacterCover);
            coverState.EffectRuntime.OperationWindowSchemaVersion = OperationWindowService.SchemaVersion;
            coverState.EffectRuntime.OperationWindows.Add(new OperationWindowState
            {
                OperationWindowId = "win.cover",
                WindowKind = RoundMainlineNodeTypeIds.CharacterCover,
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 1,
                AuthorizedPlayerIds = { 1, 2, 3 },
                AvailablePlayerIds = { 2, 3 }
            });
            AssertSummary(coverState, action, 1, PublicActivityKind.CharacterCover, "等待红色玩家、绿色玩家盖放角色牌");

            var collectState = CreateThreePlayerBaseState(GamePhase.ResourceCollection);
            collectState.EffectRuntime.OperationWindowSchemaVersion = OperationWindowService.SchemaVersion;
            collectState.EffectRuntime.OperationWindows.Add(new OperationWindowState
            {
                OperationWindowId = "win.collect",
                WindowKind = RoundMainlineNodeTypeIds.Collection,
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 1,
                AuthorizedPlayerIds = { 1, 2, 3 },
                AvailablePlayerIds = { 2, 3 }
            });
            AssertSummary(collectState, action, 1, PublicActivityKind.ResourceCollection, "等待红色玩家、绿色玩家完成采集");

            var responseState = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            responseState.EffectRuntime.InteractionRequests.Add(new InteractionRequest
            {
                RequestId = "req.3",
                InteractionTypeId = "lua.choice",
                AnsweringPlayerId = 3,
                Status = "open"
            });
            AssertSummary(responseState, action, 1, PublicActivityKind.WaitingResponse, "等待绿色玩家响应效果");

            responseState.EffectRuntime.InteractionRequests[0].AnsweringPlayerId = 1;
            AssertSummary(responseState, action, 1, PublicActivityKind.WaitingResponse, "等待你响应效果");

            var cleanupRequired = CreateThreePlayerCleanupState(actingPlayerId: 1, activeTargetEffectId: string.Empty);
            AddCleanupEntries(cleanupRequired, 1, SettlementWholeEffectPolicy.Required, SettlementWholeEffectPolicy.Optional);
            AssertSummary(cleanupRequired, action, 1, PublicActivityKind.Cleanup, "收尾阶段：请先点击左侧按钮结算必结效果（剩1项）");

            var cleanupOptionalOnly = CreateThreePlayerCleanupState(actingPlayerId: 1, activeTargetEffectId: string.Empty);
            AddCleanupEntries(cleanupOptionalOnly, 1, SettlementWholeEffectPolicy.Optional);
            AssertSummary(cleanupOptionalOnly, action, 1, PublicActivityKind.Cleanup, "收尾阶段：可点左侧结算可选效果，或直接结束行动");
        }

        [Test]
        public void Projector_NeverLeaksCardOrFacilityDefinitionIds()
        {
            var action = CreateActionModel(hasLocalPlayer: true, PlayerColor.Blue, canEnd: false);
            var state = CreateThreePlayerActionState(actingPlayerId: 2, hasBudget: true);
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "secret.effect.node",
                EffectTypeId = LuaDomainEffectTypeIds.UpgradeEnterprise,
                PlayerId = 2,
                Status = EffectNodeStatus.Blocked,
                Presentation = new EffectPresentationDefinition
                {
                    Started = new GameplayTextRef("secret.card.kaltsit")
                }
            });
            state.EffectRuntime.InteractionRequests.Add(new InteractionRequest
            {
                RequestId = "req.secret",
                InteractionTypeId = "enterprise.upgrade",
                AnsweringPlayerId = 2,
                Status = "open",
                CandidateIds = new List<string> { "secret.enterprise.rhine", "secret.facility.xyz" }
            });

            var activity = PublicActivityProjector.Project(state, GameStateViewer.Player(1));
            var view = new GameStateView
            {
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1,
                PublicActivity = activity
            };
            var text = ResolveSummaryViaFrame(state, view, action, string.Empty, "玩家{0}");

            Assert.That(activity.ActivityKind, Is.EqualTo(PublicActivityKind.EnterpriseUpgrade));
            Assert.That(text, Is.EqualTo("红色玩家正在选择企业升级"));
            Assert.That(text, Does.Not.Contain("secret"));
            Assert.That(text, Does.Not.Contain("kaltsit"));
            Assert.That(text, Does.Not.Contain("rhine"));
        }

        private static void AssertSummary(
            GameState state,
            ActionPanelViewModel action,
            int viewerPlayerId,
            string expectedKind,
            string expectedText)
        {
            var activity = PublicActivityProjector.Project(state, GameStateViewer.Player(viewerPlayerId));
            Assert.That(activity.ActivityKind, Is.EqualTo(expectedKind));
            var view = new GameStateView
            {
                ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = viewerPlayerId,
                PublicActivity = activity
            };
            var summary = ResolveSummaryViaFrame(state, view, action, "fallback", "玩家{0}");
            Assert.That(summary, Is.EqualTo(expectedText));
        }

        private static string ResolveSummaryViaFrame(
            GameState state,
            GameStateView publicState,
            ActionPanelViewModel action,
            string endUnavailableReason,
            string unnamedFormat)
        {
            var method = FrameType.GetMethod("ResolveSummaryText", BindingFlags.Static | BindingFlags.NonPublic);
            return (string)method.Invoke(null, new object[] { state, publicState, action, endUnavailableReason, unnamedFormat });
        }

        private static GameState CreateThreePlayerBaseState(GamePhase phase)
        {
            var state = new GameState { Phase = phase, Round = 1 };
            state.Players.Add(new PlayerState { PlayerId = 1, Name = "蓝色玩家", Color = PlayerColor.Blue });
            state.Players.Add(new PlayerState { PlayerId = 2, Name = "红色玩家", Color = PlayerColor.Red });
            state.Players.Add(new PlayerState { PlayerId = 3, Name = "绿色玩家", Color = PlayerColor.Green });
            return state;
        }

        private static GameState CreateThreePlayerActionState(int actingPlayerId, bool hasBudget)
        {
            var state = CreateThreePlayerBaseState(GamePhase.ActionRound1);
            state.CurrentPlayerId = actingPlayerId;
            var actor = state.FindPlayer(actingPlayerId);
            actor.RemainingMainActionsThisTurn = hasBudget ? 1 : 0;
            actor.ActedMainActionThisTurn = !hasBudget;
            state.EffectRuntime.OperationWindowSchemaVersion = OperationWindowService.SchemaVersion;
            state.EffectRuntime.OperationWindows.Add(new OperationWindowState
            {
                OperationWindowId = "win.action." + actingPlayerId,
                WindowKind = RoundMainlineNodeTypeIds.PlayerActionWindow,
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 1,
                AuthorizedPlayerIds = { actingPlayerId },
                AvailablePlayerIds = { actingPlayerId }
            });
            return state;
        }

        private static GameState CreateThreePlayerCleanupState(int actingPlayerId, string activeTargetEffectId)
        {
            var state = CreateThreePlayerBaseState(GamePhase.Cleanup);
            state.CurrentPlayerId = actingPlayerId;
            state.EffectRuntime.OperationWindowSchemaVersion = OperationWindowService.SchemaVersion;
            state.EffectRuntime.OperationWindows.Add(new OperationWindowState
            {
                OperationWindowId = "win.cleanup." + actingPlayerId,
                WindowKind = RoundMainlineNodeTypeIds.PlayerCleanupWindow,
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 1,
                AuthorizedPlayerIds = { actingPlayerId },
                AvailablePlayerIds = { actingPlayerId }
            });
            state.EffectRuntime.ActiveSettlementWindowId = "settle." + actingPlayerId;
            state.EffectRuntime.EffectNodes.Add(new EffectNodeRuntimeState
            {
                EffectId = "cleanup.owner." + actingPlayerId,
                EffectTypeId = RoundMainlineNodeTypeIds.PlayerCleanupWindow,
                PlayerId = actingPlayerId,
                Status = EffectNodeStatus.Blocked,
                SettlementWindow = new SettlementWindowRuntimeState
                {
                    Context = new SettlementWindowContext
                    {
                        Id = "settle." + actingPlayerId,
                        Kind = SettlementEntryService.PlayerCleanup,
                        OwnerEffectId = "cleanup.owner." + actingPlayerId,
                        PlayerId = actingPlayerId
                    },
                    ActiveTargetEffectId = activeTargetEffectId ?? string.Empty
                }
            });
            return state;
        }

        private static void AddCleanupEntries(GameState state, int playerId, params SettlementWholeEffectPolicy[] policies)
        {
            var window = SettlementHostProtocol.FindActiveWindow(state);
            for (int i = 0; i < policies.Length; i++)
            {
                window.Entries.Add(new SettlementEntryRuntimeState
                {
                    OptionId = "opt." + playerId + "." + i,
                    EntryKind = SettlementEntryService.CleanupOrder,
                    SettlementState = "available",
                    WholeEffectPolicy = policies[i],
                    RegistrationSequence = i
                });
            }
        }

        private static ActionPanelViewModel CreateActionModel(bool hasLocalPlayer, PlayerColor localColor, bool canEnd) =>
            new ActionPanelViewModel(
                YC.Presentation.Workflows.InteractionMode.ChooseAction,
                string.Empty,
                string.Empty,
                string.Empty,
                hasLocalPlayer,
                localColor,
                0,
                false,
                false,
                false,
                false,
                false,
                false,
                false,
                canEnd,
                !canEnd);
    }
}
