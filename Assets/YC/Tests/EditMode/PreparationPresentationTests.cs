using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using YC.Domain.Enterprises;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Presentation.Workflows;

namespace YC.Tests.EditMode
{
    /// <summary>正式资产的隔离交互夹具，不替代从菜单进入的可见程序验收。</summary>
    public sealed class PreparationPresentationTests
    {
        private const string HudPath = "Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab";
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private GameObject root;
        private Component expansion, hud, registry, frame;
        private object previousFrame;
        private Texture2D texture;
        private Sprite sprite;

        [SetUp]
        public void SetUp()
        {
            root = new GameObject("准备阶段界面隔离夹具", typeof(RectTransform), typeof(Canvas));
            root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            ((RectTransform)root.transform).sizeDelta = new Vector2(1920, 1080);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(HudPath);
            Assert.That(prefab, Is.Not.Null);
            var instance = UnityEngine.Object.Instantiate(prefab, root.transform, false);
            expansion = instance.GetComponent(RuntimeType("GameplayExpansionUi"));
            hud = instance.GetComponent(RuntimeType("GameplayInteractionHudView"));
            registry = instance.GetComponentInChildren(RuntimeType("GameplayDialogRegistry"), true);
            frame = (Component)Property(hud, "Frame");
            Assert.That(expansion, Is.Not.Null);
            Assert.That(registry, Is.Not.Null);
            Assert.That(frame, Is.Not.Null);
            var active = RuntimeType("GameplayHudFrame").GetField("active", BindingFlags.Static | BindingFlags.NonPublic);
            previousFrame = active.GetValue(null);
            active.SetValue(null, frame);
        }

        [TearDown]
        public void TearDown()
        {
            RuntimeType("GameplayHudFrame").GetField("active", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, previousFrame);
            if (root != null) UnityEngine.Object.DestroyImmediate(root);
            if (sprite != null) UnityEngine.Object.DestroyImmediate(sprite);
            if (texture != null) UnityEngine.Object.DestroyImmediate(texture);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void OwnEnterprisePreviewReturnsToSameDraft(bool effectPage)
        {
            var view = PreparationView();
            var request = InteractionRequestProjector.ProjectForPlayer(VisibleInteractionRequestSource.Read(null, view, 1).Single(), 1);
            Set(expansion, "hud", hud);
            Set(expansion, "getView", new Func<GameStateView>(() => view));
            Set(expansion, "getPlayer", new Func<int>(() => 1));
            Set(expansion, "definitions", Definitions());
            if (effectPage)
            {
                Set(frame, "currentRequestId", request.InteractionId);
                Set(frame, "currentRevision", request.StateRevision);
                Set(frame, "currentProjection", request);
            }

            texture = new Texture2D(8, 8);
            sprite = Sprite.Create(texture, new Rect(0, 0, 8, 8), new Vector2(.5f, .5f));
            var dialog = Activator.CreateInstance(RuntimeType("CharacterCardEffectChoiceDialog"), Flags, null,
                new object[] { registry, Property(frame, "ContentRect") }, null);
            var spec = Activator.CreateInstance(RuntimeType("EffectDialogSelectionSpec"), true);
            var selections = new HashSet<string> { "fixture.card.1" };
            int submitted = 0;
            Set(spec, "Request", request);
            Set(spec, "SelectedIds", selections);
            Set(spec, "IsEffectPage", effectPage);
            Set(spec, "IsCardSelection", true);
            Set(spec, "IsCurrent", new Func<bool>(() => true));
            Set(spec, "Label", new Func<string, string>(id => id));
            Set(spec, "CardSprite", new Func<string, Sprite>(_ => sprite));
            Set(spec, "Confirm", new Action(() => submitted++));
            Call(dialog, "ShowSelection", "夹具选择", "夹具", spec, false);
            var page = (Component)Field(Field(dialog, "shell"), "view");
            var slot = (Component)Field(page, "preparationPreviewButton");
            var open = (Button)Property(slot, "Button");
            Assert.That(open.gameObject.activeInHierarchy, Is.True, "中间卡牌请求应提供企业查看入口。");
            var secondary = (Component)((Array)Field(page, "actionButtons")).GetValue(1);
            Assert.That(secondary.transform.parent.gameObject.activeSelf, Is.False,
                "只有查看和确认两个动作时，空的次要按钮槽不应占据它们之间的位置。");
            var confirm = page.GetComponentsInChildren<Button>(true).Single(button => button.name == "Confirm Selection");
            Assert.That(confirm.interactable, Is.True);
            var scroll = (ScrollRect)Property(page, "OptionScroll");
            scroll.horizontalNormalizedPosition = .4f;
            var beforeScroll = scroll.horizontalNormalizedPosition;
            open.onClick.Invoke();
            var preview = (Component)Field(expansion, "preparationPreview");
            Assert.That(preview, Is.Not.Null);
            Assert.That(preview.gameObject.activeInHierarchy, Is.True);
            Assert.That(page.gameObject.activeInHierarchy, Is.False);
            Assert.That(submitted, Is.Zero);
            var resume = (Button)Property(preview, "ReadOnlyContinueButton");
            resume.onClick.Invoke();
            Assert.That(page.gameObject.activeInHierarchy, Is.True, "查看后应恢复原选择页。");
            Assert.That(preview.gameObject.activeInHierarchy, Is.False);
            Assert.That(selections, Is.EquivalentTo(new[] { "fixture.card.1" }));
            Assert.That(scroll.horizontalNormalizedPosition, Is.EqualTo(beforeScroll).Within(.01f));
            Assert.That(confirm.interactable, Is.True);
            Assert.That(submitted, Is.Zero);
            Call(dialog, "Hide");
        }

        [Test]
        public void PreviewAuthorizationRejectsStaleOrForeignRequestsAndAcceptsDisplayOrder()
        {
            var view = PreparationView();
            var request = InteractionRequestProjector.ProjectForPlayer(VisibleInteractionRequestSource.Read(null, view, 1).Single(), 1);
            Set(expansion, "getView", new Func<GameStateView>(() => view));
            Set(expansion, "getPlayer", new Func<int>(() => 1));
            Set(expansion, "definitions", Definitions());
            Assert.That((bool)Call(expansion, "CanPreviewPreparationEnterprises", request), Is.True);
            var displayed = GameStateCloneService.DeepClone(request);
            displayed.CandidateIds.Reverse();
            Assert.That((bool)Call(expansion, "CanPreviewPreparationEnterprises", displayed), Is.True);
            displayed.MinSelections = 0;
            Assert.That((bool)Call(expansion, "CanPreviewPreparationEnterprises", displayed), Is.False);
            displayed.MinSelections = request.MinSelections;
            displayed.StateRevision++;
            Assert.That((bool)Call(expansion, "CanPreviewPreparationEnterprises", displayed), Is.False);
            view.Preparation.OwnEnterpriseCandidates[0].DefinitionId = "fixture.unknown.company";
            Assert.That((bool)Call(expansion, "CanPreviewPreparationEnterprises", request), Is.False);
            view.ViewerPlayerId = 2;
            Assert.That((bool)Call(expansion, "CanPreviewPreparationEnterprises", request), Is.False);
        }

        [Test]
        public void ChangedRequestClosesTheOldPreviewWithoutSubmitting()
        {
            var view = PreparationView();
            var request = InteractionRequestProjector.ProjectForPlayer(VisibleInteractionRequestSource.Read(null, view, 1).Single(), 1);
            Set(expansion, "hud", hud);
            Set(expansion, "getView", new Func<GameStateView>(() => view));
            Set(expansion, "getPlayer", new Func<int>(() => 1));
            Set(expansion, "definitions", Definitions());
            int returned = 0;
            Assert.That((bool)Call(expansion, "OpenPreparationEnterprisePreview", request, Property(frame, "ContentRect"),
                new Func<bool>(() => true), new Action(() => returned++)), Is.True);
            var preview = (Component)Field(expansion, "preparationPreview");
            Assert.That(preview.gameObject.activeInHierarchy, Is.True);
            view.Interactions[0].StateRevision++;
            view.StateRevision++;
            Call(expansion, "RefreshPreparationEnterprisePreview");
            Assert.That(preview.gameObject.activeInHierarchy, Is.False);
            Assert.That(returned, Is.Zero);
        }

        [Test]
        public void CooperationShowsEveryBoardAndHidesRowsNoLongerPresent()
        {
            var view = new GameStateView();
            // 源 Prefab 的外层尺寸由场景决定；夹具为滚动区域提供独立的可见画布。
            var area = new GameObject("合作区夹具画布", typeof(RectTransform));
            area.transform.SetParent(root.transform, false);
            ((RectTransform)area.transform).sizeDelta = new Vector2(600, 260);
            var scroll = (ScrollRect)Field(expansion, "cooperationScroll");
            var scrollRect = (RectTransform)scroll.transform;
            scrollRect.SetParent(area.transform, false);
            scrollRect.anchorMin = Vector2.zero; scrollRect.anchorMax = Vector2.one;
            scrollRect.offsetMin = Vector2.zero; scrollRect.offsetMax = Vector2.zero;
            view.Players.Add(new PlayerStateView { PlayerId = 1, Color = PlayerColor.Red });
            view.Players.Add(new PlayerStateView { PlayerId = 2, Color = PlayerColor.Blue });
            view.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "boards", TemplateId = "core.zone.enterprise_display" } });
            for (int i = 0; i < 7; i++) view.ItemZones.Items.Add(new ItemInstanceState {
                ItemId = "fixture.board." + i, DefinitionId = "fixture.company." + i, ZoneId = "boards" });
            for (int player = 1; player <= 2; player++)
            {
                var track = "fixture.track." + player;
                view.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = track,
                    ParentKind = ZoneParentKind.Item, ParentId = "fixture.board.6", LocalZoneId = "cooperation_" + player } });
                view.ItemZones.Items.Add(new ItemInstanceState { ItemId = "fixture.marker." + player, ZoneId = track,
                    SlotId = "level_4", OwnerSubject = ItemSubjectRef.Player(player) });
            }
            var layout = (LayoutElement)Field(expansion, "cooperationContentLayout");
            var baseline = layout.preferredHeight;
            Call(expansion, "RefreshCooperation", view);
            var rows = ((IEnumerable)Field(expansion, "cooperationRows")).Cast<object>().ToArray();
            Assert.That(rows.Length, Is.EqualTo(7));
            Assert.That(rows.Select(row => ((GameObject)Field(row, "Root")).activeSelf), Is.All.True);
            Assert.That(rows.Select(row => ((Text)Field(row, "Name")).text),
                Is.EqualTo(Enumerable.Range(0, 7).Select(i => "fixture.company." + i)));
            var finalGrades = (Image[])Field(rows[6], "Grades");
            var masks = (Sprite[])Field(expansion, "cooperationMasks");
            Assert.That(finalGrades[4].enabled, Is.True);
            Assert.That(finalGrades[4].sprite, Is.SameAs(masks[12]), "第七家应显示红蓝玩家的实际合作等级。");
            Assert.That(layout.preferredHeight, Is.GreaterThan(baseline));
            var header = (GameObject)Field(expansion, "cooperationLevelHeaders");
            Canvas.ForceUpdateCanvases();
            Assert.That(scroll.vertical, Is.True);
            Assert.That(scroll.viewport.rect.height, Is.GreaterThan(0));
            var originalHeaderPosition = header.transform.position;
            scroll.verticalNormalizedPosition = 0;
            Canvas.ForceUpdateCanvases();
            var corners = new Vector3[4];
            ((RectTransform)((GameObject)Field(rows[6], "Root")).transform).GetWorldCorners(corners);
            var minY = corners.Min(corner => scroll.viewport.InverseTransformPoint(corner).y);
            var maxY = corners.Max(corner => scroll.viewport.InverseTransformPoint(corner).y);
            var diagnostic = " viewport=" + scroll.viewport.rect + " content=" + scroll.content.rect +
                " anchor=" + scroll.content.anchoredPosition + " scale=" + scroll.content.localScale +
                " last=" + minY + ".." + maxY + " position=" + scroll.verticalNormalizedPosition;
            Assert.That(minY, Is.GreaterThanOrEqualTo(scroll.viewport.rect.yMin - 1f), "滚到底部时最后一家应能完全显示。" + diagnostic);
            Assert.That(maxY, Is.LessThanOrEqualTo(scroll.viewport.rect.yMax + 1f), "滚到底部时最后一家应在视口内。" + diagnostic);
            Assert.That(Vector3.Distance(header.transform.position, originalHeaderPosition), Is.LessThan(.01f), "滚动企业行时列头应保持原位。");
            view.ItemZones.Items.RemoveAll(item => item.ZoneId == "boards" && item.ItemId != "fixture.board.0" && item.ItemId != "fixture.board.1");
            Call(expansion, "RefreshCooperation", view);
            Assert.That(rows.Take(2).Select(row => ((GameObject)Field(row, "Root")).activeSelf), Is.All.True);
            Assert.That(rows.Skip(2).Select(row => ((GameObject)Field(row, "Root")).activeSelf), Is.All.False);
            Assert.That(layout.preferredHeight, Is.EqualTo(baseline));
        }

        [Test]
        public void ActionPanelFitsBothAxesWithoutStretchingButtonsOrTabs()
        {
            var fit = root.GetComponentInChildren(RuntimeType("UiFitColumnContent"), true);
            var viewport = (RectTransform)fit.transform;
            var content = (RectTransform)Field(fit, "content");
            var tabs = root.GetComponentInChildren(RuntimeType("UiMainActionTabs"), true);
            var bar = (RectTransform)((Button[])Field(tabs, "tabs"))[0].transform.parent;
            var panel = (RectTransform)((Button)Field(tabs, "cityStyleRegionButton")).transform.parent;
            viewport.SetParent(root.transform, false);
            viewport.anchorMin = viewport.anchorMax = new Vector2(.5f, .5f);
            var frameHeight = panel.GetComponent<LayoutElement>().preferredHeight;
            var designWidth = (float)Field(fit, "designWidth");
            float Run(float width, float height)
            {
                viewport.sizeDelta = new Vector2(width, height);
                Canvas.ForceUpdateCanvases();
                Canvas.ForceUpdateCanvases();
                var scale = content.localScale;
                Assert.That(scale.x, Is.EqualTo(scale.y).Within(.001f));
                Assert.That(panel.rect.height, Is.EqualTo(frameHeight).Within(.1f));
                Assert.That(panel.rect.width / panel.rect.height, Is.EqualTo(designWidth / frameHeight).Within(.001f));
                Assert.That(bar.rect.height, Is.EqualTo(bar.GetComponent<LayoutElement>().preferredHeight).Within(.1f));
                var corners = new Vector3[4];
                panel.GetWorldCorners(corners);
                foreach (var corner in corners)
                {
                    var local = viewport.InverseTransformPoint(corner);
                    Assert.That(local.y, Is.InRange(viewport.rect.yMin - .1f, viewport.rect.yMax + .1f));
                    Assert.That(local.x, Is.InRange(viewport.rect.xMin - .1f, viewport.rect.xMax + .1f));
                }
                return scale.x;
            }
            float initialScale = Run(552, 1100);
            Assert.That(Run(390, 1100), Is.LessThan(initialScale));
            Assert.That(Run(552, 480), Is.LessThan(initialScale));
            Assert.That(Run(552, 1100), Is.EqualTo(initialScale).Within(.001f));
        }

        [Test]
        public void DedicatedPlayerListGivesLongExpandedDetailTheVacantHeight()
        {
            var modules = (Component)Property(hud, "MainModules");
            var layout = (Component)Field(modules, "playerCityLayout");
            var column = (RectTransform)layout.transform;
            // 独立给原玩家列提供可用高度，长列表数据只用于验证展开与滚动。
            column.SetParent(root.transform, false);
            column.anchorMin = column.anchorMax = new Vector2(.5f, .5f);
            column.sizeDelta = new Vector2(416, 900);
            ((RectTransform)Field(modules, "cityRegion")).gameObject.SetActive(false);
            var panel = ((GameObject[])Field(modules, "opponentDetailPanels"))[0];
            var scroll = panel.GetComponent<ScrollRect>();
            var host = ((RectTransform[])Field(modules, "opponentDetailContents"))[0];
            RectTransform last = null;
            for (int i = 0; i < 18; i++)
            {
                var row = new GameObject("详情夹具行", typeof(RectTransform), typeof(LayoutElement));
                last = (RectTransform)row.transform;
                last.SetParent(host, false);
                row.GetComponent<LayoutElement>().preferredHeight = 80f;
            }
            Call(layout, "SetExpanded", 0, 200f);
            Canvas.ForceUpdateCanvases();
            float sharedHeight = scroll.viewport.rect.height;
            Call(layout, "SetDedicatedColumn", true);
            Canvas.ForceUpdateCanvases();
            Assert.That(scroll.viewport.rect.height, Is.GreaterThan(sharedHeight));
            Assert.That(scroll.content.rect.height, Is.GreaterThan(scroll.viewport.rect.height));
            var wheel = new PointerEventData(null) { scrollDelta = Vector2.down * (scroll.content.rect.height / scroll.scrollSensitivity + 1f) };
            ExecuteEvents.Execute(scroll.gameObject, wheel, ExecuteEvents.scrollHandler);
            Canvas.ForceUpdateCanvases();
            var corners = new Vector3[4];
            last.GetWorldCorners(corners);
            Assert.That(corners.All(corner =>
            {
                float y = scroll.viewport.InverseTransformPoint(corner).y;
                return y >= scroll.viewport.rect.yMin - 1f && y <= scroll.viewport.rect.yMax + 1f;
            }), Is.True, "滚动后应能看到末行。");
            Call(layout, "SetExpanded", -1, 0f);
            Assert.That(panel.activeSelf, Is.False);
        }

        [TestCase("Assets/Scenes/SampleScene.unity")]
        [TestCase("Assets/Scenes/ThreePlayerScene.unity")]
        public void FullHdCooperationBorrowsOnePileRowHeightOnlyForTheFifthBoard(string path)
        {
            var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            try
            {
                var actual = scene.GetRootGameObjects().SelectMany(item =>
                    item.GetComponentsInChildren(RuntimeType("GameplayExpansionUi"), true)).Single();
                var scroll = (ScrollRect)Field(actual, "cooperationScroll");
                var pileRow = (RectTransform)((LayoutElement)Field(actual, "cardPileRowLayout")).transform;
                var cooperation = (RectTransform)((LayoutElement)Field(actual, "cooperationRegionLayout")).transform;
                var canvas = cooperation.GetComponentInParent<Canvas>().rootCanvas;
                canvas.renderMode = RenderMode.WorldSpace;
                var canvasRect = (RectTransform)canvas.transform;
                canvasRect.sizeDelta = new Vector2(1920, 1080);
                canvasRect.localScale = Vector3.one;
                var view = new GameStateView();
                view.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "boards", TemplateId = "core.zone.enterprise_display" } });
                Vector2 DisplayedSize(RectTransform panel)
                {
                    var corners = new Vector3[4];
                    panel.GetWorldCorners(corners);
                    return canvasRect.InverseTransformPoint(corners[2]) - canvasRect.InverseTransformPoint(corners[0]);
                }
                void Show(int count, bool fullHd = true)
                {
                    view.ItemZones.Items.Clear();
                    for (int i = 0; i < count; i++)
                        view.ItemZones.Items.Add(new ItemInstanceState { ItemId = "board." + i, ZoneId = "boards", DefinitionId = "fixture.company" });
                    Call(actual, "RefreshCooperation", view);
                    Call(actual, "ApplyCooperationLayout", fullHd);
                    Canvas.ForceUpdateCanvases();
                    Canvas.ForceUpdateCanvases();
                    Call(actual, "UpdateCooperationScroll");
                }

                Show(4);
                var basePile = pileRow.rect.height;
                var baseCooperation = cooperation.rect.height;
                Assert.That(DisplayedSize(cooperation).x, Is.EqualTo(552f).Within(.1f));
                Assert.That(DisplayedSize(cooperation).y, Is.EqualTo(282f).Within(.1f));
                Assert.That(scroll.vertical, Is.False);
                Show(5);
                var extra = cooperation.rect.height - baseCooperation;
                Assert.That(DisplayedSize(cooperation).x, Is.EqualTo(552f).Within(.1f));
                Assert.That(DisplayedSize(cooperation).y, Is.EqualTo(282f + (float)Field(actual, "cooperationRowStep")).Within(.1f));
                Assert.That(extra, Is.Positive, $"合作区 {baseCooperation}→{cooperation.rect.height}，" +
                    $"牌区 {pileRow.rect.height}，父容器 {((RectTransform)cooperation.parent).rect}，画布 {canvasRect.rect}");
                Assert.That(basePile - pileRow.rect.height, Is.EqualTo(extra).Within(.1f));
                Assert.That(scroll.vertical, Is.False);
                Assert.That(scroll.content.rect.height * scroll.content.localScale.y, Is.LessThanOrEqualTo(scroll.viewport.rect.height + .1f));

                Show(6);
                Assert.That(cooperation.rect.height, Is.EqualTo(baseCooperation + extra).Within(.1f));
                Assert.That(scroll.vertical, Is.True);
                Assert.That(scroll.content.rect.height * scroll.content.localScale.y, Is.GreaterThan(scroll.viewport.rect.height));
                scroll.verticalNormalizedPosition = 0f;
                Assert.That(scroll.content.anchoredPosition.y, Is.Positive);
                Show(5);
                Assert.That(scroll.content.anchoredPosition.y, Is.EqualTo(0f).Within(.1f));
                Assert.That(scroll.vertical, Is.False);
                Show(5, false);
                Assert.That(cooperation.rect.height, Is.EqualTo(baseCooperation).Within(.1f));
                Assert.That(scroll.vertical, Is.True);
                scroll.verticalNormalizedPosition = 0f;
                Show(4, false);
                Assert.That(scroll.vertical, Is.False);
                ExecuteEvents.Execute(scroll.gameObject, new PointerEventData(null) { scrollDelta = Vector2.down * 12f }, ExecuteEvents.scrollHandler);
                Assert.That(scroll.content.anchoredPosition.y, Is.EqualTo(0f).Within(.1f));
                Assert.That(scroll.content.rect.height * scroll.content.localScale.y, Is.LessThanOrEqualTo(scroll.viewport.rect.height + .1f));
                Show(0, false);
                Assert.That(scroll.vertical, Is.False);
                Show(4);
                Assert.That(pileRow.rect.height, Is.EqualTo(basePile).Within(.1f));
                Assert.That(cooperation.rect.height, Is.EqualTo(baseCooperation).Within(.1f));
            }
            finally { EditorSceneManager.CloseScene(scene, true); }
        }

        [TestCase("Assets/Scenes/SampleScene.unity")]
        [TestCase("Assets/Scenes/ThreePlayerScene.unity")]
        public void CityBoardFitsAndCentersWhenFewerPlayersShareTheColumn(string path)
        {
            var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            try
            {
                Component Find(string type) => scene.GetRootGameObjects()
                    .SelectMany(item => item.GetComponentsInChildren(RuntimeType(type), true)).Single();
                var modules = Find("GameplayMainModules");
                var build = Find("BuildInfoPanelView");
                Assert.That(Call(Property(build, "Controller"), "Bind", build), Is.EqualTo(true));
                var board = ((RawImage)Property(build, "CityBoardImage")).rectTransform;
                var slots = (Component[])Property(build, "CityBoardSlots");
                var lookup = RuntimeType("CityBoardSlotLayout").GetMethod("TryGetSlotIndex");
                var region = (RectTransform)Field(modules, "cityRegion");
                var cityLayout = (LayoutGroup)Field(modules, "cityArtworkLayout");
                var padding = cityLayout.padding;
                var canvas = region.GetComponentInParent<Canvas>().rootCanvas;
                canvas.renderMode = RenderMode.WorldSpace;
                var canvasRect = (RectTransform)canvas.transform;
                canvasRect.sizeDelta = new Vector2(1920f, 1080f);
                canvasRect.localScale = Vector3.one;

                void Show(int players)
                {
                    var view = new GameStateView();
                    for (int id = 1; id <= players; id++)
                    {
                        view.Players.Add(new PlayerStateView { PlayerId = id });
                        view.LaunchPlayerOrder.Add(id);
                    }
                    Call(modules, "Render", null, view, 1, null);
                    Canvas.ForceUpdateCanvases();
                    Canvas.ForceUpdateCanvases();
                }

                Show(4);
                var baseline = board.rect.size;
                void CheckBoard(int count)
                {
                    Show(count);
                    var available = region.rect.size - new Vector2((float)Property(cityLayout, "HorizontalInsets"), (float)Property(cityLayout, "VerticalInsets"));
                    var scale = Mathf.Min(available.x / baseline.x, available.y / baseline.y);
                    Assert.That(scale, Is.GreaterThan(1f), count + " 人局应能用空席腾出的空间放大城市图");
                    Assert.That(Vector2.Distance(board.rect.size, baseline * scale), Is.LessThan(.1f));
                    var center = (Vector2)region.InverseTransformPoint(board.TransformPoint(board.rect.center));
                    var contentCenter = region.rect.center + new Vector2(padding.left - padding.right, padding.bottom - padding.top) * .5f;
                    Assert.That(Vector2.Distance(center, contentCenter), Is.LessThan(.1f));
                    Assert.That(slots.Length, Is.EqualTo(12));
                    for (int i = 0; i < slots.Length; i++)
                    {
                        var slot = (RectTransform)slots[i].transform;
                        var point = RectTransformUtility.WorldToScreenPoint(null, slot.TransformPoint(slot.rect.center));
                        var args = new object[] { board, point, null, -1 };
                        Assert.That(lookup.Invoke(null, args), Is.EqualTo(true));
                        Assert.That(args[3], Is.EqualTo(i), $"城市图放大后，设施格 {i} 的显示位置与输入应一致");
                    }
                    TestContext.WriteLine($"{count} 人局城市图 {board.rect.size:F1}，可用区域 {available:F1}，四人局 {baseline:F1}");
                }
                CheckBoard(3);
                CheckBoard(2);
                var column = region.parent.GetComponent<LayoutElement>();
                var originalWidth = column.preferredWidth;
                column.preferredWidth = (baseline.x + board.rect.width) * .5f;
                CheckBoard(2);
                Assert.That(region.rect.height - padding.vertical, Is.GreaterThan(board.rect.height + 1f),
                    "此用例应留下垂直余量，以验证城市图在宽度受限时仍能上下居中");
                column.preferredWidth = originalWidth;
                Show(4);
                Assert.That(Vector2.Distance(board.rect.size, baseline), Is.LessThan(.1f));
            }
            finally { EditorSceneManager.CloseScene(scene, true); }
        }

        [TestCase("Assets/Scenes/SampleScene.unity")]
        [TestCase("Assets/Scenes/ThreePlayerScene.unity")]
        public void ActualSceneKeepsCooperationReferences(string path)
        {
            var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            try
            {
                var instances = scene.GetRootGameObjects().SelectMany(item =>
                    item.GetComponentsInChildren(RuntimeType("GameplayExpansionUi"), true)).ToArray();
                Assert.That(instances.Length, Is.EqualTo(1));
                var actual = instances[0];
                var scroll = (ScrollRect)Field(actual, "cooperationScroll");
                var content = (RectTransform)Field(actual, "cooperationContent");
                var names = (Text[])Field(actual, "cooperationNames");
                var header = (GameObject)Field(actual, "cooperationLevelHeaders");
                Assert.That(scroll, Is.Not.Null);
                Assert.That(scroll.content, Is.SameAs(content));
                Assert.That(scroll.viewport, Is.Not.Null);
                Assert.That(scroll.viewport.GetComponent<RectMask2D>(), Is.Not.Null);
                Assert.That(names.All(name => name != null && name.transform.parent.parent == content), Is.True);
                Assert.That(header.transform.IsChildOf(content), Is.False);
            }
            finally { EditorSceneManager.CloseScene(scene, true); }
        }

        private static EnterpriseDefinitions Definitions()
        {
            var result = new EnterpriseDefinitions();
            result.Register(new EnterpriseDefinition { DefinitionId = "fixture.company", RuntimeId = "fixture.company",
                Levels = Enumerable.Range(0, 6).Select(level => new EnterpriseLevelDefinition { Level = level }).ToList() });
            return result;
        }

        private static GameStateView PreparationView()
        {
            var view = new GameStateView { GameId = "preparation-ui-fixture", ViewerRole = GameStateViewerRole.Player,
                ViewerPlayerId = 1, StateRevision = 5, Preparation = new PreparationStateView() };
            view.Preparation.OwnEnterpriseCandidates.Add(new EnterpriseCandidateCardView { ItemId = "fixture.board", DefinitionId = "fixture.company" });
            view.Preparation.Requests.Add(new PreparationRequestContextView { InteractionId = "fixture.request", OwnerEffectId = "fixture.effect",
                CandidateSetId = "fixture.candidates", CandidateSetVersion = 1, StateRevision = 5 });
            view.Interactions.Add(new InteractionView { InteractionId = "fixture.request", OwnerEffectId = "fixture.effect",
                SourceNodeId = "fixture.node", Kind = "fixture.card.selection", AnsweringPlayerId = 1, Visibility = "owner",
                PromptKey = "fixture.prompt", CandidateSetId = "fixture.candidates", CandidateSetVersion = 1,
                CandidateIds = new List<string> { "fixture.card.1", "fixture.card.2" }, MinSelections = 1, MaxSelections = 1,
                AnswerSchema = "candidate_ids", Status = "open", StateRevision = 5 });
            return view;
        }

        private static Type RuntimeType(string name) => Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);
        private static object Field(object source, string name) => source.GetType().GetField(name, Flags).GetValue(source);
        private static void Set(object source, string name, object value) => source.GetType().GetField(name, Flags).SetValue(source, value);
        private static object Property(object source, string name) => source.GetType().GetProperty(name, Flags).GetValue(source);
        private static object Call(object source, string name, params object[] args) => source.GetType().GetMethod(name, Flags).Invoke(source, args);
    }
}
