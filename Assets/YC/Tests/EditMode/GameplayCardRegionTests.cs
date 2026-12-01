using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using YC.Domain.Items;
using YC.Domain.State;
using YC.Presentation.Workflows;
using Object = UnityEngine.Object;

namespace YC.Tests.EditMode
{
    public sealed class GameplayCardRegionTests
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private const string Folder = "Assets/YC/Presentation/Prefabs/Gameplay/";
        private GameObject root;

        [SetUp]
        public void SetUp()
        {
            root = new GameObject("布局隔离画布", typeof(RectTransform), typeof(Canvas));
            root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            ((RectTransform)root.transform).sizeDelta = new Vector2(1920, 1080);
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(root);

        private Component Load(string path, string type)
        {
            var obj = Object.Instantiate(AssetDatabase.LoadAssetAtPath<GameObject>(Folder + path + ".prefab"), root.transform, false);
            obj.SetActive(true);
            return obj.GetComponentInChildren(Type.GetType("YC.Presentation." + type + ", Assembly-CSharp", true), true);
        }
        private static object Field(object obj, string key) => obj.GetType().GetField(key, Members).GetValue(obj);
        private static object Call(object obj, string key, params object[] args) => obj.GetType().GetMethod(key, Members).Invoke(obj, args);

        [Test]
        public void EntrepreneurStripSwitchesAxesAndRoutesCardDragsToItsScroll()
        {
            var strip = Load("GameplayInteractionHud", "EntrepreneurCardStrip");
            var scroll = (ScrollRect)Field(strip, "scroll");
            var viewport = scroll.viewport;
            var region = (RectTransform)viewport.parent;
            region.SetParent(root.transform, false);
            ((RectTransform)Field(strip, "characterHand")).SetParent(root.transform, false);
            region.anchorMin = region.anchorMax = Vector2.one * .5f;
            Assert.That(scroll.horizontalScrollbar == null && scroll.verticalScrollbar == null, Is.True);
            var mode = strip.GetType().GetField("direction", Members);
            void Resize(float width, float height, string direction)
            {
                region.sizeDelta = new Vector2(width, height);
                mode.SetValue(strip, Enum.Parse(mode.FieldType, direction));
                Call(strip, "LateUpdate");
                Canvas.ForceUpdateCanvases();
            }
            var slot = scroll.content.GetChild(0).gameObject;
            void CheckPacked(bool vertical)
            {
                for (int i = 1; i < scroll.content.childCount; i++)
                {
                    var a = (RectTransform)scroll.content.GetChild(i - 1);
                    var b = (RectTransform)scroll.content.GetChild(i);
                    var delta = b.anchoredPosition - a.anchoredPosition;
                    Assert.That(vertical ? -delta.y : delta.x,
                        Is.EqualTo(vertical ? a.rect.height : a.rect.width).Within(.01f), "相邻回合牌应沿排列轴边缘相接");
                }
            }
            Resize(130, 320, "Automatic");
            Assert.That(scroll.vertical && !scroll.horizontal, Is.True);
            var data = new PointerEventData(null) { pointerDrag = slot };
            ExecuteEvents.Execute(slot, data, ExecuteEvents.initializePotentialDrag);
            Assert.That(data.pointerDrag, Is.SameAs(scroll.gameObject));
            scroll.verticalNormalizedPosition = 0;
            Assert.That(scroll.content.anchoredPosition.y, Is.Positive);
            Resize(300, 150, "Automatic");
            Assert.That(scroll.horizontal && !scroll.vertical, Is.True);
            Assert.That(scroll.content.anchoredPosition.y, Is.Zero);
            Resize(424, 172, "Horizontal");
            Assert.That(scroll.horizontal || scroll.vertical, Is.False);
            CheckPacked(false);
            Resize(500, 180, "Vertical");
            Assert.That(scroll.vertical, Is.True);
            Resize(140, 1000, "Vertical");
            Assert.That(scroll.vertical, Is.False);
            Assert.That(scroll.content.childCount, Is.EqualTo(5));
            CheckPacked(true);
            var card = (RectTransform)slot.transform;
            Resize(424, 172, "Horizontal");
            float horizontalPadding = region.rect.width - viewport.rect.width;
            float exactWidth = card.rect.width * 5 + horizontalPadding;
            Resize(exactWidth - 2, 172, "Horizontal");
            Assert.That(scroll.horizontal, Is.True);
            Resize(exactWidth, 172, "Horizontal");
            Assert.That(scroll.horizontal, Is.False);
        }

        [Test]
        public void BuildButtonFitsTheFacilitySupplyCaptionInBothDisplayModes()
        {
            var view = Load("GameplayInteractionHud", "ActionPanelView");
            var label = (Text)Field(view, "buildButtonLabel");
            foreach (var viewing in new[] { false, true, false })
            {
                Call(view, "SetBuildSupplyMode", viewing);
                Assert.That(label.text, Is.EqualTo(Field(view, viewing ? "viewFacilitySupplyLabel" : "buildActionLabel")));
                Assert.That(label.preferredWidth, Is.LessThanOrEqualTo(label.rectTransform.rect.width + .1f));
                Assert.That(label.preferredHeight, Is.LessThanOrEqualTo(label.rectTransform.rect.height + .1f));
            }
        }

        [Test]
        public void ReturnedFacilitiesFormTheFirstBrowsableTokenPileAndClearOnRefresh()
        {
            var box = Load("Dialogs/Information/GameBoxPage", "GameBoxPageView");
            var hud = Load("GameplayInteractionHud", "GameplayDialogRegistry");
            var catalog = hud.GetType().GetProperty("CardVisualCatalog").GetValue(hud);
            GameBoxCardKind? inspected = null;
            Call(box, "Configure", (Action)(() => {}), (Action<GameBoxCardKind>)(kind => inspected = kind));
            var view = new GameStateView();
            view.GameBox.Tokens.Add(new GameBoxTokenState { Count = 3 });
            foreach (string id in new[] { "a", "b" })
                view.GameBox.Cards.Add(new GameBoxCardState { InstanceId = id, CardId = "entrepreneur.facility.additional_core_tower", Kind = GameBoxCardKind.Facility });
            Call(box, "RenderVisible", view, catalog);
            var tokens = (System.Collections.IList)Field(box, "tokens");
            var first = (Component)tokens[0];
            Assert.That(((Text)Field(first, "count")).text, Does.Contain("2"));
            Assert.That(((Image)Field(first, "artwork")).sprite, Is.Not.Null);
            var click = new PointerEventData(null) { button = PointerEventData.InputButton.Left };
            ExecuteEvents.Execute(first.gameObject, click, ExecuteEvents.pointerClickHandler);
            Assert.That(inspected, Is.EqualTo(GameBoxCardKind.Facility));
            Assert.That(((System.Collections.IList)Call(box, "Cards", inspected.Value)).Count, Is.EqualTo(2));
            view.GameBox.Cards.Clear();
            Call(box, "RenderVisible", view, catalog);
            inspected = null;
            ExecuteEvents.Execute(first.gameObject, click, ExecuteEvents.pointerClickHandler);
            Assert.That(inspected, Is.Null);
            Assert.That(((Text)Field(first, "count")).text, Does.Contain("3"));
        }

        [Test]
        public void MaylanderEnlargementTracksVisibleAwardsStillInThePool()
        {
            var ui = Load("GameplayInteractionHud", "GameplayExpansionUi");
            var page = Load("Dialogs/Enterprise/EnterpriseSelectionDialog", "EnterpriseSelectionDialogView");
            var view = new GameStateView();
            view.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "boards", TemplateId = "core.zone.enterprise_display" } });
            view.ItemZones.Zones.Add(new ZoneStateView { Zone = new ZoneInstanceState { ZoneId = "pool", LocalZoneId = "awards", TemplateId = "core.zone.reward_pool" } });
            var company = new ItemInstanceState { ItemId = "board", DefinitionId = "infected.enterprise.maylander_foundation", ZoneId = "boards" };
            view.ItemZones.Items.Add(company);
            var award = new ItemInstanceState { ItemId = "score", TypeId = "core.award_card", DefinitionId = "infected.award.score", ZoneId = "pool" };
            view.ItemZones.Items.Add(award);
            view.ItemZones.Items.Add(new ItemInstanceState { ItemId = "roads", TypeId = "core.award_card", DefinitionId = "infected.award.roads", ZoneId = "player" });
            var draft = (EnterpriseSelectionDraft)page.GetType().GetProperty("Draft").GetValue(page);
            void Refresh(int revision)
            {
                var board = (EnterpriseBoardProjection)Call(ui, "ProjectBoard", view, company.ItemId, company.DefinitionId);
                draft.Refresh(new EnterpriseSelectionProjection { RequestId = "browse", Revision = revision, Mode = EnterpriseSelectionMode.Company,
                    ReadOnly = true, Boards = new[] { board } });
            }
            Refresh(1);
            Call(page, "OpenDetails", company.ItemId);
            var host = (RectTransform)Field(page, "remainingAwards");
            var image = host.GetComponentsInChildren<Image>().Single();
            Assert.That(image.sprite, Is.Not.Null);
            Assert.That(image.GetComponent(Type.GetType("YC.Presentation.GameplayCardSlotView, Assembly-CSharp")), Is.Null);
            award.ZoneId = "player";
            Refresh(2);
            Call(page, "Render");
            Assert.That(host.gameObject.activeSelf, Is.False);
        }
    }
}
