using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.SceneManagement;
using YC.Domain.Cards;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Tests.EditMode
{
    public sealed class GameplayFeedbackTests
    {
        private GameObject hud;
        private Component frame;
        private Component registry;
        private static Type Runtime(string name) => Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);
        private static object Call(object target, string method, params object[] args) =>
            target.GetType().GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(target, args);
        private static T Get<T>(object target, string name) => (T)target.GetType().GetProperty(name).GetValue(target);
        private static T Field<T>(object target, string name) => (T)target.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);

        [SetUp] public void SetUp()
        {
            hud = UnityEngine.Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(
                "Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab"));
            frame = hud.GetComponentInChildren(Runtime("GameplayHudFrame"), true);
            registry = hud.GetComponentInChildren(Runtime("GameplayDialogRegistry"), true);
            if ((Component)Runtime("GameplayHudFrame").GetProperty("Active").GetValue(null) != frame) Call(frame, "Awake");
        }

        [TearDown] public void TearDown() => UnityEngine.Object.DestroyImmediate(hud);

        [Test] public void Feedback_UsesExistingSummary_AndExpiresBackToPendingSummary()
        {
            var longText = Field<Text>(frame, "summaryText");
            var shortText = Field<Text>(frame, "shortSummaryText");
            var nodeCount = hud.GetComponentsInChildren<Transform>(true).Length;
            Call(frame, "SetInteractionMessage", "支付失败", "请选择地图目标");
            Assert.That(longText.text, Does.Contain("支付失败").And.Contain("请选择地图目标"));
            Assert.That(shortText.text, Is.EqualTo(longText.text));
            Call(frame, "Refresh", null, null, null, null);
            Assert.That(Get<string>(frame, "InteractionMessage"), Does.Contain("支付失败"));
            frame.GetType().GetField("interactionMessageExpiresAt", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(frame, -1f);
            Call(frame, "UpdateInteractionMessage", true);
            Assert.That(longText.text, Does.Contain("支付失败"), "地图确认期间保留反馈。");
            frame.GetType().GetField("interactionMessageExpiresAt", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(frame, -1f);
            Call(frame, "UpdateInteractionMessage", false);
            Assert.That(Get<string>(frame, "InteractionMessage"), Is.Empty);
            Assert.That(longText.text, Does.Not.Contain("支付失败"));
            Assert.That(hud.GetComponentsInChildren<Transform>(true).Length, Is.EqualTo(nodeCount));
        }

        [Test] public void EventMapSelection_UsesHudSuspension_AndRestoresWithoutSubmitting()
        {
            Call(frame, "SetRequest", "event-map-selection", 1);
            var parent = Get<RectTransform>(frame, "ContentRect");
            var dialog = Activator.CreateInstance(Runtime("EventChoiceDialog"), registry, new Func<RectTransform>(() => parent));
            var submitted = 0;
            var card = new EventCardDefinition { CardId = "feedback-test", Name = "事件测试",
                EventChoiceSchemaVersion = 1, Choices = { new EventCardChoice {
                    ChoiceId = "feedback-choice", Description = "执行选项", Script = "fixture/choice.lua", Version = "1.0.0",
                    Button = new EventCardChoiceButton { TopPercent = 10, BottomPercent = 90 } } } };
            Call(dialog, "ShowEventCardOptionsWithStableIds", card, "", new Action<string>(_ => submitted++));
            var view = parent.GetComponentInChildren(Runtime("EventChoiceDialogView"), true);
            Assert.That(view.gameObject.activeSelf, Is.True);
            Call(dialog, "SuspendForMapInteraction");
            Assert.That(view.gameObject.activeSelf, Is.False, "整个效果页退出命中，地图可以接收点击。");
            Assert.That(Runtime("GameplayHudFrame").GetProperty("EffectInputSuspended").GetValue(null),
                Is.False, "为地图选点让出空间时必须保留效果输入。");
            Assert.That(submitted, Is.Zero);
            Call(frame, "SuspendEffectForInformation");
            Assert.That(Runtime("GameplayHudFrame").GetProperty("EffectInputSuspended").GetValue(null),
                Is.True, "转为查看资料时暂停地图提交。");
            Call(dialog, "SuspendForMapInteraction");
            Get<Button>(frame, "FoldButton").onClick.Invoke();
            Assert.That(view.gameObject.activeSelf, Is.True);
            Assert.That(submitted, Is.Zero);
            Call(dialog, "SuspendForMapInteraction");
            Call(frame, "SetRequest", "different-request", 2);
            Get<Button>(frame, "FoldButton").onClick.Invoke();
            Assert.That(view.gameObject.activeSelf, Is.False, "不能恢复上一请求的窗口。");
            Call(dialog, "Hide");
        }

        [TestCase("SampleScene")] [TestCase("ThreePlayerScene")]
        public void ActualScene_UsesCleanSharedHudAndValidDialogReferences(string name)
        {
            var path = "Assets/Scenes/" + name + ".unity";
            var scene = SceneManager.GetSceneByPath(path);
            var wasLoaded = scene.IsValid() && scene.isLoaded;
            if (!wasLoaded) scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            try
            {
                var sceneHud = scene.GetRootGameObjects().SelectMany(root =>
                    root.GetComponentsInChildren(Runtime("GameplayInteractionHudView"), true)).Single();
                var args = new object[] { null };
                Assert.That(Call(sceneHud, "TryValidateConfiguration", args), Is.True, args[0] as string);
                var source = Get<Component>(sceneHud, "DialogRegistry");
                foreach (var property in new[] { "EffectDialogShellPrefab", "EventChoiceDialogPrefab", "CardPickerPrefab", "CardViewerPrefab" })
                {
                    var page = Get<Component>(source, property);
                    Assert.That(Call(page, "TryValidateConfiguration", args), Is.True, property + ": " + args[0]);
                    foreach (var node in page.GetComponentsInChildren<Transform>(true))
                        Assert.That(GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(node.gameObject), Is.Zero);
                }
                foreach (var node in sceneHud.GetComponentsInChildren<Transform>(true))
                {
                    Assert.That(node.name, Is.Not.EqualTo("Prompt Bounds"));
                    Assert.That(GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(node.gameObject), Is.Zero);
                }
            }
            finally { if (!wasLoaded) EditorSceneManager.CloseScene(scene, true); }
        }

        [Test] public void Feedback_UsesFiveSecondInteractionMessageDuration()
        {
            var frameType = Runtime("GameplayHudFrame");
            var duration = (float)frameType.GetField("InteractionMessageDurationSeconds",
                BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            Assert.That(duration, Is.EqualTo(5f));

            var expiresAtField = frameType.GetField("interactionMessageExpiresAt",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Call(frame, "SetInteractionMessage", "支付失败", null);
            var remaining = (float)expiresAtField.GetValue(frame) - Time.unscaledTime;
            Assert.That(remaining, Is.InRange(4.5f, 5.1f));

            expiresAtField.SetValue(frame, Time.unscaledTime - 1f);
            Call(frame, "UpdateInteractionMessage", true);
            var refreshedRemaining = (float)expiresAtField.GetValue(frame) - Time.unscaledTime;
            Assert.That(refreshedRemaining, Is.InRange(4.5f, 5.1f));
        }

        [Test] public void TurnTag_IsDrivenByOpenOperationWindowsAndFallsBackToCurrentPlayer()
        {
            var frameType = Runtime("GameplayHudFrame");
            var label = Field<Text>(frame, "turnTagText");
            var refresh = frameType.GetMethod("Refresh");
            var actionModel = CreateActionPanelModel(refresh.GetParameters()[1].ParameterType, true, PlayerColor.Blue);
            var colorMethod = Runtime("UiTheme").GetMethod("GetPlayerColor");
            Color PlayerColorFor(PlayerColor color) => (Color)colorMethod.Invoke(null, new object[] { color, 1f });

            var localText = Field<string>(frame, "localTurnText");
            var waitingText = Field<string>(frame, "waitingTurnText");
            var otherFormat = Field<string>(frame, "otherPlayerTurnFormat");

            var state = new GameState { Phase = GamePhase.ActionRound1, Round = 1 };
            state.Players.Add(new PlayerState { PlayerId = 1, Name = "本机玩家", Color = PlayerColor.Blue });
            state.Players.Add(new PlayerState { PlayerId = 2, Name = "红色玩家", Color = PlayerColor.Red });
            state.Players.Add(new PlayerState { PlayerId = 3, Name = "绿色玩家", Color = PlayerColor.Green });
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            var defaultColor = (Color)Field<Color?>(frame, "turnTagDefaultColor").Value;

            // 未启用操作窗口的旧夹具保留 CurrentPlayerId 回退。
            state.CurrentPlayerId = 2;
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(string.Format(otherFormat, "红色玩家")));
            Assert.That(label.color, Is.EqualTo(PlayerColorFor(PlayerColor.Red)));

            state.CurrentPlayerId = 1;
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(localText));
            Assert.That(label.color, Is.EqualTo(defaultColor));

            // 启用操作窗口后完全由开放操作窗口驱动。
            state.EffectRuntime.OperationWindowSchemaVersion = OperationWindowService.SchemaVersion;
            state.CurrentPlayerId = 2;
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(waitingText));
            Assert.That(label.color, Is.EqualTo(defaultColor));

            // 单人入场窗口（CurrentPlayerId 为 -1）按窗口玩家显示。
            state.CurrentPlayerId = -1;
            var entranceWindow = new OperationWindowState
            {
                OperationWindowId = "win.entrance.2",
                WindowKind = "entrance_player",
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 1,
                AuthorizedPlayerIds = { 2 },
                AvailablePlayerIds = { 2 }
            };
            state.EffectRuntime.OperationWindows.Add(entranceWindow);
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(string.Format(otherFormat, "红色玩家")));
            Assert.That(label.color, Is.EqualTo(PlayerColorFor(PlayerColor.Red)));

            entranceWindow.AuthorizedPlayerIds = new System.Collections.Generic.List<int> { 1 };
            entranceWindow.AvailablePlayerIds = new System.Collections.Generic.List<int> { 1 };
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(localText));
            Assert.That(label.color, Is.EqualTo(defaultColor));

            // 主行动窗被 required_response 子窗暂停时，显示正在响应的他人而非 CurrentPlayerId。
            state.EffectRuntime.OperationWindows.Clear();
            state.CurrentPlayerId = 1;
            state.EffectRuntime.OperationWindows.Add(new OperationWindowState
            {
                OperationWindowId = "win.main.1",
                WindowKind = RoundMainlineNodeTypeIds.PlayerActionWindow,
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 2,
                AuthorizedPlayerIds = { 1 },
                AvailablePlayerIds = new System.Collections.Generic.List<int>()
            });
            state.EffectRuntime.OperationWindows.Add(new OperationWindowState
            {
                OperationWindowId = "win.resp.2",
                ParentOperationWindowId = "win.main.1",
                WindowKind = OperationWindowService.RequiredResponse,
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 3,
                AuthorizedPlayerIds = { 2 },
                AvailablePlayerIds = { 2 }
            });
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(string.Format(otherFormat, "红色玩家")));
            Assert.That(label.color, Is.EqualTo(PlayerColorFor(PlayerColor.Red)));

            // 并行窗口（盖牌/采集/选企业）：本机可操作显示“轮到你行动”；多人等待显示“等待其他玩家”；仅剩 1 名他人显示该玩家名。
            state.EffectRuntime.OperationWindows.Clear();
            state.CurrentPlayerId = -1;
            var coverWindow = new OperationWindowState
            {
                OperationWindowId = "win.cover",
                WindowKind = RoundMainlineNodeTypeIds.CharacterCover,
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 4,
                AuthorizedPlayerIds = { 1, 2, 3 },
                AvailablePlayerIds = { 1, 2, 3 }
            };
            state.EffectRuntime.OperationWindows.Add(coverWindow);
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(localText));
            Assert.That(label.color, Is.EqualTo(defaultColor));

            coverWindow.AvailablePlayerIds = new System.Collections.Generic.List<int> { 2, 3 };
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(waitingText));
            Assert.That(label.color, Is.EqualTo(defaultColor));

            coverWindow.AvailablePlayerIds = new System.Collections.Generic.List<int> { 2 };
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(string.Format(otherFormat, "红色玩家")));
            Assert.That(label.color, Is.EqualTo(PlayerColorFor(PlayerColor.Red)));

            // 开放窗口 AvailablePlayerIds 为空时回退 AuthorizedPlayerIds。
            state.EffectRuntime.OperationWindows.Clear();
            state.EffectRuntime.OperationWindows.Add(new OperationWindowState
            {
                OperationWindowId = "win.effect.3",
                WindowKind = "effect_input",
                Lifecycle = OperationWindowLifecycle.Open,
                OpenedOrdinal = 5,
                AuthorizedPlayerIds = { 3 },
                AvailablePlayerIds = new System.Collections.Generic.List<int>()
            });
            refresh.Invoke(frame, new[] { state, actionModel, string.Empty, null, null });
            Assert.That(label.text, Is.EqualTo(string.Format(otherFormat, "绿色玩家")));
            Assert.That(label.color, Is.EqualTo(PlayerColorFor(PlayerColor.Green)));
        }

        private static object CreateActionPanelModel(Type modelType, bool hasLocalPlayer, PlayerColor localColor)
        {
            var ctor = modelType.GetConstructors()[0];
            var parameters = ctor.GetParameters();
            var args = new object[parameters.Length];
            for (var i = 0; i < args.Length; i++)
            {
                var type = parameters[i].ParameterType;
                args[i] = type == typeof(string) ? string.Empty : Activator.CreateInstance(type);
                if (parameters[i].Name == "hasLocalPlayer") args[i] = hasLocalPlayer;
                if (parameters[i].Name == "localPlayerColor") args[i] = localColor;
            }
            return ctor.Invoke(args);
        }

        [Test] public void MobileCityConfirmation_RespectsSuppressMapClickAndSameFrameInput()
        {
            var controllerType = Runtime("MobileCityInteractionController");
            var displayType = Runtime("MapDisplayController");
            var go = new GameObject("MobileCityConfirmationTest");
            var displayGo = new GameObject("MapDisplayConfirmationTest");
            go.SetActive(false);
            displayGo.SetActive(false);
            try
            {
                var controller = go.AddComponent(controllerType);
                var display = displayGo.AddComponent(displayType);
                var router = new YC.Presentation.Workflows.InteractionRouter(_ => { });
                var targets = new ConfirmationScopeStub();
                router.Register(targets);
                router.OnLocationClicked("A", 1);
                Assert.That(router.HasPendingMapConfirmation, Is.True);

                controllerType.GetField("interactionRouter", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(controller, router);
                var frameField = controllerType.GetField("lastMapButtonInputFrame",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                var updateCancel = controllerType.GetMethod("UpdateEffectMapConfirmationCancellation",
                    BindingFlags.Instance | BindingFlags.NonPublic);

                frameField.SetValue(controller, Time.frameCount);
                Assert.That((bool)updateCancel.Invoke(controller, null), Is.False);
                Assert.That(router.HasPendingMapConfirmation, Is.True);

                frameField.SetValue(controller, -1);
                displayType.GetField("active", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, display);
                displayType.GetField("suppressClickThroughFrame", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(display, Time.frameCount + 1);
                Assert.That((bool)displayType.GetProperty("SuppressMapClick").GetValue(null), Is.True);
                Assert.That((bool)updateCancel.Invoke(controller, null), Is.False);
                Assert.That(router.HasPendingMapConfirmation, Is.True);
            }
            finally
            {
                displayType.GetField("active", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, null);
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(displayGo);
            }
        }

        private sealed class ConfirmationScopeStub : YC.Presentation.Workflows.InteractionBase, YC.Presentation.Workflows.IMapConfirmationScope
        {
            private readonly System.Collections.Generic.List<YC.Presentation.Workflows.WorkflowHighlight> targets =
                new System.Collections.Generic.List<YC.Presentation.Workflows.WorkflowHighlight>
                {
                    new YC.Presentation.Workflows.WorkflowHighlight(
                        YC.Presentation.Workflows.WorkflowHighlightTargetKind.Location,
                        "A",
                        YC.Presentation.Workflows.WorkflowHighlightSemantic.MoveTarget)
                };
            public string MapConfirmationScope => "stub:1:1";
            public override string Id => "stub.confirm";
            public override YC.Presentation.Workflows.InteractionPriority Priority => YC.Presentation.Workflows.InteractionPriority.PendingResolution;
            public override bool IsActive => true;
            public override YC.Presentation.Workflows.InteractionPresentation BuildPresentation() =>
                new YC.Presentation.Workflows.InteractionPresentation(targets, string.Empty, YC.Presentation.Workflows.InteractionMode.Busy);
            public override YC.Presentation.Workflows.InteractionResult OnLocationClicked(string id) => YC.Presentation.Workflows.InteractionResult.Consumed;
            public override YC.Presentation.Workflows.InteractionResult OnInfluenceSlotClicked(string id) => YC.Presentation.Workflows.InteractionResult.Consumed;
            public override YC.Presentation.Workflows.InteractionResult OnMobileCityClicked() => YC.Presentation.Workflows.InteractionResult.Consumed;
            public override YC.Presentation.Workflows.InteractionResult OnEscape() => YC.Presentation.Workflows.InteractionResult.Consumed;
            public override void Cancel() { }
        }
    }
}
