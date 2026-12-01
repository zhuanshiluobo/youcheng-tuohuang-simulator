using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using UnityEngine.UI;

namespace YC.Tests.PlayMode
{
    public sealed class GameplayHudFramePlayModeTests
    {
        [UnityTest]
        public IEnumerator LegacyBuildSupply_CanReceiveInputAboveNewSurfaceWithoutCoveringBars()
        {
            yield return PrepareLaunchContext();
            yield return SceneManager.LoadSceneAsync("SampleScene", LoadSceneMode.Single);
            yield return null;
            var hudType = Type.GetType("YC.Presentation.GameplayInteractionHudView, Assembly-CSharp", true);
            var hud = UnityEngine.Object.FindObjectOfType(hudType) as Component;
            Assert.That(hud, Is.Not.Null);
            var panel = Get<object>(hud, "BuildInfoPanel");
            var view = Get<object>(panel, "View");
            var root = Get<RectTransform>(view, "Root");
            var canvas = root.GetComponent<Canvas>();
            var raycaster = root.GetComponent<GraphicRaycaster>();
            var group = root.GetComponent<CanvasGroup>();
            Assert.That(canvas, Is.Not.Null);
            Assert.That(raycaster, Is.Not.Null);
            Assert.That(group, Is.Not.Null);
            Assert.That(canvas.sortingOrder, Is.GreaterThan(100));
            Assert.That(group.alpha, Is.EqualTo(0f), "非建设状态不应显示旧建设面板");
            view.GetType().GetMethod("SetLegacyVisible").Invoke(view, new object[] { true });
            Canvas.ForceUpdateCanvases();
            var slots = Get<Array>(view, "ExternalFacilitySlots");
            var firstSlot = slots.GetValue(0);
            var slotRoot = Get<RectTransform>(firstSlot, "Root");
            var position = RectTransformUtility.WorldToScreenPoint(raycaster.eventCamera,
                slotRoot.TransformPoint(slotRoot.rect.center));
            Assert.That(position.x, Is.InRange(0f, Screen.width), "设施供应槽不在屏幕内");
            Assert.That(position.y, Is.InRange(0f, Screen.height), "设施供应槽不在屏幕内");
            var hits = new List<RaycastResult>();
            EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = position }, hits);
            Assert.That(hits.Exists(hit => hit.gameObject.transform.IsChildOf(slotRoot)), Is.True,
                "旧设施供应槽无法接收输入");
            Assert.That(slots.Length, Is.EqualTo(6), "正式设施供应必须保留原六槽引用");
            for (var i = 0; i < slots.Length; i++)
            {
                var supplySlot = slots.GetValue(i);
                var supplyRoot = Get<RectTransform>(supplySlot, "Root");
                var supplyButton = Get<Button>(supplySlot, "Button");
                Assert.That(supplyButton, Is.Not.Null);
                Assert.That(supplyRoot.gameObject.activeInHierarchy, Is.True);
                Assert.That(supplyRoot.rect.width, Is.GreaterThan(0f));
                Assert.That(supplyRoot.rect.height, Is.GreaterThan(0f));
                var supplyPoint = RectTransformUtility.WorldToScreenPoint(raycaster.eventCamera,
                    supplyRoot.TransformPoint(supplyRoot.rect.center));
                hits.Clear();
                EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = supplyPoint }, hits);
                Assert.That(hits, Is.Not.Empty, "设施供应槽没有射线命中 #" + i);
                Assert.That(hits[0].gameObject.transform.IsChildOf(supplyRoot), Is.True,
                    "设施供应槽被布局或遮罩挡住 #" + i + "，首个命中：" + hits[0].gameObject.name +
                    "; screen=" + Screen.width + "x" + Screen.height + "; slotPoint=" + supplyPoint +
                    "; slotWorld=" + supplyRoot.position + "; scale=" + supplyRoot.lossyScale +
                    "; rootRect=" + root.rect + "; canvasMode=" + canvas.renderMode +
                    "; eventCamera=" + (raycaster.eventCamera == null ? "null" : raycaster.eventCamera.name));
            }
            var frame = Get<Component>(hud, "Frame");
            var settings = Get<Button>(frame, "SettingsButton");
            Assert.That(FirstHitAt(settings.transform as RectTransform), Is.SameAs(settings.gameObject),
                "建设临时层遮住顶栏");
            var end = Get<Button>(frame, "EndActionButton");
            Assert.That(FirstHitAt(end.transform as RectTransform), Is.SameAs(end.gameObject),
                "建设临时层遮住底栏");
            view.GetType().GetMethod("SetLegacyVisible").Invoke(view, new object[] { false });
        }

        [UnityTest]
        public IEnumerator ActualEffectShell_SettingsThenLog_RestoresAfterClosingLogController()
        {
            yield return PrepareLaunchContext();
            yield return SceneManager.LoadSceneAsync("SampleScene", LoadSceneMode.Single);
            yield return null;
            var hudType = Type.GetType("YC.Presentation.GameplayInteractionHudView, Assembly-CSharp", true);
            var settingsType = Type.GetType("YC.Presentation.GameSettingsMenuController, Assembly-CSharp", true);
            var hud = UnityEngine.Object.FindObjectOfType(hudType) as Component;
            var settings = UnityEngine.Object.FindObjectOfType(settingsType) as Component;
            Assert.That(hud, Is.Not.Null);
            Assert.That(settings, Is.Not.Null);
            var frame = Get<Component>(hud, "Frame");
            var frameType = frame.GetType();
            var content = Get<RectTransform>(frame, "ContentRect");
            frameType.GetMethod("SetRequest").Invoke(frame, new object[] { "hud-actual-effect", 10 });
            var registry = Get<object>(hud, "DialogRegistry");
            var shell = registry.GetType().GetMethod("InstantiateEffectDialogShell")
                .Invoke(registry, new object[] { content, true, true, false }) as Component;
            Assert.That(shell, Is.Not.Null, "实际 effect 弹窗源未实例化");
            Assert.That(shell.gameObject.activeInHierarchy, Is.True);
            var panel = Get<RectTransform>(shell, "Panel");
            shell.GetType().GetMethod("PrepareForUse").Invoke(shell, new object[]
            {
                "Effect Probe", "Effect Panel", panel.sizeDelta, panel.anchoredPosition, true
            });
            var originalPosition = panel.anchoredPosition;
            var dragEvent = new PointerEventData(EventSystem.current) { delta = new Vector2(120f, 80f) };
            ExecuteEvents.Execute(panel.gameObject, dragEvent, ExecuteEvents.dragHandler);
            Assert.That(panel.anchoredPosition, Is.EqualTo(originalPosition), "拖动弹窗标题或边缘改变了位置");
            Canvas.ForceUpdateCanvases();
            Assert.That(FirstHitAt(Get<Button>(frame, "SettingsButton").transform as RectTransform),
                Is.SameAs(Get<Button>(frame, "SettingsButton").gameObject), "effect 弹窗遮住顶栏");
            Assert.That(FirstHitAt(Get<Button>(frame, "EndActionButton").transform as RectTransform),
                Is.SameAs(Get<Button>(frame, "EndActionButton").gameObject), "effect 弹窗遮住底栏");
            var optionRow = shell.GetType().GetMethod("CreateEffectRow").Invoke(shell, null);
            var bindingType = optionRow.GetType().GetNestedType("Binding");
            var binding = Activator.CreateInstance(bindingType);
            void BindField(string name, object value) => bindingType.GetField(name).SetValue(binding, value);
            BindField("StableItemId", "hud-effect-focus");
            BindField("RequestId", "hud-actual-effect");
            BindField("Revision", 10);
            BindField("RowMode", Enum.Parse(optionRow.GetType().GetNestedType("Mode"), "ChoiceExecute"));
            BindField("RightStatus", Enum.Parse(optionRow.GetType().GetNestedType("Status"), "Use"));
            BindField("Enabled", true);
            BindField("Title", "逻辑条目焦点隔离");
            var bind = Array.Find(optionRow.GetType().GetMethods(), method => method.Name == "Bind" && method.GetParameters().Length == 4);
            bind.Invoke(optionRow, new object[] { binding, new Func<string, int, bool>((_, __) => true), null, new Action<string>(_ => { }) });
            var selectedOption = Get<Button>(optionRow, "StatusButton");
            EventSystem.current.SetSelectedGameObject(selectedOption.gameObject);
            Assert.That(EventSystem.current.currentSelectedGameObject,
                Is.SameAs(selectedOption.gameObject), "effect 选项无法取得焦点");

            var fold = Get<Button>(frame, "FoldButton");
            Assert.That(fold.interactable, Is.True);
            fold.onClick.Invoke();
            Assert.That(shell.gameObject.activeSelf, Is.False);
            settingsType.GetMethod("Open").Invoke(settings, null);
            yield return null;
            var settingsView = settingsType.GetField("view", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(settings);
            var actionLogButton = Get<Button>(settingsView, "ActionLogButton");
            actionLogButton.onClick.Invoke();
            yield return null;
            var log = settingsType.GetField("actionLogViewer", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(settings);
            Assert.That(Get<bool>(log, "IsOpen"), Is.True);
            frameType.GetMethod("SetRequest").Invoke(frame, new object[] { "hud-actual-effect", 11 });
            Assert.That(shell.gameObject.activeSelf, Is.False, "同一请求刷新后应保持收起");
            Assert.That(fold.interactable, Is.True, "从日志可直接展开原结算页");
            fold.onClick.Invoke();
            Assert.That(Get<bool>(log, "IsOpen"), Is.False, "资料 B 控制器应真正关闭");
            Assert.That(shell.gameObject.activeSelf, Is.True, "当前 effect 页应恢复");
            Assert.That(EventSystem.current.currentSelectedGameObject,
                Is.SameAs(selectedOption.gameObject), "恢复 effect 后未返回原选项焦点");
            Assert.That(Get<string>(optionRow, "ItemId"), Is.EqualTo("hud-effect-focus"), "收起/恢复不能重建并丢失实际逻辑条目绑定");
            frameType.GetMethod("ResumeEffectPage").Invoke(frame, null);
            Assert.That(shell.gameObject.activeSelf, Is.True, "已恢复页面再次请求恢复不能被收起");
            frameType.GetMethod("ClearRequest").Invoke(frame, null);
            UnityEngine.Object.Destroy(shell.gameObject);
        }

        [UnityTest]
        public IEnumerator EffectPage_CanSuspendBrowseTwoPagesAndRestoreOnlyCurrentRequest()
        {
            yield return PrepareLaunchContext();
            yield return SceneManager.LoadSceneAsync("SampleScene", LoadSceneMode.Single);
            yield return null;
            var hudType = Type.GetType("YC.Presentation.GameplayInteractionHudView, Assembly-CSharp", true);
            var hud = UnityEngine.Object.FindObjectOfType(hudType) as Component;
            Assert.That(hud, Is.Not.Null);
            var frame = Get<Component>(hud, "Frame");
            var type = frame.GetType();
            var content = Get<RectTransform>(frame, "ContentRect");
            var effect = new GameObject("Effect Probe", typeof(RectTransform));
            var informationA = new GameObject("Information A", typeof(RectTransform));
            var informationB = new GameObject("Information B", typeof(RectTransform));
            effect.transform.SetParent(content, false);
            informationA.transform.SetParent(content, false);
            informationB.transform.SetParent(content, false);
            var foldButton = Get<Button>(frame, "FoldButton");
            Assert.That(foldButton.interactable, Is.True, "没有前台页面时可收起主界面");
            type.GetMethod("SetRequest").Invoke(frame, new object[] { "hud-request", 7 });
            Assert.That(foldButton.interactable, Is.True, "纯地图请求保留主页面的按钮操作");
            type.GetMethod("ShowPage").Invoke(frame, new object[] { effect, true });
            Assert.That(foldButton.interactable, Is.True);
            type.GetMethod("SuspendEffectForInformation").Invoke(frame, null);
            Assert.That(effect.activeSelf, Is.False);
            type.GetMethod("ShowPage").Invoke(frame, new object[] { informationA, false });
            type.GetMethod("ShowPage").Invoke(frame, new object[] { informationB, false });
            Assert.That(informationA.activeSelf, Is.False);
            Assert.That(informationB.activeSelf, Is.True);
            type.GetMethod("SetRequest").Invoke(frame, new object[] { "hud-request", 8 });
            Assert.That(effect.activeSelf, Is.False, "同一请求刷新不应自动弹回 effect 页");
            Assert.That(informationB.activeSelf, Is.True);
            Assert.That(foldButton.interactable, Is.True);
            foldButton.onClick.Invoke();
            Assert.That(informationB.activeSelf, Is.False);
            Assert.That(effect.activeSelf, Is.True);
            foldButton.onClick.Invoke();
            type.GetMethod("ShowInformationPage").Invoke(frame, new object[] { informationB });
            type.GetMethod("SetRequest").Invoke(frame, new object[] { "hud-next", 9 });
            Assert.That(effect.activeSelf, Is.False, "旧请求页面应失效");
            Assert.That(foldButton.interactable, Is.False, "资料页不能恢复过期请求，也不能收起主页面");
            foldButton.onClick.Invoke();
            Assert.That(informationB.activeSelf, Is.True);
            Assert.That(Get<bool>(frame, "MainRegionsFolded"), Is.False);
            type.GetMethod("CloseInformationPage").Invoke(frame, new object[] { informationB });
            Assert.That(foldButton.interactable, Is.True, "新请求无页面时，按钮交还主界面");
            foldButton.onClick.Invoke();
            Assert.That(Get<bool>(frame, "MainRegionsFolded"), Is.True);
            Assert.That(effect.activeSelf, Is.False, "主页面操作不能恢复旧请求");
            type.GetMethod("ClearRequest").Invoke(frame, null);
            UnityEngine.Object.Destroy(effect);
            UnityEngine.Object.Destroy(informationA);
            UnityEngine.Object.Destroy(informationB);
        }

        [UnityTest]
        public IEnumerator FoldableStageAndFreePageTakePriorityOverAnAlreadyFoldedMainLayout()
        {
            yield return PrepareLaunchContext();
            yield return SceneManager.LoadSceneAsync("SampleScene", LoadSceneMode.Single);
            yield return null;
            var type = Type.GetType("YC.Presentation.GameplayHudFrame, Assembly-CSharp", true);
            var frame = UnityEngine.Object.FindObjectOfType(type) as Component;
            var fold = Get<Button>(frame, "FoldButton");
            fold.onClick.Invoke();
            Assert.That(Get<bool>(frame, "MainRegionsFolded"), Is.True);
            var stage = new GameObject("Stage", typeof(RectTransform));
            var info = new GameObject("Information", typeof(RectTransform));
            stage.transform.SetParent(Get<RectTransform>(frame, "ContentRect"), false);
            info.transform.SetParent(stage.transform.parent, false);
            type.GetMethod("ShowStagePage").Invoke(frame, new object[] { stage });
            type.GetMethod("ConfigureStagePageFolding").Invoke(frame, new object[] { stage, true });
            fold.onClick.Invoke();
            Assert.That(stage.activeSelf, Is.False);
            Assert.That(Get<bool>(frame, "MainRegionsFolded"), Is.True);
            type.GetMethod("ShowInformationPage").Invoke(frame, new object[] { info });
            Assert.That(fold.IsInteractable(), Is.True);
            Assert.That(stage.activeSelf, Is.False);
            var overlay = new GameObject("Independent inspection", typeof(RectTransform));
            overlay.transform.SetParent(stage.transform.parent, false);
            type.GetMethod("ShowInformationOverlay", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(frame, new object[] { overlay });
            fold.onClick.Invoke();
            Assert.That(info.activeInHierarchy, Is.False);
            Assert.That(overlay.activeInHierarchy, Is.False);
            Assert.That(stage.activeInHierarchy, Is.True);
            Assert.That(Get<bool>(frame, "MainRegionsFolded"), Is.True);
            type.GetMethod("ReleasePage").Invoke(frame, new object[] { stage });
            fold.onClick.Invoke();
            Assert.That(Get<bool>(frame, "MainRegionsFolded"), Is.False);
            UnityEngine.Object.Destroy(info);
            UnityEngine.Object.Destroy(overlay);
            UnityEngine.Object.Destroy(stage);
        }

        [UnityTest]
        public IEnumerator BothGameplayScenes_KeepBarsClickableAboveSettingsAndContent()
        {
#if UNITY_EDITOR
            var captureType = Type.GetType("YC.Presentation.Editor.GameplaySupplementalPageCapture, Assembly-CSharp-Editor", true);
            captureType.GetMethod("PrepareGameView", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            captureType.GetMethod("SelectSize", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { new Vector2Int(1920,1080) });
#endif
            foreach (var sceneName in new[] { "SampleScene", "ThreePlayerScene" })
            {
                yield return PrepareLaunchContext(sceneName);
                var load = SceneManager.LoadSceneAsync(sceneName, LoadSceneMode.Single);
                Assert.That(load, Is.Not.Null);
                yield return load;
                yield return null;
                Canvas.ForceUpdateCanvases();

                var hudType = Type.GetType("YC.Presentation.GameplayInteractionHudView, Assembly-CSharp", true);
                var settingsType = Type.GetType("YC.Presentation.GameSettingsMenuController, Assembly-CSharp", true);
                var hud = UnityEngine.Object.FindObjectOfType(hudType) as Component;
                var settings = UnityEngine.Object.FindObjectOfType(settingsType) as Component;
                Assert.That(hud, Is.Not.Null, sceneName);
                Assert.That(settings, Is.Not.Null, sceneName);
                var frame = Get<Component>(hud, "Frame");
                var validateArgs = new object[] { null };
                Assert.That((bool)frame.GetType().GetMethod("TryValidateConfiguration")
                    .Invoke(frame, validateArgs), Is.True, validateArgs[0] as string);
                Assert.That(UnityEngine.Object.FindObjectsOfType<EventSystem>(), Has.Length.EqualTo(1));

                var end = Get<Button>(frame, "EndActionButton");
                var settingsButton = Get<Button>(frame, "SettingsButton");
                var barCanvas = Get<Canvas>(frame, "BarCanvas");
                var actionPanel = Get<object>(hud, "ActionPanelView");
                Assert.That(end, Is.SameAs(Get<Button>(actionPanel, "EndRoundButton")));
                Assert.That(barCanvas.GetComponent<GraphicRaycaster>(), Is.Not.Null);
                Assert.That(FirstHitAt(settingsButton.transform as RectTransform),
                    Is.SameAs(settingsButton.gameObject), sceneName + " 顶栏设置输入命中错误");
                Assert.That(FirstHitAt(end.transform as RectTransform),
                    Is.SameAs(end.gameObject), sceneName + " 底栏结束行动输入命中错误");
                AssertContentBounds(Get<RectTransform>(frame, "TopBar"),
                    Get<RectTransform>(frame, "BottomBar"),
                    Get<RectTransform>(frame, "ContentRect"), barCanvas, sceneName);
                AssertMainSurfaceLayerOrder(frame, sceneName);

                settingsButton.onClick.Invoke();
                yield return null;
                Canvas.ForceUpdateCanvases();
                var settingsView = settingsType.GetField("view", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(settings);
                var actionLogButton = Get<Button>(settingsView, "ActionLogButton");
                var settingsOverlay = Get<GameObject>(settingsView, "OverlayObject");
                Assert.That(Get<bool>(settings, "IsOpen"), Is.True, "点击右上角入口应打开设置页面");
                var backdropButton = Get<Button>(settingsView, "OverlayCloseButton");
                Assert.That(backdropButton.IsInteractable(), Is.False, "遮罩只阻止穿透，不是铺满内容区的行动按钮");
                Assert.That(backdropButton.navigation.mode, Is.EqualTo(Navigation.Mode.None));
                Assert.That(backdropButton.GetComponent(Type.GetType("YC.Presentation.UiMainButtonState, Assembly-CSharp", true)),
                    Is.Null, "设置遮罩不能应用普通按钮换肤组件");
                var backdrop = settingsOverlay.GetComponent<Image>();
                Assert.That(backdrop.raycastTarget, Is.True, "设置遮罩仍应阻止输入穿透");
                var originalSprite = backdrop.overrideSprite;
                var originalColor = backdrop.color;
                var pointer = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
                ExecuteEvents.Execute(settingsOverlay, pointer, ExecuteEvents.pointerEnterHandler);
                ExecuteEvents.Execute(settingsOverlay, pointer, ExecuteEvents.pointerDownHandler);
                ExecuteEvents.Execute(settingsOverlay, pointer, ExecuteEvents.pointerUpHandler);
                ExecuteEvents.Execute(settingsOverlay, pointer, ExecuteEvents.pointerClickHandler);
                Assert.That(backdrop.overrideSprite, Is.SameAs(originalSprite), "指针移入或按下不能把遮罩换成按钮底图");
                Assert.That(backdrop.color, Is.EqualTo(originalColor));
                Assert.That(Get<bool>(settings, "IsOpen"), Is.True, "点击遮罩不会意外关闭设置");
                Assert.That(actionLogButton.transform.IsChildOf(settingsOverlay.transform), Is.True,
                    sceneName + " 日志入口未纳入设置页面");
                Assert.That(actionLogButton.gameObject.activeInHierarchy, Is.True,
                    sceneName + " 日志入口不可达");
                Assert.That(FirstHitAt(settingsButton.transform as RectTransform),
                    Is.SameAs(settingsButton.gameObject), sceneName + " 设置页遮住常驻栏");
                Assert.That(FirstHitAt(end.transform as RectTransform),
                    Is.SameAs(end.gameObject), sceneName + " 设置页遮住底栏");
                yield return CaptureSettings(sceneName);
                EventSystem.current.SetSelectedGameObject(settingsButton.gameObject);
                Assert.That(EventSystem.current.currentSelectedGameObject,
                    Is.SameAs(settingsButton.gameObject), sceneName + " 顶栏不可取得导航焦点");
                actionLogButton.onClick.Invoke();
                yield return null;
                Assert.That(settingsOverlay.activeSelf, Is.False, sceneName + " 切到日志后设置页仍可见");
                var logViewer = settingsType.GetField("actionLogViewer",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(settings);
                Assert.That(Get<bool>(logViewer, "IsOpen"), Is.True, sceneName + " 日志页未打开");
                Assert.That(FirstHitAt(settingsButton.transform as RectTransform),
                    Is.SameAs(settingsButton.gameObject), sceneName + " 日志页遮住常驻栏");
                Assert.That(FirstHitAt(end.transform as RectTransform),
                    Is.SameAs(end.gameObject), sceneName + " 日志页遮住底栏");
                var dragProbe = new GameObject("Drag Layer Probe", typeof(RectTransform),
                    typeof(Canvas), typeof(GraphicRaycaster), typeof(Image));
                var dragRect = dragProbe.transform as RectTransform;
                dragRect.anchorMin = Vector2.zero;
                dragRect.anchorMax = Vector2.one;
                dragRect.offsetMin = Vector2.zero;
                dragRect.offsetMax = Vector2.zero;
                var dragCanvas = dragProbe.GetComponent<Canvas>();
                dragCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
                dragCanvas.overrideSorting = true;
                dragCanvas.sortingOrder = 150;
                dragProbe.GetComponent<Image>().color = new Color(1f, 1f, 1f, .01f);
                yield return null;
                Assert.That(FirstHitAt(settingsButton.transform as RectTransform),
                    Is.SameAs(settingsButton.gameObject), sceneName + " 拖拽层遮住顶栏");
                Assert.That(FirstHitAt(end.transform as RectTransform),
                    Is.SameAs(end.gameObject), sceneName + " 拖拽层遮住底栏");
                UnityEngine.Object.Destroy(dragProbe);
                logViewer.GetType().GetMethod("Close").Invoke(logViewer, null);
                settingsType.GetMethod("Close").Invoke(settings, null);
                yield return null;
                Debug.Log("PLAY OK " + sceneName + " " + Screen.width + "x" + Screen.height);
            }
        }

        private static IEnumerator CaptureSettings(string sceneName)
        {
            var configured = Environment.GetEnvironmentVariable("YC_HUD_SUPPLY_CAPTURE_OUTPUT");
            if (string.IsNullOrWhiteSpace(configured)) yield break;
            var directory = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, "../", configured));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, sceneName + "-settings-" + Screen.width + "x" + Screen.height + ".png");
            ScreenCapture.CaptureScreenshot(path);
            for (var i = 0; i < 12; i++) yield return null;
            Assert.That(File.Exists(path), Is.True);
        }

        internal static IEnumerator PrepareLaunchContext(string scene = "SampleScene")
        {
            var previous = SceneManager.GetActiveScene();
            if (previous.name == "SampleScene" || previous.name == "ThreePlayerScene")
            {
                var empty = SceneManager.CreateScene("HudFixture_" + Guid.NewGuid().ToString("N"));
                SceneManager.SetActiveScene(empty);
                yield return SceneManager.UnloadSceneAsync(previous);
            }
            Type.GetType("YC.Presentation.ExternalContentRuntime, Assembly-CSharp", true)
                .GetMethod("ReleaseUnloadedGameplayArtwork", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            var contextType = Type.GetType("YC.Presentation.GameLaunchContext, Assembly-CSharp", true);
            var instance = contextType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
                .GetValue(null) as Component;
            if (instance != null)
            {
                UnityEngine.Object.Destroy(instance.gameObject);
                yield return null;
            }
            FacilityBuildPaymentPlayModeTests.ConfigureLaunch(scene);
        }

        private static GameObject FirstHitAt(RectTransform target)
        {
            var point = RectTransformUtility.WorldToScreenPoint(EventCamera(target),
                target.TransformPoint(target.rect.center));
            Assert.That(point.x, Is.InRange(0f, Screen.width), target.name + " 位于屏幕外：" + point +
                "; screen=" + Screen.width + "x" + Screen.height);
            Assert.That(point.y, Is.InRange(0f, Screen.height), target.name + " 位于屏幕外：" + point);
            var hits = new List<RaycastResult>();
            EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = point }, hits);
            return hits.Count == 0 ? null : hits[0].gameObject;
        }

        private static T Get<T>(object target, string property)
        {
            var info = target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public);
            Assert.That(info, Is.Not.Null, property);
            return (T)info.GetValue(target);
        }

        private static void AssertContentBounds(RectTransform topBar, RectTransform bottomBar,
            RectTransform contentRect, Canvas barCanvas, string sceneName)
        {
            // 常驻栏和内容区可能使用不同 Canvas，必须转换到同一屏幕空间后比较实际边界。
            var top = ScreenRect(topBar);
            var bottom = ScreenRect(bottomBar);
            var content = ScreenRect(contentRect);
            Assert.That(content.yMin, Is.GreaterThanOrEqualTo(bottom.yMax - .05f), sceneName + " 内容区压到底栏");
            Assert.That(content.yMax, Is.LessThanOrEqualTo(top.yMin + .05f), sceneName + " 内容区压到顶栏");
            Assert.That(content.width, Is.GreaterThan(0f), sceneName);
            Assert.That(content.height, Is.GreaterThan(0f), sceneName);

            var point = RectTransformUtility.WorldToScreenPoint(EventCamera(contentRect),
                contentRect.TransformPoint(contentRect.rect.center));
            var hits = new List<RaycastResult>();
            EventSystem.current.RaycastAll(new PointerEventData(EventSystem.current) { position = point }, hits);
            foreach (var hit in hits)
            {
                Assert.That(hit.gameObject.transform.IsChildOf(barCanvas.transform), Is.False,
                    sceneName + " 最高层透明区域挡住内容区");
            }
        }

        private static Camera EventCamera(RectTransform target)
        {
            var canvas = target.GetComponentInParent<Canvas>();
            var root = canvas == null ? null : canvas.rootCanvas;
            return root == null || root.renderMode == RenderMode.ScreenSpaceOverlay ? null : root.worldCamera;
        }

        private static Rect ScreenRect(RectTransform target)
        {
            var corners = new Vector3[4]; target.GetWorldCorners(corners);
            var min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
            var max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
            var camera = EventCamera(target);
            foreach (var corner in corners)
            {
                var point = RectTransformUtility.WorldToScreenPoint(camera, corner);
                min = Vector2.Min(min, point); max = Vector2.Max(max, point);
            }
            return Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        }

        private static void AssertMainSurfaceLayerOrder(Component frame, string sceneName)
        {
            var field = frame.GetType().GetField("mainSurface", BindingFlags.Instance | BindingFlags.NonPublic);
            var surface = field == null ? null : field.GetValue(frame) as RectTransform;
            Assert.That(surface, Is.Not.Null, sceneName + " 缺少主界面");
            var outerFrame = surface.Find("Outer Frame");
            var regions = frame.GetType().GetField("mainRegions", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(frame) as RectTransform;
            Assert.That(outerFrame, Is.Not.Null, sceneName + " 缺少外框");
            Assert.That(regions, Is.Not.Null, sceneName + " 缺少主模块");
            Assert.That(outerFrame.GetComponentInParent<Canvas>().sortingOrder,
                Is.LessThan(regions.GetComponentInParent<Canvas>().sortingOrder),
                sceneName + " 外框遮住左右模块边框");
            foreach (var side in new[] { "Left", "Right", "Top", "Bottom" })
            {
                var backdrop = surface.Find("Map Backdrop " + side);
                Assert.That(backdrop, Is.Not.Null, sceneName + " 缺少地图外侧底图 " + side);
                Assert.That(backdrop.GetSiblingIndex(), Is.LessThan(outerFrame.GetSiblingIndex()),
                    sceneName + " 地图外侧底图遮住外框 " + side);
            }
        }
    }
}
