using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.TestTools;
using UnityEngine.UI;
using YC.Domain.Interactions;
using YC.Infrastructure.Lua;
using YC.Tests.EditMode.ExpansionRules;

namespace YC.Tests.EditMode
{
    /// <summary>使用正式 Registry 与 Prefab 的只读 UI 验证；不生成或保存界面资产。</summary>
    public sealed class CardPickerDialogTests
    {
        private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private GameObject canvasRoot;
        private Component registry;
        private object previousViewerPrefab;
        private readonly List<object> dialogs = new List<object>();

        [SetUp]
        public void SetUp()
        {
            canvasRoot = new GameObject("卡牌选择验证", typeof(RectTransform), typeof(Canvas));
            canvasRoot.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            ((RectTransform)canvasRoot.transform).sizeDelta = new Vector2(1920, 1080);
            var hud = AssetDatabase.LoadAssetAtPath<GameObject>(
                "Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab");
            Assert.That(hud, Is.Not.Null);
            registry = hud.GetComponentInChildren(RuntimeType("GameplayDialogRegistry"), true);
            Assert.That(registry, Is.Not.Null);
            var viewerType = RuntimeType("ZoomableImageViewerController");
            previousViewerPrefab = viewerType.GetField("registeredPrefab", BindingFlags.Static | BindingFlags.NonPublic)
                .GetValue(null);
            var viewer = AssetDatabase.LoadAssetAtPath<GameObject>(
                "Assets/YC/Presentation/Prefabs/Gameplay/InGame/InGameZoomableImageViewer.prefab");
            Assert.That(viewer, Is.Not.Null);
            viewerType.GetMethod("RegisterPrefab").Invoke(null,
                new object[] { viewer.GetComponent(viewerType) });
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var dialog in dialogs) Call(dialog, "Hide");
            dialogs.Clear();
            UnityEngine.Object.DestroyImmediate(canvasRoot);
            RuntimeType("ZoomableImageViewerController")
                .GetField("registeredPrefab", BindingFlags.Static | BindingFlags.NonPublic)
                .SetValue(null, previousViewerPrefab);
        }

        [TestCase(2, 1920)]
        [TestCase(5, 1920)]
        [TestCase(6, 1920)]
        [TestCase(7, 1920)]
        [TestCase(9, 1920)]
        [TestCase(2, 1024)]
        [TestCase(5, 1024)]
        [TestCase(6, 1024)]
        [TestCase(7, 1024)]
        [TestCase(9, 1024)]
        public void CardRow_KeepsArtworkAspectAndReachesLastCard(int count, int width)
        {
            ((RectTransform)canvasRoot.transform).sizeDelta = new Vector2(width, width * 9f / 16f);
            var dialog = NewDialog("CharacterCardEffectChoiceDialog");
            ShowSelection(dialog, NewSelection(FacilityIds(count)), false);
            var page = Page(dialog);
            Assert.That(Property<bool>(page, "IsCardPicker"), Is.True);
            Refresh(page);
            var scroll = Property<ScrollRect>(page, "OptionScroll");
            var cards = Cards(page);
            Assert.That(cards.Length, Is.EqualTo(count));
            Assert.That(scroll.horizontal, Is.True);
            Assert.That(scroll.vertical, Is.False);
            AssertWithin(Property<RectTransform>(page, "Panel"), (RectTransform)page.transform);
            foreach (var card in cards)
            {
                var artwork = Property<RawImage>(card, "CardImage");
                Assert.That(artwork.texture, Is.Not.Null);
                Assert.That(artwork.rectTransform.rect.height, Is.GreaterThan(0));
                Assert.That(artwork.rectTransform.rect.width / artwork.rectTransform.rect.height,
                    Is.EqualTo((artwork.uvRect.width * artwork.texture.width + 1f) / (artwork.uvRect.height * artwork.texture.height + 1f)).Within(.002f));
                var face = Property<Button>(card, "Button");
                Assert.That(face.transform, Is.Not.SameAs(card.transform),
                    "卡牌空槽不能整体充当选择按钮。");
                AssertWithin((RectTransform)face.transform, Property<RectTransform>(card, "CardRect"));
            }
            var row = scroll.content.GetComponent(RuntimeType("CardPickerRowLayout"));
            Assert.That(Property<bool>(row, "FitsAvailableHeight"), Is.True);
            Call(page, "RestoreScrollPosition", 0f);
            Refresh(page);
            var last = cards[cards.Length - 1];
            AssertWithin(Property<RawImage>(last, "CardImage").rectTransform, scroll.viewport);
            Call(page, "RestoreScrollPosition", 1f);
            Refresh(page);
            AssertWithin(Property<RawImage>(cards[0], "CardImage").rectTransform, scroll.viewport);
        }

        [TestCase(1, 1920)]
        [TestCase(12, 1024)]
        public void EnterpriseBoardArtworkKeepsAspectAndCanReachBothEnds(int count, int width)
        {
            ((RectTransform)canvasRoot.transform).sizeDelta = new Vector2(width, width * 9f / 16f);
            var templateAsset = AssetDatabase.LoadAssetAtPath<GameObject>(
                "Assets/YC/Presentation/Prefabs/Gameplay/Dialogs/Information/GameBoxEnterpriseBoardItem.prefab");
            var template = templateAsset.GetComponent(RuntimeType("GameBoxEnterpriseBoardItemView"));
            var page = UnityEngine.Object.Instantiate(Property<Component>(registry, "CardPickerPrefab"), canvasRoot.transform, false);
            var texture = new Texture2D(60, 180);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 60, 180), new Vector2(.5f, .5f));
            try
            {
                page.gameObject.SetActive(true);
                Call(page, "PrepareForUse", "合作板夹具", "合作板夹具", Vector2.one, Vector2.zero, true);
                var body = Property<RectTransform>(page, "ExpandedContent").GetComponent<VerticalLayoutGroup>();
                var originalTop = body.padding.top;
                var originalBottom = body.padding.bottom;
                var header = (LayoutElement)Field(page, "cardPickerHeaderSpacing");
                var footer = (LayoutElement)Field(page, "cardPickerFooterSpacing");
                var originalHeader = header.preferredHeight;
                var originalFooter = footer.preferredHeight;
                Call(page, "ConfigureEnterpriseBoardScroll", Vector2.one, 1f, template);
                var items = new List<Component>();
                for (int i = 0; i < count; i++)
                {
                    var item = (Component)Call(page, "CreateEnterpriseBoardItem", template);
                    Call(item, "Bind", "fixture." + i, sprite, new Action(() => { }), new Func<bool>(() => true));
                    items.Add(item);
                }
                Refresh(page);
                var scroll = Property<ScrollRect>(page, "OptionScroll");
                var row = scroll.content.GetComponent(RuntimeType("CardPickerRowLayout"));
                var originalBoardHeight = (float)Field(row, "referenceViewportHeight") - 2 * (int)Field(row, "verticalInset");
                var requestedBoardHeight = originalBoardHeight * Property<float>(template, "ArtworkScale");
                Assert.That(page.GetComponentsInChildren(RuntimeType("FacilityEffectCardView"), false), Is.Empty);
                foreach (var item in items)
                {
                    var artwork = Property<RawImage>(item, "Artwork");
                    Assert.That(artwork.rectTransform.rect.width / artwork.rectTransform.rect.height,
                        Is.EqualTo(sprite.rect.width / sprite.rect.height).Within(.002f));
                    Assert.That(artwork.rectTransform.rect.height, Is.EqualTo(requestedBoardHeight).Within(.5f));
                }
                Call(page, "RestoreScrollPosition", 1f);
                Refresh(page);
                AssertWithin(Property<RawImage>(items[0], "Artwork").rectTransform, scroll.viewport);
                Call(page, "RestoreScrollPosition", 0f);
                Refresh(page);
                AssertWithin(Property<RawImage>(items[items.Count - 1], "Artwork").rectTransform, scroll.viewport);
                Call(page, "ClearDynamicContent");
                Assert.That(body.padding.top, Is.EqualTo(originalTop));
                Assert.That(body.padding.bottom, Is.EqualTo(originalBottom));
                Assert.That(header.preferredHeight, Is.EqualTo(originalHeader));
                Assert.That(footer.preferredHeight, Is.EqualTo(originalFooter));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(page.gameObject);
                UnityEngine.Object.DestroyImmediate(sprite);
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        [TestCase("CharacterCardEffectChoiceDialog")]
        [TestCase("FacilityEffectChoiceDialog")]
        public void ArtworkSelectionUsesCardPicker_AndUntypedValueChoiceIsRejected(string typeName)
        {
            var dialog = NewDialog(typeName);
            ShowSelection(dialog, NewSelection(FacilityIds(2)), false);
            Assert.That(Property<bool>(Page(dialog), "IsCardPicker"), Is.True);
            var error = Assert.Throws<TargetInvocationException>(() =>
                ShowSelection(dialog, NewSelection(new[] { "originium", "iron" }), false));
            Assert.That(error.InnerException, Is.InstanceOf<InvalidOperationException>());
            Assert.That(error.InnerException.Message, Does.Contain("ordinary_option_row_retired"));
            var page = Page(dialog);
            Assert.That(Property<bool>(page, "IsCardPicker"), Is.False);
            Assert.That(Cards(page), Is.Empty);
            Assert.That(page.GetComponentsInChildren(RuntimeType("EffectDialogOptionRowView"), false), Is.Empty,
                "无正式目标语义的值菜单不得创建退役条目");
        }

        [Test]
        public void ResourceSaleAndExtensionHubKeepTheirOriginalShell()
        {
            var character = NewDialog("CharacterCardEffectChoiceDialog");
            Call(character, "ShowResourceSale", new[] { "验证资源" }, new[] { 3 }, new[] { 2 },
                new Action<IReadOnlyList<int>>(_ => { }), new Action(() => { }));
            Assert.That(Property<bool>(Page(character), "IsCardPicker"), Is.False);
            Assert.That(Page(character).GetComponentsInChildren(RuntimeType("EffectDialogResourceRowView"), false).Length,
                Is.EqualTo(1));
            var facility = NewDialog("FacilityEffectChoiceDialog");
            var optionType = RuntimeType("FacilityEffectCardOption");
            var options = Array.CreateInstance(optionType, 1);
            options.SetValue(Activator.CreateInstance(optionType,
                new object[] { FacilityIds(1)[0], "验证建设候选", true }), 0);
            Call(facility, "ShowExtensionHubOptions", options, new Action(() => { }),
                new Action<string, int>((_, __) => { }), new Action(() => { }), new Action(() => { }));
            Assert.That(Property<bool>(Page(facility), "IsCardPicker"), Is.False);
        }

        [TestCase("CharacterCardEffectChoiceDialog", false)]
        [TestCase("FacilityEffectChoiceDialog", false)]
        [TestCase("CharacterCardEffectChoiceDialog", true)]
        [TestCase("FacilityEffectChoiceDialog", true)]
        public void ExplicitCardSelectionWithoutArtworkKeepsRealCardsAndSubmissionBoundary(string host, bool readOnly)
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            try
            {
                var ids = new[] { "isolated.card.missing.1", "isolated.card.missing.2" };
                var dialog = NewDialog(host);
                var spec = NewSelection(ids);
                var request = (InteractionRequestProjection)Field(spec, "Request");
                var original = Newtonsoft.Json.JsonConvert.SerializeObject(request);
                var selected = new List<string>();
                int submissions = 0;
                bool current = true;
                Set(spec, "IsCardSelection", true);
                Set(spec, "ReadOnly", readOnly);
                Set(spec, "CardSprite", new Func<string, Sprite>(_ => null));
                Set(spec, "Select", new Action<string>(id => selected.Add(id)));
                Set(spec, "Confirm", new Action(() => submissions++));
                Set(spec, "IsCurrent", new Func<bool>(() => current));
                foreach (var id in ids)
                    LogAssert.Expect(LogType.Warning, "[card_artwork_missing] request=" + request.InteractionId + " item=" + id);
                ShowSelection(dialog, spec, false);
                var page = Page(dialog);
                var cards = Cards(page);
                Assert.That(Property<bool>(page, "IsCardPicker"), Is.True);
                Assert.That(cards, Has.Length.EqualTo(2));
                Assert.That(page.GetComponentsInChildren(RuntimeType("EffectDialogOptionRowView"), false), Is.Empty);
                for (int i = 0; i < cards.Length; i++)
                {
                    Assert.That(Property<RawImage>(cards[i], "CardImage").texture, Is.Null);
                    Assert.That(Property<Text>(cards[i], "FallbackLabel").text, Is.EqualTo(ids[i]));
                    Assert.That(Property<Text>(cards[i], "FallbackLabel").gameObject.activeSelf, Is.True);
                }
                Property<Button>(cards[1], "Button").onClick.Invoke();
                Assert.That(selected, Is.EqualTo(readOnly ? Array.Empty<string>() : new[] { ids[1] }));
                Assert.That(submissions, Is.Zero, "点卡只选草稿；只读页不得提交业务。");
                if (readOnly) Assert.That(FindButton(page, "Confirm Selection"), Is.Null);
                else
                {
                    Set(spec, "SelectedIds", new[] { ids[1] });
                    foreach (var id in ids)
                        LogAssert.Expect(LogType.Warning, "[card_artwork_missing] request=" + request.InteractionId + " item=" + id);
                    ShowSelection(dialog, spec, true);
                    var confirm = FindButton(Page(dialog), "Confirm Selection");
                    Assert.That(confirm.interactable, Is.True);
                    confirm.onClick.Invoke(); confirm.onClick.Invoke();
                    Assert.That(submissions, Is.EqualTo(1));
                }
                current = false;
                Property<Button>(Cards(Page(dialog))[0], "Button").onClick.Invoke();
                Assert.That(selected, Is.EqualTo(readOnly ? Array.Empty<string>() : new[] { ids[1] }));
                Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(request), Is.EqualTo(original));
                artifacts.WriteLabeledText("缺图卡牌语义与实际操作", Newtonsoft.Json.JsonConvert.SerializeObject(new { host, readOnly, request, selected, submissions }));
            }
            finally { artifacts.Finish(); }
        }

        [Test]
        public void CoverSelectionWithoutArtworkKeepsActualCardIdsAndCachedDraft()
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            try
            {
                var dialog = NewDialog("CharacterCardEffectChoiceDialog");
                var ids = new[] { "isolated.cover.missing.1", "isolated.cover.missing.2" };
                string selected = ids[0];
                int submissions = 0;
                foreach (var id in ids)
                    LogAssert.Expect(LogType.Warning, "[card_artwork_missing] request=character-cover item=" + id);
                void Show() => Call(dialog, "ShowCoverSelection", ids, selected, new Func<string, bool>(_ => true),
                    new Action<string>(id => selected = id), new Action(() => submissions++), "isolated.cover.context");
                Show();
                var page = Page(dialog);
                Assert.That(Property<bool>(page, "IsCardPicker"), Is.True);
                Assert.That(Cards(page), Has.Length.EqualTo(2));
                Assert.That(page.GetComponentsInChildren(RuntimeType("EffectDialogOptionRowView"), false), Is.Empty);
                Property<Button>(Cards(page)[1], "Button").onClick.Invoke();
                Assert.That(selected, Is.EqualTo(ids[1]));
                Assert.That(submissions, Is.Zero);
                Show();
                Assert.That(Page(dialog), Is.SameAs(page), "刷新盖放草稿复用原卡牌页。");
                FindButton(page, "Confirm Selection").onClick.Invoke();
                Assert.That(submissions, Is.EqualTo(1));
                artifacts.WriteLabeledText("原盖放入口缺图与草稿", Newtonsoft.Json.JsonConvert.SerializeObject(new { ids, selected, submissions }));
            }
            finally { artifacts.Finish(); }
        }

        [Test]
        public void ReusedCoverPageUsesTheLatestSelectionAndConfirmationCallbacks()
        {
            var dialog = NewDialog("CharacterCardEffectChoiceDialog");
            var ids = new[] { "isolated.cover.latest.1", "isolated.cover.latest.2" };
            foreach (var id in ids)
                LogAssert.Expect(LogType.Warning, "[card_artwork_missing] request=character-cover item=" + id);
            int oldSelections = 0, oldConfirms = 0, newSelections = 0, newConfirms = 0;
            string selected = null;
            Call(dialog, "ShowCoverSelection", ids, selected, new Func<string, bool>(_ => true),
                new Action<string>(_ => oldSelections++), new Action(() => oldConfirms++), "same-request");
            var page = Page(dialog);
            void ShowCurrent() => Call(dialog, "ShowCoverSelection", ids, selected,
                new Func<string, bool>(id => id == ids[1]),
                new Action<string>(id => { selected = id; newSelections++; }),
                new Action(() => newConfirms++), "same-request");
            ShowCurrent();
            Assert.That(Page(dialog), Is.SameAs(page));
            Assert.That(Property<Button>(Cards(page)[0], "Button").interactable, Is.False);
            Property<Button>(Cards(page)[1], "Button").onClick.Invoke();
            Assert.That(selected, Is.EqualTo(ids[1]));
            Assert.That(newSelections, Is.EqualTo(1));
            Assert.That(oldSelections, Is.Zero);
            ShowCurrent();
            FindButton(page, "Confirm Selection").onClick.Invoke();
            Assert.That(newConfirms, Is.EqualTo(1));
            Assert.That(oldConfirms, Is.Zero);
        }

        [TestCase("CharacterCardEffectChoiceDialog", "character")]
        [TestCase("CharacterCardEffectChoiceDialog", "facility")]
        [TestCase("CharacterCardEffectChoiceDialog", "event")]
        [TestCase("CharacterCardEffectChoiceDialog", "award")]
        [TestCase("FacilityEffectChoiceDialog", "character")]
        [TestCase("FacilityEffectChoiceDialog", "facility")]
        [TestCase("FacilityEffectChoiceDialog", "event")]
        [TestCase("FacilityEffectChoiceDialog", "award")]
        public void GenericSelectionUsesDeclaredCardTypeWithoutLoadingArtwork(string host, string contentType)
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            try
            {
                var pack = (ExternalContentPack)RuntimeType("ExternalContentRuntime").GetProperty("Pack").GetValue(null);
                var definition = pack.ActiveDefinitions.Concat(pack.Definitions).First(value => value.Enabled && value.ContentType == contentType);
                var id = "isolated.opaque." + contentType;
                var spec = NewSelection(new[] { id });
                var request = (InteractionRequestProjection)Field(spec, "Request");
                request.PromptParameters = YC.Domain.State.NormalizedValue.CreateObject(new List<YC.Domain.State.NormalizedValueEntry>
                {
                    new YC.Domain.State.NormalizedValueEntry { Name = "candidateDefinitionIds", Value =
                        YC.Domain.State.NormalizedValue.CreateArray(new List<YC.Domain.State.NormalizedValue> {
                            YC.Domain.State.NormalizedValue.CreateString(definition.DefinitionId) }) }
                });
                var before = Newtonsoft.Json.JsonConvert.SerializeObject(request);
                Set(spec, "CardSprite", new Func<string, Sprite>(_ => null));
                string selected = null;
                Set(spec, "Select", new Action<string>(value => selected = value));
                LogAssert.Expect(LogType.Warning, "[card_artwork_missing] request=" + request.InteractionId + " item=" + id);
                var dialog = NewDialog(host);
                ShowSelection(dialog, spec, false);
                var page = Page(dialog);
                Assert.That(Property<bool>(page, "IsCardPicker"), Is.True);
                Assert.That(Cards(page), Has.Length.EqualTo(1));
                Assert.That(page.GetComponentsInChildren(RuntimeType("EffectDialogOptionRowView"), false), Is.Empty);
                Assert.That(Property<RawImage>(Cards(page)[0], "CardImage").texture, Is.Null);
                Assert.That(Property<Text>(Cards(page)[0], "FallbackLabel").text, Is.EqualTo(id));
                Property<Button>(Cards(page)[0], "Button").onClick.Invoke();
                Assert.That(selected, Is.EqualTo(id), "显示定义不能替换实际候选答案。");
                Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(request), Is.EqualTo(before));
                artifacts.WriteLabeledText("正式候选定义与缺图卡牌路由", Newtonsoft.Json.JsonConvert.SerializeObject(new { host, contentType, request, selected }));
            }
            finally { artifacts.Finish(); }
        }

        [TestCase("CharacterCardEffectChoiceDialog")]
        [TestCase("FacilityEffectChoiceDialog")]
        public void CardDefinitionNamedExecutionBranchKeepsLogicAndNeverProbesArtwork(string host)
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            try
            {
                var id = FacilityIds(1)[0];
                var spec = NewSelection(new[] { id });
                var request = (InteractionRequestProjection)Field(spec, "Request");
                request.AnswerSchema = "candidate_id";
                request.InteractionTypeId = "effect.choice.execute";
                int imageCalls = 0, selections = 0;
                Set(spec, "ExecuteImmediately", true);
                Set(spec, "CardSprite", new Func<string, Sprite>(_ => { imageCalls++; throw new InvalidOperationException("逻辑分支不应查询图片"); }));
                Set(spec, "Select", new Action<string>(value => { Assert.That(value, Is.EqualTo(id)); selections++; }));
                var dialog = NewDialog(host);
                ShowSelection(dialog, spec, false);
                var page = Page(dialog);
                Assert.That(Property<bool>(page, "IsCardPicker"), Is.False);
                Assert.That(Cards(page), Is.Empty);
                var rows = page.GetComponentsInChildren(RuntimeType("UiEffectRowView"), false);
                Assert.That(rows, Has.Length.EqualTo(1));
                var button = Property<Button>(rows[0], "StatusButton");
                Assert.That(button, Is.Not.Null);
                button.onClick.Invoke(); button.onClick.Invoke();
                Assert.That(selections, Is.EqualTo(1));
                Assert.That(imageCalls, Is.Zero);
                artifacts.WriteLabeledText("逻辑语义优先于同名卡牌定义", Newtonsoft.Json.JsonConvert.SerializeObject(new { host, request, imageCalls, selections }));
            }
            finally { artifacts.Finish(); }
        }

        [TestCase("CharacterCardEffectChoiceDialog")]
        [TestCase("FacilityEffectChoiceDialog")]
        public void VisibleCandidateResolverKeepsOpaqueItemOnCardPageWithoutDefinitionArray(string host)
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            try
            {
                var id = "isolated.visible.opaque.facility";
                var definition = FacilityIds(1)[0];
                var spec = NewSelection(new[] { id });
                Set(spec, "ResolveCardDefinition", new Func<string, string>(value => value == id ? definition : null));
                Set(spec, "CardSprite", new Func<string, Sprite>(_ => null));
                LogAssert.Expect(LogType.Warning, "[card_artwork_missing] request=card-picker-ui-test item=" + id);
                var dialog = NewDialog(host);
                ShowSelection(dialog, spec, false);
                Assert.That(Property<bool>(Page(dialog), "IsCardPicker"), Is.True);
                Assert.That(Cards(Page(dialog)), Has.Length.EqualTo(1));
                Assert.That(Property<Text>(Cards(Page(dialog))[0], "FallbackLabel").text, Is.EqualTo(id));
                artifacts.WriteLabeledText("可见实例定义解析无提示数组", Newtonsoft.Json.JsonConvert.SerializeObject(new { host, id, definition }));
            }
            finally { artifacts.Finish(); }
        }

        [Test]
        public void CardTypeClassificationDoesNotConsultHostInstanceResolverOrDirtyCatalog()
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            var catalog = UnityEngine.Object.Instantiate(Property<ScriptableObject>(registry, "CardVisualCatalog"));
            try
            {
                int calls = 0;
                Call(catalog, "BindRuntimeDefinitions", new Func<string, string>(_ => { calls++; throw new InvalidOperationException("不得读取Host实例"); }));
                bool dirty = EditorUtility.IsDirty(catalog);
                Assert.That((bool)Call(catalog, "IsCardDefinition", "isolated.hidden.opaque"), Is.False);
                Assert.That((bool)Call(catalog, "IsCardDefinition", "character.red.p1.liskarm"), Is.False,
                    "不从实例名或后缀猜卡牌定义；实例须由正式声明或可见投影解析。");
                Assert.That((bool)Call(catalog, "IsCardDefinition", FacilityIds(1)[0]), Is.True);
                Assert.That(calls, Is.Zero);
                Assert.That(EditorUtility.IsDirty(catalog), Is.EqualTo(dirty));
                artifacts.WriteLabeledText("类型分流不读取Host实例", Newtonsoft.Json.JsonConvert.SerializeObject(new { calls, dirty }));
            }
            finally { UnityEngine.Object.DestroyImmediate(catalog); artifacts.Finish(); }
        }

        [Test]
        public void OptionalLogicalChoiceDoesNotInferCardsFromDefinitionNamedCandidates()
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            try
            {
                var spec = NewSelection(FacilityIds(1));
                var request = (InteractionRequestProjection)Field(spec, "Request");
                request.InteractionTypeId = "effect.choice.execute";
                request.MinSelections = 0;
                request.AllowDecline = true;
                int imageCalls = 0;
                Set(spec, "CardSprite", new Func<string, Sprite>(_ => { imageCalls++; throw new InvalidOperationException("逻辑请求不查图"); }));
                Call(spec, "BindCardSemantics", Property<ScriptableObject>(registry, "CardVisualCatalog"));
                Assert.That((bool)Call(spec, "ShouldUseCardPicker"), Is.False);
                Assert.That(imageCalls, Is.Zero);
                artifacts.WriteLabeledText("可放弃逻辑请求的语义优先级", Newtonsoft.Json.JsonConvert.SerializeObject(new { request, imageCalls }));
            }
            finally { artifacts.Finish(); }
        }

        [Test]
        public void DetailsReturnPreservesHorizontalScrollAndDraftWithoutSelectingOrSubmitting()
        {
            var ids = FacilityIds(9);
            var dialog = NewDialog("CharacterCardEffectChoiceDialog");
            var spec = NewSelection(ids);
            var selected = ids[1];
            var selectCalls = 0;
            var submissions = 0;
            Set(spec, "SelectedIds", new[] { selected });
            Set(spec, "Select", new Action<string>(_ => selectCalls++));
            Set(spec, "Confirm", new Action(() => submissions++));
            ShowSelection(dialog, spec, false);
            var page = Page(dialog);
            Call(page, "RestoreScrollPosition", .27f);
            Refresh(page);
            Assert.That(Property<ScrollRect>(page, "OptionScroll").horizontalNormalizedPosition,
                Is.EqualTo(.73f).Within(.002f));
            ShowSelection(dialog, spec, true);
            page = Page(dialog);
            Refresh(page);
            Assert.That(Property<float>(page, "ScrollPosition"), Is.EqualTo(.27f).Within(.002f));
            var cards = Cards(page);
            Assert.That(Property<Image>(cards[1], "SelectionImage").enabled, Is.False);
            Assert.That(Property<object>(Property<Component>(cards[1], "SelectionEffect"), "State").ToString(), Is.EqualTo("Selected"));
            OpenCardPreview(Property<Button>(cards[cards.Length - 1], "Button"));
            Assert.That(selectCalls, Is.Zero, "打开详情不得切换预选。");
            Assert.That(submissions, Is.Zero, "打开详情不得提交。");
            var shell = Field(dialog, "shell");
            var viewer = Field(shell, "cardViewer");
            Assert.That(viewer, Is.Not.Null);
            Assert.That(Property<bool>(viewer, "IsShowing"), Is.True);
            Property<ScrollRect>(page, "OptionScroll").horizontalNormalizedPosition = 0;
            Call(viewer, "OnPointerClick", new PointerEventData(EventSystem.current)
                { button = PointerEventData.InputButton.Left, clickCount = 1 });
            Refresh(page);
            Assert.That(Page(dialog), Is.SameAs(page));
            Assert.That(Property<float>(page, "ScrollPosition"), Is.EqualTo(.27f).Within(.002f));
            Assert.That(Property<Image>(cards[1], "SelectionImage").enabled, Is.False);
            Assert.That(Property<object>(Property<Component>(cards[1], "SelectionEffect"), "State").ToString(), Is.EqualTo("Selected"));
            Assert.That(selectCalls, Is.Zero);
            Assert.That(submissions, Is.Zero);
        }

        [Test]
        public void CardSelectionIsDraftOnly_AndReadOnlyCardsHaveNoConfirmation()
        {
            var ids = FacilityIds(2);
            var dialog = NewDialog("CharacterCardEffectChoiceDialog");
            var spec = NewSelection(ids);
            string selected = null;
            var submissions = 0;
            Set(spec, "Select", new Action<string>(id => selected = id));
            Set(spec, "Confirm", new Action(() => submissions++));
            ShowSelection(dialog, spec, false);
            var confirm = FindButton(Page(dialog), "Confirm Selection");
            Assert.That(confirm.interactable, Is.False);
            Property<Button>(Cards(Page(dialog))[1], "Button").onClick.Invoke();
            Assert.That(selected, Is.EqualTo(ids[1]));
            Assert.That(submissions, Is.Zero);
            Set(spec, "SelectedIds", new[] { selected });
            ShowSelection(dialog, spec, true);
            confirm = FindButton(Page(dialog), "Confirm Selection");
            Assert.That(confirm.interactable, Is.True);
            confirm.onClick.Invoke();
            confirm.onClick.Invoke();
            Assert.That(submissions, Is.EqualTo(1));
            Set(spec, "ReadOnly", true);
            ShowSelection(dialog, spec, false);
            Assert.That(FindButton(Page(dialog), "Confirm Selection"), Is.Null);
            foreach (var card in Cards(Page(dialog)))
            {
                var previousSelection = selected;
                Property<Button>(card, "Button").onClick.Invoke();
                Assert.That(selected, Is.EqualTo(previousSelection), "只读卡牌点击不得改变业务选择。");
                Assert.That(submissions, Is.EqualTo(1));
                OpenCardPreview(Property<Button>(card, "Button"));
                var viewer = Field(Field(dialog, "shell"), "cardViewer");
                Assert.That(Property<bool>(viewer, "IsShowing"), Is.True,
                    "只读卡牌仍可通过查看手势打开。");
                Call(viewer, "Close");
            }
        }

        [Test]
        public void ActionSelection_BackgroundClickDoesNotCancelBusinessSelection()
        {
            var dialog = NewDialog("CharacterCardEffectChoiceDialog");
            var spec = NewSelection(FacilityIds(2));
            var cancellations = 0;
            ((InteractionRequestProjection)Field(spec, "Request")).AllowDecline = true;
            Set(spec, "CloseOnBackgroundClick", true);
            Set(spec, "Cancel", new Action(() => cancellations++));
            ShowSelection(dialog, spec, false);
            var page = Page(dialog);
            var background = Property<Image>(page, "OverlayImage").gameObject;
            ExecuteEvents.ExecuteHierarchy(background, new PointerEventData(EventSystem.current)
            {
                button = PointerEventData.InputButton.Left,
                pointerPressRaycast = new RaycastResult { gameObject = background }
            }, ExecuteEvents.pointerClickHandler);
            Assert.That(cancellations, Is.Zero, "空白关闭只允许显式启用的只读列表使用。");
            var cancel = FindButton(page, "Cancel Selection");
            Assert.That(cancel, Is.Not.Null);
            cancel.onClick.Invoke();
            Assert.That(cancellations, Is.EqualTo(1));
        }

        [Test]
        public void PageScaleClampsRequestedScaleToAvailableScreen()
        {
            var type = RuntimeType("CardPickerPageScale");
            var method = type.GetMethod("CalculateScale", BindingFlags.Public | BindingFlags.Static);
            float Scale(Vector2 baseline, Rect safe, Vector2 center) =>
                (float)method.Invoke(null, new object[] { baseline, safe, center, 1.2f });
            Assert.That(Scale(new Vector2(1488.1889f, 744.0944f), new Rect(0, 0, 1920, 1080), new Vector2(960, 540)),
                Is.EqualTo(1.2f).Within(.0001f));
            Assert.That(Scale(new Vector2(1059, 529.5f), new Rect(0, 0, 1366, 768), new Vector2(683, 384)),
                Is.EqualTo(1.2f).Within(.0001f));
            var clamped = Scale(new Vector2(1000, 500), new Rect(0, 0, 1024, 768), new Vector2(512, 384));
            Assert.That(clamped, Is.EqualTo(1.024f).Within(.0001f));
        }

        [TestCase(2, 1920)]
        [TestCase(3, 1920)]
        [TestCase(5, 1920)]
        [TestCase(2, 1024)]
        [TestCase(5, 1024)]
        public void LandscapeEventTemplateCards_RotateSlotFrameAndFitViewport(int count, int width)
        {
            ((RectTransform)canvasRoot.transform).sizeDelta = new Vector2(width, width * 9f / 16f);
            var landscape = new Texture2D(850, 600);
            var sprite = Sprite.Create(landscape, new Rect(0, 0, 850, 600), Vector2.one * .5f);
            try
            {
                var ids = Enumerable.Range(1, count).Select(i => "landscape.event." + i).ToArray();
                var spec = NewSelection(ids);
                Set(spec, "IsCardSelection", true);
                Set(spec, "CardSprite", new Func<string, Sprite>(_ => sprite));
                var selectCalls = 0;
                var submissions = 0;
                Set(spec, "Select", new Action<string>(_ => selectCalls++));
                Set(spec, "Confirm", new Action(() => submissions++));

                var dialog = NewDialog("CharacterCardEffectChoiceDialog");
                ShowSelection(dialog, spec, false);
                var page = Page(dialog);
                Assert.That(Property<bool>(page, "IsCardPicker"), Is.True);
                Refresh(page);

                var scroll = Property<ScrollRect>(page, "OptionScroll");
                var row = scroll.content.GetComponent(RuntimeType("CardPickerRowLayout"));
                Assert.That(Property<bool>(row, "FitsAvailableHeight"), Is.True);
                var cards = Cards(page);
                Assert.That(cards.Length, Is.EqualTo(count));
                foreach (var card in cards)
                {
                    var artwork = Property<RawImage>(card, "CardImage");
                    var slotFrame = Property<Image>(card, "Background").rectTransform;
                    Assert.That(artwork.rectTransform.rect.width, Is.GreaterThan(artwork.rectTransform.rect.height));
                    Assert.That(artwork.rectTransform.rect.width / artwork.rectTransform.rect.height,
                        Is.EqualTo(850f / 600f).Within(.002f));
                    Assert.That(Mathf.DeltaAngle(90f, slotFrame.localEulerAngles.z), Is.EqualTo(0f).Within(.1f),
                        "横版卡牌应旋转Card Slot 90度以保持护角与边框等比");
                    var artworkBounds = Bounds(artwork.rectTransform);
                    var corners = new Vector3[4];
                    slotFrame.GetWorldCorners(corners);
                    var frameBounds = Rect.MinMaxRect(
                        corners.Min(c => c.x), corners.Min(c => c.y),
                        corners.Max(c => c.x), corners.Max(c => c.y));
                    Assert.That(frameBounds.xMin, Is.LessThan(artworkBounds.xMin - 1f));
                    Assert.That(frameBounds.xMax, Is.GreaterThan(artworkBounds.xMax + 1f));
                    Assert.That(frameBounds.yMin, Is.LessThan(artworkBounds.yMin - 1f));
                    Assert.That(frameBounds.yMax, Is.GreaterThan(artworkBounds.yMax + 1f));
                }

                if (scroll.horizontalScrollbar.gameObject.activeInHierarchy)
                {
                    var barBounds = Bounds((RectTransform)scroll.horizontalScrollbar.transform);
                    var lastArtwork = Bounds(Property<RawImage>(cards[cards.Length - 1], "CardImage").rectTransform);
                    Assert.That(lastArtwork.yMin, Is.GreaterThanOrEqualTo(barBounds.yMax - .5f));
                }

                Call(page, "RestoreScrollPosition", 0f);
                Refresh(page);
                AssertWithin(Property<RawImage>(cards[cards.Length - 1], "CardImage").rectTransform, scroll.viewport);
                Call(page, "RestoreScrollPosition", 1f);
                Refresh(page);
                AssertWithin(Property<RawImage>(cards[0], "CardImage").rectTransform, scroll.viewport);

                OpenCardPreview(Property<Button>(cards[0], "Button"));
                var shell = Field(dialog, "shell");
                var viewer = Field(shell, "cardViewer");
                Assert.That(Property<bool>(viewer, "IsShowing"), Is.True);
                Assert.That(Property<Sprite>(viewer, "DisplayedSprite"), Is.SameAs(sprite));
                var viewerCard = Property<RawImage>(viewer, "CardImage").rectTransform;
                Assert.That(viewerCard.rect.width / viewerCard.rect.height, Is.EqualTo(850f / 600f).Within(.005f));
                Call(viewer, "OnPointerClick", new PointerEventData(EventSystem.current)
                    { button = PointerEventData.InputButton.Left, clickCount = 1 });
                Refresh(page);
                Assert.That(selectCalls, Is.Zero);
                Assert.That(submissions, Is.Zero);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(sprite);
                UnityEngine.Object.DestroyImmediate(landscape);
            }
        }

        [Test]
        public void DiyCardSelection_AllowsEntrepreneurCityStyleAndCardComponents_WhileRejectingNonCardComponents()
        {
            var runtimeType = RuntimeType("ExternalContentRuntime");
            var catalog = (ScriptableObject)Property<ScriptableObject>(registry, "CardVisualCatalog");
            var originalPack = (ExternalContentPack)runtimeType.GetProperty("Pack").GetValue(null);
            var packField = runtimeType.GetField("pack", BindingFlags.Static | BindingFlags.NonPublic);
            try
            {
                var entrepreneurAbility = originalPack.Definitions.First(d => d.Enabled && d.ContentType == "entrepreneur_ability");
                var entrepreneurRound = originalPack.Definitions.First(d => d.Enabled && d.ContentType == "entrepreneur_round");
                var candidateFace = entrepreneurRound.Data["faces"].First();
                var roundCandidateId = (string)candidateFace["candidateId"];
                var roundFaceId = (string)candidateFace["faceId"];
                var cityStyle = originalPack.Definitions.First(d => d.Enabled && d.ContentType == "city_style");

                Assert.That((bool)Call(catalog, "IsCardDefinition", entrepreneurAbility.DefinitionId), Is.True);
                Assert.That((bool)Call(catalog, "IsCardDefinition", entrepreneurRound.DefinitionId), Is.True);
                Assert.That((bool)Call(catalog, "IsCardDefinition", roundCandidateId), Is.True);
                Assert.That((bool)Call(catalog, "IsCardDefinition", cityStyle.DefinitionId), Is.True);
                Assert.That((bool)Call(catalog, "IsCardDefinition", "entrepreneur.component.die"), Is.False);
                Assert.That((bool)Call(catalog, "IsCardDefinition", "entrepreneur.component.gang_marker"), Is.False);

                Assert.That(Call(catalog, "GetCardSprite", entrepreneurAbility.DefinitionId, ""), Is.Not.Null);
                Assert.That(Call(catalog, "GetCardSprite", entrepreneurRound.DefinitionId, roundFaceId), Is.Not.Null);
                Assert.That(Call(catalog, "GetCardSprite", roundCandidateId, ""), Is.Not.Null);
                Assert.That(Call(catalog, "GetCardSprite", cityStyle.DefinitionId, ""), Is.Not.Null);

                var customComponentJson = @"{
  ""enabled"": true,
  ""definitionId"": ""diy.test.card_component"",
  ""contentType"": ""component"",
  ""version"": ""1.0.0"",
  ""displayName"": ""测试横版卡牌组件"",
  ""artwork"": """ + entrepreneurAbility.Artwork.Replace("\\", "\\\\") + @""",
  ""expansionId"": ""core"",
  ""replaces"": null,
  ""itemTypeId"": ""core.card"",
  ""requiredMechanisms"": [],
  ""requiredCapabilities"": [],
  ""tags"": [],
  ""playerMarkerZones"": [],
  ""abilities"": [],
  ""abilitySources"": [],
  ""abilityHandlers"": [],
  ""cardZones"": [],
  ""usageTracks"": [],
  ""data"": {}
}";
                var manifest = (Newtonsoft.Json.Linq.JObject)originalPack.Manifest.DeepClone();
                ((Newtonsoft.Json.Linq.JArray)manifest["definitions"]).Add("component/diy.test.card_component.json");
                var overridePack = originalPack.CreateWithOverrides(new Dictionary<string, string>
                {
                    { "pack.json", manifest.ToString(Newtonsoft.Json.Formatting.None) },
                    { "component/diy.test.card_component.json", customComponentJson }
                });
                packField.SetValue(null, overridePack);

                Assert.That((bool)Call(catalog, "IsCardDefinition", "diy.test.card_component"), Is.True);

                var map = YC.Domain.Maps.StaticMapDefinitions.CreateThreePlayerMap();
                var items = new List<YC.Domain.Items.ItemRecipeEntry>
                {
                    new YC.Domain.Items.ItemRecipeEntry { EntryId = "ability", DefinitionId = entrepreneurAbility.DefinitionId, TypeId = entrepreneurAbility.ItemTypeId, Quantity = 1, PerPlayer = false, InitialZoneRole = "reserve" },
                    new YC.Domain.Items.ItemRecipeEntry { EntryId = "round", DefinitionId = entrepreneurRound.DefinitionId, TypeId = entrepreneurRound.ItemTypeId, Quantity = 1, PerPlayer = false, InitialZoneRole = "reserve" }
                };
                var state = new YC.Domain.Items.ItemZoneStateFactory().CreateForSetup(new YC.Domain.State.GameState
                {
                    GameId = "diy-choice-entrepreneur-test",
                    MapId = map.MapId,
                    ContentPackHash = overridePack.ContentHash,
                    LaunchPlayerOrder = new List<int> { 1, 2 },
                    RuleConfiguration = new YC.Domain.Rules.GameRuleConfiguration { MapId = map.MapId, PlayerCount = 2, ContentPackHash = overridePack.ContentHash },
                    Players = new List<YC.Domain.State.PlayerState>
                    {
                        new YC.Domain.State.PlayerState { PlayerId = 1, Name = "一" },
                        new YC.Domain.State.PlayerState { PlayerId = 2, Name = "二" }
                    },
                    PreparationRuntime = new YC.Domain.Rules.PreparationRuntimeState { Stage = "complete" }
                }, map, items);

                var abilityItem = state.ItemZones.Items.Single(i => i.DefinitionId == entrepreneurAbility.DefinitionId);
                var roundItem = state.ItemZones.Items.Single(i => i.DefinitionId == entrepreneurRound.DefinitionId);
                roundItem.LocalState.Properties.Add(new YC.Domain.State.NormalizedValueEntry
                {
                    Name = "activeFaceId",
                    Value = YC.Domain.State.NormalizedValue.CreateString(roundFaceId)
                });
                roundItem.LocalState = YC.Domain.State.NormalizedValue.CreateObject(roundItem.LocalState.Properties);

                var effectRegistry = new YC.Domain.Effects.EffectRegistry { ContentPackHash = overridePack.ContentHash };
                YC.Domain.Effects.GenericLuaEffectExecutor.Register(effectRegistry);
                var choiceSpec = YC.Domain.Effects.EffectSpec.Create(
                    YC.Domain.Effects.LuaDomainEffectTypeIds.Choice,
                    YC.Domain.Effects.ItemTransferEffectExecutor.Object(
                        "player", YC.Domain.State.NormalizedValue.CreateString("1"),
                        "options", YC.Domain.Effects.ItemTransferEffectExecutor.Strings(new[] { abilityItem.ItemId, roundItem.ItemId, "diy.test.card_component" })),
                    1);
                var engine = new YC.Domain.Effects.EffectTreeExecutor(state, effectRegistry);
                engine.CreateRoot(choiceSpec);
                engine.RunUntilQuiescent();

                var request = state.EffectRuntime.InteractionRequests.Single(r => r.Status == "open");
                var projection = InteractionRequestProjector.ProjectForPlayer(request, 1);
                var dialog = NewDialog("CharacterCardEffectChoiceDialog");
                var spec = NewSelection(projection.CandidateIds);
                Set(spec, "Request", projection);
                ShowSelection(dialog, spec, false);

                var page = Page(dialog);
                Assert.That(Property<bool>(page, "IsCardPicker"), Is.True);
                var cards = Cards(page);
                Assert.That(cards, Has.Length.EqualTo(3));
                foreach (var card in cards)
                    Assert.That(Property<RawImage>(card, "CardImage").texture, Is.Not.Null);
            }
            finally
            {
                packField.SetValue(null, originalPack);
            }
        }

        private static void OpenCardPreview(Button card)
        {
            ExecuteEvents.Execute(card.gameObject, new PointerEventData(EventSystem.current)
                { button = PointerEventData.InputButton.Right, clickCount = 1 }, ExecuteEvents.pointerClickHandler);
        }

        private object NewDialog(string name)
        {
            var dialog = Activator.CreateInstance(RuntimeType(name), InstanceFlags, null,
                new object[] { registry, (RectTransform)canvasRoot.transform }, null);
            dialogs.Add(dialog);
            return dialog;
        }

        private object NewSelection(IReadOnlyList<string> ids)
        {
            var spec = Activator.CreateInstance(RuntimeType("EffectDialogSelectionSpec"), true);
            Set(spec, "Request", new InteractionRequestProjection
            {
                InteractionId = "card-picker-ui-test", VisibleToViewer = true, Status = "open",
                CandidateIds = new List<string>(ids), MinSelections = 1, MaxSelections = 1
            });
            Set(spec, "SelectedIds", new string[0]);
            Set(spec, "IsEffectPage", false);
            Set(spec, "Label", new Func<string, string>(id => id));
            Set(spec, "IsCurrent", new Func<bool>(() => true));
            return spec;
        }

        private string[] FacilityIds(int count)
        {
            var runtime = RuntimeType("ExternalContentRuntime");
            var pack = (ExternalContentPack)runtime.GetProperty("Pack").GetValue(null);
            var ids = pack.ActiveDefinitions.Where(definition => definition.ContentType == "facility")
                .Select(definition => definition.RuntimeId).Take(count).ToArray();
            Assert.That(ids.Length, Is.EqualTo(count), "外部内容包没有足够的设施卡供交互验证。");
            return ids;
        }

        private static void ShowSelection(object dialog, object spec, bool preserveScroll) =>
            Call(dialog, "ShowSelection", "卡牌选择验证", "验证显示与操作，不进行规则结算。", spec, preserveScroll);
        private static Component Page(object dialog) => (Component)Field(Field(dialog, "shell"), "view");
        private static Component[] Cards(Component page) =>
            page.GetComponentsInChildren(RuntimeType("FacilityEffectCardView"), false);
        private static Button FindButton(Component page, string name) =>
            Array.Find(page.GetComponentsInChildren<Button>(false), button => button.name == name);
        private static Type RuntimeType(string name) => Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);
        private static object Field(object source, string name) => source.GetType().GetField(name, InstanceFlags).GetValue(source);
        private static void Set(object source, string name, object value) => source.GetType().GetField(name, InstanceFlags).SetValue(source, value);
        private static T Property<T>(object source, string name) => (T)source.GetType().GetProperty(name, InstanceFlags).GetValue(source);
        private static object Call(object source, string name, params object[] args) =>
            source.GetType().GetMethod(name, InstanceFlags).Invoke(source, args);
        private static void Refresh(Component page)
        {
            Canvas.ForceUpdateCanvases();
            for (int pass = 0; pass < 2; pass++)
            {
                // 独立ILayoutSelfController可能位于没有LayoutGroup的中间层，根重建不会遍历到它。
                foreach (var rect in page.GetComponentsInChildren<Behaviour>()
                    .Where(component => component.isActiveAndEnabled && component is ILayoutController)
                    .Select(component => component.transform as RectTransform).Where(rect => rect != null)
                    .Distinct().OrderBy(rect => LayoutDepth(rect)))
                    LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
                Canvas.ForceUpdateCanvases();
            }
        }
        private static int LayoutDepth(Transform value)
        {
            int depth = 0;
            for (var parent = value.parent; parent != null; parent = parent.parent) depth++;
            return depth;
        }
        private static Rect Bounds(RectTransform rect)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            return Rect.MinMaxRect(corners[0].x, corners[0].y, corners[2].x, corners[2].y);
        }
        private static void AssertWithin(RectTransform child, RectTransform parent)
        {
            var c = Bounds(child);
            var p = Bounds(parent);
            const float tolerance = .25f;
            Assert.That(c.xMin, Is.GreaterThanOrEqualTo(p.xMin - tolerance), child.name);
            Assert.That(c.yMin, Is.GreaterThanOrEqualTo(p.yMin - tolerance), child.name);
            Assert.That(c.xMax, Is.LessThanOrEqualTo(p.xMax + tolerance), child.name);
            Assert.That(c.yMax, Is.LessThanOrEqualTo(p.yMax + tolerance), child.name);
        }
    }
}
