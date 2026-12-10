#if UNITY_EDITOR || DEVELOPMENT_BUILD || YC_CROSSPLAY_FIXTURE
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using YC.Domain.Facilities;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Presentation.Validation
{
    public sealed partial class HotseatUiValidationDriver
    {
        private bool LayoutGalleryRequested => !string.IsNullOrEmpty(Argument("--yc-hud-layout-sizes="));
        private bool layoutGalleryCaptured;
        private readonly HashSet<string> checkedFoldedRequestPages = new HashSet<string>();

        private IEnumerator CheckFoldedRequestWhileBrowsing()
        {
            var frame = hud.Frame;
            var source = Read(frame, "visiblePage") as GameObject;
            if (source == null || !source.activeInHierarchy || source != Read(frame, "suspendedEffectPage") as GameObject ||
                !frame.FoldButton.IsInteractable() || !IsUiTargetVisible(frame.FoldButton.gameObject)) yield break;
            var pages = hud.GetComponent<GameplayInformationPages>();
            var expansion = hud.GetComponentInChildren<GameplayExpansionUi>(true);
            var cooperation = (Button)Read(expansion, "cooperationOpenButton");
            foreach (var (name, button) in new[] { ("企业合作", cooperation), ("游戏盒", pages.GameBoxButton), ("区域控制", pages.RegionButton) })
            {
                // 开局可先查看空企业区；首家企业正式进场后再验证企业面板的右键详情。
                string coverage = button == cooperation && (int)Read(expansion, "displayedCooperationCount") > 0 ? "有企业的合作页" : name;
                if (checkedFoldedRequestPages.Contains(coverage) || !button.isActiveAndEnabled || !button.IsInteractable()) continue;
                var request = Request;
                var choices = request.CandidateIds.ToArray();
                var revision = State.EffectRuntime.StateRevision;
                bool folded = frame.MainRegionsFolded;
                yield return Press(frame.FoldButton, "临时收起结算查看" + name);
                if (!IsUiTargetVisible(button.gameObject))
                {
                    yield return Press(frame.FoldButton, "返回结算继续当前请求");
                    continue;
                }
                yield return Press(button, "打开只读" + name);
                var info = Read(frame, "visiblePage") as GameObject;
                Require(info != null && info != source && info.activeInHierarchy && !source.activeInHierarchy &&
                    frame.FoldButton.IsInteractable(), name + "应允许直接展开已收起的结算");
                SaveCapture("结算中查看" + name);
                string childPage = null;
                GameObject child = null;
                if (info.TryGetComponent<EnterpriseSelectionDialogView>(out var boards))
                {
                    var board = VisiblePublicEnterpriseBoard(boards);
                    if (board != null)
                    {
                        yield return RightClickEnterpriseBoard(board);
                        child = (GameObject)Read(boards, "detailPage");
                        childPage = "企业面板详情";
                    }
                }
                else if (info.TryGetComponent<GameBoxPageView>(out var box))
                {
                    var events = ((InformationPileView)Read(box, "eventPile")).InspectButton;
                    if (events.IsInteractable() && IsUiTargetVisible(events.gameObject))
                    {
                        yield return Press(events, "查看游戏盒事件列表");
                        child = ((GameBoxEventListView)Read(pages, "eventBrowser")).gameObject;
                        childPage = "游戏盒事件列表";
                    }
                }
                if (childPage != null)
                {
                    Require(child != null && child.activeInHierarchy && frame.FoldButton.IsInteractable(), childPage + "应能展开原结算");
                    SaveCapture("结算中查看" + childPage);
                }
                yield return Press(frame.FoldButton, "从" + name + "直接展开原结算");
                Require(!info.activeInHierarchy && (child == null || !child.activeInHierarchy) &&
                    source.activeInHierarchy && Read(frame, "visiblePage") as GameObject == source &&
                    frame.MainRegionsFolded == folded && Request?.InteractionId == request.InteractionId &&
                    Request.CandidateIds.SequenceEqual(choices) && State.EffectRuntime.StateRevision == revision,
                    "资料页返回时结算实例、候选、规则版本或主页面状态发生变化");
                checkedFoldedRequestPages.Add(name);
                checkedFoldedRequestPages.Add(coverage);
                Append("结算中查看资料.jsonl", new { State.GameId, Page = name, ChildPage = childPage,
                    request.InteractionId, Revision = revision, Candidates = choices.Length });
            }
        }

        private static Button VisiblePublicEnterpriseBoard(EnterpriseSelectionDialogView boards)
        {
            var content = (RectTransform)Read(boards, "candidateContent");
            var targets = content.GetComponentsInChildren<EnterpriseTargetView>().Select(target => (Button)Read(target, "button"));
            var previews = content.GetComponentsInChildren<EnterpriseBoardItemView>().Select(item => (Button)Read(item, "boardPreviewButton"));
            return targets.Concat(previews).FirstOrDefault(button =>
                button != null && button.IsInteractable() && IsUiTargetVisible(button.gameObject));
        }

        private IEnumerator ConfigureLayoutGalleryRoom(StartMenuRoomPanelView room)
        {
            Require(!NetworkMode && ExpectedLocalPlayerCount >= 2 && ExpectedLocalPlayerCount <= 4,
                "主页面截图需要正常本地热座房间");
            var seats = (StartMenuRoomPanelView.SeatBinding[])Read(room, "seats");
            for (int i = 1; i < ExpectedLocalPlayerCount; i++)
            {
                yield return Press(seats[i].HotSeatButton, "添加本地玩家" + (i + 1));
                Require(room.DisplayedRoom.PlayerCount == i + 1, "座位没有正常加入");
            }
            string map = ExpectedLocalPlayerCount == 4 ? "map-four-players" : "map-three-players";
            var maps = (StartMenuRoomPanelView.ContentOption[])Read(room, "maps");
            if (room.DisplayedRoom.Configuration.MapId != map)
                yield return Press(maps.Single(m => m.Id == map).Button, "选择对局地图");
            var expansions = (StartMenuRoomPanelView.ContentOption[])Read(room, "expansions");
            var wanted = (Argument("--yc-campaign-expansions=") ?? "").Split(',');
            foreach (string id in new[] { "enterprise", "infected" })
                if (room.DisplayedRoom.Configuration.EnabledExpansionIds.Contains(id) != wanted.Contains(id))
                    yield return Press(expansions.Single(e => e.Id == id).Button, "配置扩展 " + id);
            Require(room.DisplayedRoom.Configuration.RuleModeId == "standard" && room.CanStartCurrentRoom &&
                room.DisplayedRoom.Configuration.MapId == map &&
                new[] { "enterprise", "infected" }.All(id =>
                    room.DisplayedRoom.Configuration.EnabledExpansionIds.Contains(id) == wanted.Contains(id)), "房间配置未生效");
            Write("实际房间配置.json", room.DisplayedRoom);
        }

        private IEnumerator CheckRoomLayout(StartMenuRoomPanelView room, string sizes)
        {
            var settings = FindObjectOfType<GameSettingsMenuView>();
            var gear = (RectTransform)settings.GearButton.transform;
            var originalPosition = (Vector2)Read(room, "menuGearPosition");
            var body = room.GetComponentInChildren<RoomBodyResponsiveLayout>();
            var members = (RectTransform)Read(body, "memberPanel");
            var options = (RectTransform)Read(body, "settingsPanel");
            var mapOptions = (StartMenuRoomPanelView.ContentOption[])Read(room, "maps");
            var mapList = mapOptions[0].Button.GetComponentInParent<ScrollRect>();
            var bodyScroll = body.GetComponentInParent<ScrollRect>();
            var layout = options.GetComponent<RoomSettingsLayout>();
            var mapPanel = (RectTransform)Read(layout, "maps");
            var packList = (ScrollRect)Read(layout, "packList");
            var modeList = (ScrollRect)Read(layout, "modeList");
            var topbar = (RectTransform)Read(room, "topbar");
            Rect Bounds(Component item)
            {
                var rect = (RectTransform)item.transform;
                var a = rect.TransformPoint(rect.rect.min);
                var b = rect.TransformPoint(rect.rect.max);
                return Rect.MinMaxRect(a.x, a.y, b.x, b.y);
            }
            foreach (var resolution in sizes.Split(','))
            {
                var size = resolution.Split('x');
                yield return SetLayoutGalleryResolution(int.Parse(size[0]), int.Parse(size[1]));
                stage = "等待房间 " + resolution;
                yield return Capture(stage);
                var buttons = topbar.GetComponentsInChildren<Button>().Select(b => Bounds(b)).Append(Bounds(gear))
                    .OrderBy(r => r.xMin).ToArray();
                for (var i = 1; i < buttons.Length; i++)
                    Require(buttons[i].xMin >= buttons[i - 1].xMax - 1f, "房间顶栏按钮相互遮挡");
                foreach (var seat in room.GetComponentsInChildren<RoomSeatResponsiveLayout>())
                {
                    var avatar = Bounds((RectTransform)Read(seat, "avatar"));
                    foreach (var button in seat.GetComponentsInChildren<Button>())
                    {
                        var bounds = Bounds(button);
                        Require(bounds.xMin >= avatar.xMax && bounds.center.y >= avatar.yMin && bounds.center.y <= avatar.yMax,
                            "席位按钮未在头像右侧同排显示");
                    }
                }
                var viewport = Bounds(bodyScroll.viewport);
                Require(Mathf.Approximately(members.localScale.x, members.localScale.y) &&
                    Vector3.Distance(members.localScale, options.localScale) < .0001f,
                    "房间席位区与对局设置没有等比同步缩放");
                Require(!bodyScroll.vertical && !bodyScroll.verticalScrollbar.gameObject.activeInHierarchy &&
                    Mathf.Abs(Bounds(bodyScroll.content).height - viewport.height) < 1f, "房间主体仍可滚动或没有贴合视口");
                foreach (var panel in new[] { members, options, mapPanel, (RectTransform)Read(layout, "modes"),
                    (RectTransform)Read(layout, "expansions"), (RectTransform)Read(layout, "summary") })
                {
                    var box = Bounds(panel);
                    Require(box.xMin >= viewport.xMin - 1f && box.xMax <= viewport.xMax + 1f &&
                        box.yMin >= viewport.yMin - 1f && box.yMax <= viewport.yMax + 1f, panel.name + " 超出房间视口");
                }
                Append("房间栏宽.jsonl", new { Resolution = resolution, MemberScale = members.localScale.x,
                    SettingsScale = options.localScale.x, MemberWidth = Bounds(members).width,
                    SettingsWidth = Bounds(options).width, MapWidth = Bounds(mapPanel).width, MapHeight = Bounds(mapPanel).height,
                    MapScroll = mapList.verticalScrollbar.gameObject.activeInHierarchy,
                    PackScroll = packList.verticalScrollbar.gameObject.activeInHierarchy,
                    ModeScroll = modeList.verticalScrollbar.gameObject.activeInHierarchy });
                foreach (var entry in mapOptions.Reverse())
                {
                    var target = entry.Button.gameObject;
                    if (!IsUiTargetVisible(target)) yield return RevealOriginalScrollTarget(() => target, "在地图列表内查看地图");
                    Require(IsUiTargetVisible(target), "地图列表无法到达 " + entry.DisplayName);
                    Require(Bounds(entry.Button).height <= Bounds(mapList.viewport).height + 1f, "地图预览高于整个列表视口");
                }
                yield return Press(settings.GearButton, "顶栏打开设置");
                Require(settings.OverlayObject.activeInHierarchy, "齿轮未打开设置");
                yield return Press(settings.HeaderCloseButton, "关闭设置返回房间");
            }
            yield return Press(room.BackButton, "退出房间返回主菜单");
            Require(Vector2.Distance(gear.anchoredPosition, originalPosition) < .1f, "设置齿轮未回到菜单原位");
            yield return Press(settings.GearButton, "主菜单打开设置");
            Require(settings.OverlayObject.activeInHierarchy, "返回主菜单后齿轮未打开设置");
            yield return Press(settings.HeaderCloseButton, "关闭主菜单设置");
        }

        private IEnumerator CheckFacilitySupplyLayout(string resolution)
        {
            yield return Press(hud.ActionPanelView.BuildButton, "打开建设页检查设施供应位");
            var page = CurrentBuildPage();
            Require(page != null && page.SupplySlots.Count == FacilitySupplyService.SupplySize, "建设页未显示六个设施供应位");
            var slots = page.SupplySlots;
            var rows = slots[0].GetComponentInParent<UiWrappingRowLayout>();
            var scroll = rows.GetComponentInParent<ScrollRect>();
            var cards = slots.Select(s => s.GetComponentInChildren<FacilityEffectCardView>()).ToArray();
            Require(cards.All(c => c != null), "本次首回合夹具需要六个有牌的正式供应位");
            Rect Bounds(RectTransform rect)
            {
                var corners = new Vector3[4];
                rect.GetWorldCorners(corners);
                var a = scroll.viewport.InverseTransformPoint(corners[0]);
                var b = scroll.viewport.InverseTransformPoint(corners[2]);
                return Rect.MinMaxRect(a.x, a.y, b.x, b.y);
            }
            Rect[] previous = null;
            float maxShift = 0f;
            bool overlap = false, outsideSlot = false, modeChanged = false;
            bool horizontal = scroll.horizontal;
            for (int frame = 0; frame < 45; frame++)
            {
                yield return null;
                var faces = cards.Select(c => Bounds(c.Background.rectTransform)).ToArray();
                for (int i = 0; i < faces.Length; i++)
                {
                    var face = faces[i]; var slot = Bounds(slots[i]);
                    outsideSlot |= face.width < 1f || face.xMin < slot.xMin - 1f || face.xMax > slot.xMax + 1f;
                    for (int j = 0; j < i; j++)
                        overlap |= Mathf.Min(face.xMax, faces[j].xMax) - Mathf.Max(face.xMin, faces[j].xMin) > 1f &&
                            Mathf.Min(face.yMax, faces[j].yMax) - Mathf.Max(face.yMin, faces[j].yMin) > 1f;
                    if (previous != null) maxShift = Mathf.Max(maxShift,
                        (previous[i].min - face.min).magnitude, (previous[i].max - face.max).magnitude);
                }
                modeChanged |= scroll.horizontal != horizontal;
                previous = faces;
            }
            SaveCapture("建设设施供应区-" + resolution);
            Append("设施供应位布局.jsonl", new { State.GameId, Resolution = resolution, Frames = 45, rows.Columns,
                Horizontal = horizontal, ContentWidth = scroll.content.rect.width, ViewportWidth = scroll.viewport.rect.width,
                Overlap = overlap, OutsideSlot = outsideSlot, ModeChanged = modeChanged, MaxShift = maxShift,
                CardRects = previous.Select(r => new { r.x, r.y, r.width, r.height }).ToArray() });
            Require(!overlap && !outsideSlot && !modeChanged && maxShift < 1f, "设施供应区的不同槽位重叠、越界或在静止时跳动");
            if (horizontal && scroll.content.rect.width > scroll.viewport.rect.width + 1f)
            {
                foreach (int sign in new[] { 1, -1 })
                {
                    var pointer = Pointer(UiPointerPoint(scroll.viewport.gameObject));
                    pointer.scrollDelta = Vector2.right * sign * (2f + scroll.content.rect.width / scroll.scrollSensitivity);
                    var hits = new List<RaycastResult>();
                    EventSystem.current.RaycastAll(pointer, hits);
                    var target = hits.Count == 0 ? null : ExecuteEvents.GetEventHandler<IScrollHandler>(hits[0].gameObject);
                    Require(target == scroll.gameObject, "指针未命中设施供应区的滚动表面");
                    ExecuteEvents.Execute(target, pointer, ExecuteEvents.scrollHandler);
                    yield return Settle();
                    var card = sign > 0 ? cards[0] : cards[cards.Length - 1];
                    Require(IsUiTargetVisible(card.Button.gameObject), "横向滚动后首尾设施牌无法命中");
                }
            }
            yield return Press((Button)Read(page, "cancel"), "关闭建设页返回主页面");
        }

        private IEnumerator CaptureLayoutGallery()
        {
            var frame = hud.Frame;
            var layout = hud.GetComponentInChildren<GameplayModuleLayout>(true);
            var city = FindObjectOfType<BuildInfoPanelView>();
            Require(layout != null && city != null, "缺少当前场景的主页面或城市面板");
            var tabs = FindObjectOfType<UiMainActionTabs>();
            var buttons = (Button[])Read(tabs, "tabs");
            var actionRegion = ((Button)Read(tabs, "cityStyleRegionButton")).transform.parent;
            var expansion = hud.GetComponentInChildren<GameplayExpansionUi>(true);
            var cooperationScroll = (ScrollRect)Read(expansion, "cooperationScroll");
            var handHost = ((Component)Read(layout, "hand")).transform;
            var discard = (LayoutElement)Read(layout, "discard");
            var covered = (LayoutElement)Read(layout, "covered");
            var strip = hud.GetComponentInChildren<EntrepreneurCardStrip>(true);
            var roundCards = (ScrollRect)Read(strip, "scroll");
            var roundGrid = (GridLayoutGroup)Read(strip, "grid");
            var sizes = Argument("--yc-hud-layout-sizes=").Split(',');
            int startWidth = Screen.width, startHeight = Screen.height;
            var startMode = Screen.fullScreenMode;
            try
            {
                foreach (string resolution in sizes)
                {
                    var dims = resolution.Split('x');
                    int width = int.Parse(dims[0]), height = int.Parse(dims[1]);
                    yield return SetLayoutGalleryResolution(width, height);
                    if (Argument("--yc-facility-supply-layout=") == "true") yield return CheckFacilitySupplyLayout(resolution);
                    stage = "主页面 " + resolution;
                    var rects = new Dictionary<string, object>();
                    Rect Bounds(Component component)
                    {
                        var rect = (RectTransform)component.transform;
                        var corners = new Vector3[4];
                        rect.GetWorldCorners(corners);
                        var canvas = rect.GetComponentInParent<Canvas>().rootCanvas;
                        var camera = canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
                        Vector2 lower = RectTransformUtility.WorldToScreenPoint(camera, corners[0]);
                        Vector2 upper = lower;
                        for (int i = 1; i < corners.Length; i++)
                        {
                            var corner = RectTransformUtility.WorldToScreenPoint(camera, corners[i]);
                            lower = Vector2.Min(lower, corner);
                            upper = Vector2.Max(upper, corner);
                        }
                        return Rect.MinMaxRect(lower.x, lower.y, upper.x, upper.y);
                    }
                    void Record(string key, Component component)
                    {
                        var box = Bounds(component);
                        rects[key] = new { active = component.gameObject.activeInHierarchy,
                            box.x, box.y, box.width, box.height, parent = component.transform.parent.name };
                    }
                    foreach (var name in new[] { "players", "actions", "mapColumn", "hand", "entrepreneurs", "deck", "discard", "covered", "cooperation" })
                        Record(name, (Component)Read(layout, name));
                    Record("map", (Component)Read(frame, "mapRegion"));
                    Record("supply", (Component)Read(hud.MainModules, "localSupplyMarker"));
                    var supplyParts = (RectTransform[])Read(frame, "mapAndSupplyParts");
                    var supplyHeader = supplyParts.Last();
                    Record("supplyHeader", supplyHeader);
                    var supplyBox = Bounds(supplyHeader);
                    var bottomBox = Bounds(frame.BottomBar);
                    var resourceAmounts = ((Text[])Read(hud.MainModules, "localResourceValues"))
                        .Concat(new[] { (Text)Read(hud.MainModules, "localVoucherValue") }).ToArray();
                    foreach (var amount in resourceAmounts)
                    {
                        var icon = (RectTransform)amount.transform.parent.GetChild(0);
                        Require(amount.gameObject.activeInHierarchy && icon.gameObject.activeInHierarchy &&
                            amount.rectTransform.rect.width + 1f >= amount.preferredWidth &&
                            icon.rect.width >= amount.fontSize && supplyBox.Contains(Bounds(amount).center),
                            "玩家供应堆的资源图标或数量显示不完整：" + amount.transform.parent.name);
                    }
                    if (!GameplayModuleLayout.UsesReferenceAspect)
                        Require(supplyParts[0].parent != supplyHeader.parent &&
                            Mathf.Abs(supplyBox.xMin - bottomBox.xMin) < 1.5f && Mathf.Abs(supplyBox.xMax - bottomBox.xMax) < 1.5f,
                            "独立供应堆的左右边缘没有与底栏对齐");
                    Record("city", city.CityBoardImage);
                    Record("cityRegion", (Component)Read(layout, "city"));
                    Record("seat", ((RectTransform[])Read(hud.MainModules, "opponentSeats")).First(e => e.gameObject.activeInHierarchy));
                    Record("roundViewport", roundCards.viewport);
                    Record("roundHeader", (Component)Read(strip, "header"));
                    Record("roundCard", roundCards.content.GetChild(0));
                    Record("tileRow", (Component)Read(layout, "tileRow"));
                    Record("actionColumnContent", (Component)Read(layout, "actionContent"));
                    Record("tabs", buttons[0].transform.parent);
                    Record("actionRegion", actionRegion);
                    Record("action", ((GameObject[])Read(tabs, "sections"))[tabs.SelectedIndex].transform);
                    Record("cooperationViewport", cooperationScroll.viewport);
                    Record("content", layout); Record("top", frame.TopBar); Record("bottom", frame.BottomBar);
                    var moduleGaps = new List<object>();
                    var spacers = new HashSet<Transform>(((LayoutElement[])Read(layout, "referenceGaps")).Select(g => g.transform));
                    var groups = new[] { "players", "mapColumn", "cardsRow", "actionContent", "deck", "stack", "upperBand", "controlsBand", "tileRow" }
                        .Select(key => ((Component)Read(layout, key)).transform).Prepend(layout.transform);
                    foreach (var group in groups.Where(g => g.gameObject.activeInHierarchy))
                    {
                        bool horizontal = group.GetComponent<HorizontalLayoutGroup>() != null;
                        var modules = group.Cast<Transform>().Where(t => t.gameObject.activeInHierarchy && !spacers.Contains(t) &&
                            !(t.TryGetComponent<LayoutElement>(out var element) && element.ignoreLayout)).ToArray();
                        for (int i = 1; i < modules.Length; i++)
                        {
                            var a = Bounds(modules[i - 1]); var b = Bounds(modules[i]);
                            moduleGaps.Add(new { Group = group.name, First = modules[i - 1].name, Second = modules[i].name,
                                Pixels = horizontal ? b.xMin - a.xMax : a.yMin - b.yMax });
                        }
                    }
                    var cameraBox = Camera.main.pixelRect;
                    var inputs = city.CityBoardSlots.Select(slot =>
                    {
                        var pointer = Pointer(Bounds(slot.Root).center);
                        var hits = new List<RaycastResult>();
                        EventSystem.current.RaycastAll(pointer, hits);
                        pointer.pointerCurrentRaycast = hits.FirstOrDefault();
                        return FacilityCardDragUtility.ResolveCityBoardSlotIndex(pointer, city.CityBoardImage.rectTransform);
                    }).ToArray();
                    var handButtons = handHost.GetComponentsInChildren<GameplayCardSlotView>()
                        .Select(slot => (Button)Read(slot, "button")).Where(button => button.IsInteractable()).ToArray();
                    var reachableCard = handButtons.LastOrDefault(button => IsUiTargetVisible(button.gameObject));
                    var reachableTabs = buttons.Select(button => IsUiTargetVisible(button.gameObject)).ToArray();
                    var bar = Bounds(buttons[0].transform.parent);
                    var viewport = Bounds(cooperationScroll.viewport);
                    var companyRows = cooperationScroll.content.Cast<RectTransform>()
                        .Where(row => row.gameObject.activeInHierarchy).Select(row => Bounds(row)).ToArray();
                    var roundBoxes = roundCards.content.Cast<RectTransform>().Where(card => card.gameObject.activeInHierarchy)
                        .Select(card => Bounds(card)).ToArray();
                    bool verticalCards = roundGrid.constraint == GridLayoutGroup.Constraint.FixedColumnCount;
                    var cardGaps = roundBoxes.Zip(roundBoxes.Skip(1), (a, b) =>
                        verticalCards ? a.yMin - b.yMax : b.xMin - a.xMax).ToArray();
                    var actionView = hud.ActionPanelView;
                    var mainButtons = actionView.BuildButton.transform.parent.GetComponentsInChildren<Button>();
                    var actionBoxes = mainButtons.Select(b => Bounds(b)).ToArray();
                    var buttonGaps = actionBoxes.Skip(1).Zip(actionBoxes, (next, previous) =>
                        Mathf.Abs(next.center.y - previous.center.y) < 1f ? next.xMin - previous.xMax : previous.yMin - next.yMax).ToArray();
                    var buildLabel = (Text)Read(actionView, "buildButtonLabel");
                    string supplyLabel = (string)Read(actionView, "viewFacilitySupplyLabel");
                    float supplyTextWidth = buildLabel.cachedTextGeneratorForLayout.GetPreferredWidth(supplyLabel,
                        buildLabel.GetGenerationSettings(Vector2.zero)) / buildLabel.pixelsPerUnit;
                    var handPile = handHost.GetComponentInChildren<CardPileView>();
                    var handSlot = handPile.Content.GetChild(0) as RectTransform;
                    var handCorners = new Vector3[4]; handSlot.GetWorldCorners(handCorners);
                    var measuredCanvas = handSlot.GetComponentInParent<Canvas>().rootCanvas;
                    Camera screenCamera = measuredCanvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : measuredCanvas.worldCamera;
                    float handCardWidth = Vector2.Distance(RectTransformUtility.WorldToScreenPoint(screenCamera, handCorners[1]),
                        RectTransformUtility.WorldToScreenPoint(screenCamera, handCorners[2]));
                    SaveCapture("主页面-" + resolution);
                    Write(captureNumber.ToString("00") + "-尺寸-" + resolution + ".json", new { State.GameId,
                        State.ContentPackHash, Configuration = State.RuleConfiguration, Players = State.Players.Count,
                        Width = Screen.width, Height = Screen.height, CameraCenterX = cameraBox.center.x,
                        CameraWidth = cameraBox.width, CameraHeight = cameraBox.height, Rects = rects, CitySlotHits = inputs,
                        ModuleGaps = moduleGaps,
                        CanvasScale = measuredCanvas.scaleFactor, ButtonGaps = buttonGaps, HandCardWidth = handCardWidth,
                        BuildCaption = buildLabel.text, SupplyCaption = supplyLabel, SupplyTextWidth = supplyTextWidth,
                        BuildLabelWidth = buildLabel.rectTransform.rect.width,
                        VisibleHandCount = handButtons.Length, ReachableHandCard = reachableCard != null, TabHits = reachableTabs,
                        CompanyCount = companyRows.Length, CooperationScrollable = cooperationScroll.vertical,
                        RoundCardCount = roundBoxes.Length, RoundCardGaps = cardGaps, RoundCardsVertical = verticalCards,
                        RoundCardsScrollable = roundCards.vertical || roundCards.horizontal,
                        HandOverlapsActionTabs = handButtons.Any(button => Bounds(button).Overlaps(bar)),
                        DeckOverlapsActionTabs = new[] { discard, covered }.SelectMany(pile => pile.GetComponentsInChildren<GameplayCardSlotView>())
                            .Any(card => Bounds(card.Root).Overlaps(bar)),
                        AllCompanyRowsVisible = companyRows.All(row => row.yMin >= viewport.yMin - 1f && row.yMax <= viewport.yMax + 1f) });
                    var previousTab = tabs.SelectedIndex;
                    if (Argument("--yc-hud-info-fold=") == "true")
                    {
                        var openBoards = (Button)Read(expansion, "cooperationOpenButton");
                        if (openBoards.isActiveAndEnabled && IsUiTargetVisible(openBoards.gameObject))
                        {
                            bool folded = frame.MainRegionsFolded;
                            yield return Press(openBoards, "平时主动查看企业合作");
                            var boards = (EnterpriseSelectionDialogView)Read(expansion, "publicBoards");
                            Require(boards.IsShowing && boards.Draft.Projection.ReadOnly && !frame.FoldButton.IsInteractable(),
                                "平时查看企业合作不应获得主页面收起按钮");
                            SaveCapture("平时查看企业合作");
                            yield return Press((Button)Read(boards, "closeButton"), "关闭只读企业合作");
                            Require(!boards.IsShowing && frame.MainRegionsFolded == folded, "企业资料关闭改变了主页面状态");
                        }
                    }
                    if (Argument("--yc-hud-map-fold=") == "true")
                        yield return CheckMapFolding(resolution, layout, Bounds);
                    yield return Press(buttons[2], "打开城市样式检查条目");
                    var styles = ((GameObject[])Read(tabs, "sections"))[2];
                    var styleRows = styles.GetComponentsInChildren<CityStyleStatusRowView>()
                        .Select(row =>
                        {
                            var label = (Text)Read(row, "nameText");
                            var box = Bounds(row);
                            var viewportBox = Bounds(row.transform.parent.parent);
                            bool InsideRow(Component item)
                            {
                                var rect = Bounds(item);
                                return rect.xMin >= box.xMin - 1f && rect.xMax <= box.xMax + 1f &&
                                    rect.yMin >= box.yMin - 1f && rect.yMax <= box.yMax + 1f;
                            }
                            var texts = row.GetComponentsInChildren<Text>();
                            var cropped = texts.Where(t => !string.IsNullOrEmpty(t.text) &&
                                (!InsideRow(t) || t.preferredWidth > t.rectTransform.rect.width + 1f ||
                                t.preferredHeight > t.rectTransform.rect.height + 1f)).Select(t => t.text).ToArray();
                            var markerBlocks = ((IEnumerable)Read(row, "slots")).Cast<object>()
                                .SelectMany(slot => (Image[])Read(slot, "blocks")).ToArray();
                            return new { row.Id, label.text, LabelWidth = label.rectTransform.rect.width, TextWidth = label.preferredWidth,
                                LabelHeight = label.rectTransform.rect.height, TextHeight = label.preferredHeight,
                                CroppedLabels = cropped, MarkerCount = markerBlocks.Length, MarkersInside = markerBlocks.All(InsideRow),
                                HorizontallyInside = box.xMin >= viewportBox.xMin - 1 && box.xMax <= viewportBox.xMax + 1,
                                FullyVisible = box.yMin >= viewportBox.yMin - 1 && box.yMax <= viewportBox.yMax + 1 };
                        }).ToArray();
                    Append("城市样式显示.jsonl", new { Resolution = resolution, Rows = styleRows });
                    if (resolution == "468x1040") SaveCapture("城市样式-" + resolution);
                    yield return Press(buttons[previousTab], "检查城市样式后返回");
                    if (resolution == "900x1080" || resolution == "594x1056")
                        yield return CheckOpponentDetailLayout(resolution, Bounds);
                    if (resolution == "1890x810" || resolution == "1440x1080" || resolution == "594x1056")
                    {
                        var original = tabs.SelectedIndex;
                        int next = (original + 1) % buttons.Length;
                        yield return Press(buttons[next], "移位后切换行动页签");
                        Require(tabs.SelectedIndex == next, "实际页签没有切换");
                        yield return Press(buttons[original], "恢复原行动页签");
                        Require(tabs.SelectedIndex == original, "未恢复原行动页签");
                    }
                }
                layoutGalleryCaptured = true;
            }
            finally
            {
                if (Screen.width != startWidth || Screen.height != startHeight)
                    Screen.SetResolution(startWidth, startHeight, startMode);
            }
        }

        private IEnumerator SetLayoutGalleryResolution(int width, int height)
        {
            if (Screen.width != width || Screen.height != height)
                Screen.SetResolution(width, height, FullScreenMode.Windowed);
            var start = Time.realtimeSinceStartup;
            while ((Screen.width != width || Screen.height != height) && Time.realtimeSinceStartup - start < 12f)
                yield return null;
            Require(Screen.width == width && Screen.height == height, "实际窗口未达到 " + width + "×" + height +
                "，实测 " + Screen.width + "×" + Screen.height);
            yield return Settle();
            yield return Settle();
        }

        private IEnumerator CheckMapFolding(string resolution, GameplayModuleLayout layout, Func<Component, Rect> bounds)
        {
            var frame = hud.Frame;
            var display = MapDisplayController.Active;
            var map = (RectTransform)Read(frame, "mapRegion");
            var supply = (RectTransform[])Read(frame, "mapAndSupplyParts");
            var panels = new[] { "players", "city", "actions", "hand", "entrepreneurs", "cooperation" }
                .Select(name => (Component)Read(layout, name)).ToArray();
            var visibility = panels.Select(panel => panel.gameObject.activeInHierarchy).ToArray();
            var before = bounds(map);
            float originalZoom = (float)Read(display, "targetZoom"), step = (float)Read(display, "wheelZoomStep");
            void Scroll(float ticks) => display.ScrollAt(Camera.main.pixelRect.center, ticks);
            bool pinch = Screen.height > Screen.width;
            void ContinueAtLimit(bool zoomIn)
            {
                if (!pinch) { Scroll(zoomIn ? 1 : -1); return; }
                var mapPixels = Camera.main.pixelRect;
                var center = mapPixels.center;
                var offset = Vector2.right * mapPixels.width * .1f;
                display.AnchorPinch(center - offset, center + offset);
                offset *= zoomIn ? 1.2f : .8f;
                display.ApplyPinch(center - offset, center + offset);
            }
            IEnumerator AtLimit(bool upper)
            {
                Scroll(upper ? 32 : -32);
                float expected = (float)Read(display, upper ? "maxZoom" : "minimumNavigationZoom");
                float start = Time.realtimeSinceStartup;
                while (Mathf.Abs((float)Read(display, "currentZoom") - expected) > .0001f &&
                       Time.realtimeSinceStartup - start < 4f) yield return null;
                Require(Mathf.Abs((float)Read(display, "currentZoom") - expected) <= .0001f, "未到达地图缩放极限");
            }
            yield return AtLimit(true);
            Require(!frame.MainRegionsFolded, "首次到达最大缩放就收起了模块");
            ContinueAtLimit(true);
            yield return Settle();
            var enlarged = bounds(map);
            Require(frame.MainRegionsFolded && map.gameObject.activeInHierarchy && supply.Last().gameObject.activeInHierarchy &&
                    panels.All(panel => !panel.gameObject.activeInHierarchy) && enlarged.width * enlarged.height > before.width * before.height + 1f,
                    "继续放大后地图和玩家供应堆未独占中间区域");
            SaveCapture("地图收起其他区域-" + resolution);
            bool mainButton = Read(frame, "CurrentFoldTarget").ToString() == "Main";
            yield return Press(frame.SettingsButton, "地图收起时打开设置");
            Require(frame.FoldButton.IsInteractable() == !mainButton && frame.MainRegionsFolded,
                "设置页只能保留原结算页的展开操作");
            var settings = FindObjectOfType<GameSettingsMenuController>();
            yield return Press(((GameSettingsMenuView)Read(settings, "view")).HeaderCloseButton, "关闭设置返回地图");
            if (mainButton)
            {
                yield return Press(frame.FoldButton, "用顶栏恢复主页面");
                Require(!frame.MainRegionsFolded, "顶栏未恢复主页面");
                yield return Press(frame.FoldButton, "用顶栏收起主页面");
                Require(frame.MainRegionsFolded, "顶栏未收起主页面");
            }
            yield return AtLimit(false);
            Require(frame.MainRegionsFolded, "首次到达最小缩放就恢复了模块");
            ContinueAtLimit(false);
            yield return Settle();
            var restored = bounds(map);
            Require(!frame.MainRegionsFolded && visibility.SequenceEqual(panels.Select(panel => panel.gameObject.activeInHierarchy)) &&
                    (before.size - restored.size).magnitude < 1f && (before.position - restored.position).magnitude < 1f,
                    "继续缩小后未恢复当前模式的模块和布局");
            Scroll((originalZoom - (float)Read(display, "targetZoom")) / step);
            yield return Settle();
            Append("地图收起展开.jsonl", new { State.GameId, Resolution = resolution,
                Before = new { before.width, before.height }, Folded = new { enlarged.width, enlarged.height },
                Restored = new { restored.width, restored.height }, LimitInput = pinch ? "双指" : "滚轮",
                MainButton = mainButton, SettingsBlocked = mainButton });
        }

        private IEnumerator CheckOpponentDetailLayout(string resolution, Func<Component, Rect> bounds)
        {
            var modules = hud.MainModules;
            var toggles = (Button[])Read(modules, "opponentDetailToggles");
            var panels = (GameObject[])Read(modules, "opponentDetailPanels");
            var counts = (int[])Read(modules, "detailCounts");
            int slot = -1;
            for (int i = 0; i < toggles.Length; i++)
                if (toggles[i].isActiveAndEnabled && toggles[i].IsInteractable() && (slot < 0 || counts[i] > counts[slot]) &&
                    IsUiTargetVisible(toggles[i].gameObject)) slot = i;
            if (slot < 0)
            {
                Append("对手详情布局.jsonl", new { State.GameId, Resolution = resolution, Available = false });
                yield break;
            }
            yield return Press(toggles[slot], "展开对手详情");
            var scroll = panels[slot].GetComponent<ScrollRect>();
            Require(scroll.isActiveAndEnabled, "对手详情未展开");
            float height = scroll.content.rect.height, visible = scroll.viewport.rect.height;
            if (height > visible + 1f)
            {
                var pointer = Pointer(UiPointerPoint(scroll.viewport.gameObject));
                var hits = new List<RaycastResult>();
                EventSystem.current.RaycastAll(pointer, hits);
                var target = hits.Select(hit => ExecuteEvents.GetEventHandler<IScrollHandler>(hit.gameObject))
                    .FirstOrDefault(handler => handler != null);
                Require(target == scroll.gameObject, "对手详情滚动表面不可达");
                pointer.scrollDelta = Vector2.down * (height / scroll.scrollSensitivity + 1f);
                ExecuteEvents.Execute(target, pointer, ExecuteEvents.scrollHandler);
                yield return Settle();
                Require(scroll.verticalNormalizedPosition <= .01f, "未能滚到对手详情末尾");
            }
            SaveCapture("对手详情展开-" + resolution);
            Append("对手详情布局.jsonl", new { State.GameId, Resolution = resolution, Available = true, Entries = counts[slot],
                ContentHeight = height, ViewportHeight = visible, ScrollPosition = scroll.verticalNormalizedPosition });
            var compareSizes = Argument("--yc-hud-open-detail-sizes=");
            if (resolution == "900x1080" && !string.IsNullOrEmpty(compareSizes))
            {
                var seat = ((RectTransform[])Read(modules, "opponentSeats"))[slot];
                var canvas = seat.GetComponentInParent<Canvas>().rootCanvas;
                var rows = scroll.content.GetComponentsInChildren<UiEffectRowView>();
                foreach (var size in new[] { resolution }.Concat(compareSizes.Split(',')).Concat(new[] { resolution }))
                {
                    var dims = size.Split('x');
                    yield return SetLayoutGalleryResolution(int.Parse(dims[0]), int.Parse(dims[1]));
                    Require(scroll.isActiveAndEnabled && rows.Length == counts[slot] &&
                        rows.All(row => row.isActiveAndEnabled && row.transform.parent == scroll.content),
                        "改变窗口后，原先展开的详情或条目消失");
                    SaveCapture("已展开详情-" + size);
                    Append("展开详情宽度.jsonl", new { State.GameId, Resolution = size, CanvasScale = canvas.scaleFactor,
                        SeatWidth = bounds(seat).width, PanelWidth = bounds(scroll).width,
                        ViewportWidth = bounds(scroll.viewport).width, ContentWidth = bounds(scroll.content).width,
                        Rows = rows.Select(row => new { row.ItemId, Width = bounds(row).width,
                            TitleWidth = bounds((Text)Read(row, "title")).width,
                            DescriptionWidth = bounds((Text)Read(row, "description")).width }).ToArray() });
                }
            }
            yield return Press(toggles[slot], "收起对手详情");
            Require(!panels[slot].activeSelf, "对手详情未收起");
        }

        private bool UiRegressionMode => Argument("--yc-ui-regression=") == "true";
        private bool uiRegressionPointerPaused;
        private IEnumerator UiRegressionCheckpoint()
        {
            if (!UiRegressionMode || uiRegressionPointerPaused || State.Phase != GamePhase.ActionRound1 || Request != null) yield break;
            uiRegressionPointerPaused = true;
            stage = "限定UI回归等待真实鼠标检查";
            yield return Capture("限定回归正常入口与五槽");
            Write("等待真实鼠标检查.json", new {State.GameId, State.ContentPackHash, Revision = State.EffectRuntime.StateRevision, LocalPlayer,
                UI = CurrentPaymentView()?.Entrepreneurs, Commands = commands.Count,
                Instruction = "驱动暂停，无输入；外部鼠标检查后由本轮控制文件继续"});
            var start = Time.realtimeSinceStartup;
            while (!File.Exists(Path.Combine(output, "继续正常流程.txt")) && Time.realtimeSinceStartup - start < 600f) yield return null;
            Require(File.Exists(Path.Combine(output, "继续正常流程.txt")), "真实鼠标检查等待超时；未自动跳过");
            Require(CurrentPaymentView() != null, "真实鼠标检查后正式显示身份不匹配");
        }
        private bool UiRegressionShouldStop => UiRegressionMode && uiRegressionPointerPaused && State.Round >= 2;
        private IEnumerator UiRegressionStop()
        {
            stage = "限定UI回归首回合正常流程结束";
            yield return Capture("限定回归首回合结束边界");
            Write("限定正常回归停止.json", new {State.GameId, State.ContentPackHash, State.Round, State.Phase, LocalPlayer,
                Revision = State.EffectRuntime.StateRevision, Commands = commands, WholeGameCompleted = false,
                RemainingRounds = "后续交019；本轮不冒称完整局"});
        }
    }
}
#endif
