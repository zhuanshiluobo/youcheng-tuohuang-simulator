using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    /// <summary>按模块的自然尺寸分割主页面中间区域；地图两翼等宽，牌区接收剩余空间。</summary>
    [DisallowMultipleComponent, RequireComponent(typeof(HorizontalLayoutGroup))]
    public sealed class GameplayModuleLayout : MonoBehaviour
    {
        [SerializeField] private LayoutElement players, actions, entrepreneurs, hand, deck, discard, covered;
        [SerializeField] private RectTransform mapColumn, cardsRow, cooperation, actionContent;
        [SerializeField] private UiAspectContentLayout city;
        [SerializeField] private RectTransform stack, upperBand, controlsBand, tileRow;
        [SerializeField] private RectTransform supplyCardsGap;
        [SerializeField] private LayoutElement cityGap;
        [SerializeField] private LayoutElement[] referenceGaps;
        [SerializeField, Min(.1f)] private float wideAspect = 2.48f, portraitAspect = 1.30f;
        [SerializeField, Min(1f)] private float handRailWidth = 158f;
        [SerializeField, Range(.5f, 1f)] private float minimumSeatWidthFraction = .9f;
        [SerializeField, Min(1f)] private float minimumCityColumnWidth = 200f;
        [SerializeField, Min(0f)] private float minimumSidePileHeight = 220f;

        private LayoutElement cityElement, upperElement, lowerElement, tileElement;
        private LayoutElement cardRowElement;
        private EntrepreneurCardStrip roundCards;
        private UiDistributedGridLayoutGroup mainButtons;
        private float cardRowHeight;
        private VerticalLayoutGroup actionStack;
        private VerticalLayoutGroup mapStack;
        private VerticalLayoutGroup mainStack;
        private HorizontalLayoutGroup columns, deckRowLayout, cardsRowLayout;
        private HorizontalLayoutGroup upperRow, lowerRow, sharedRow;
        private VerticalLayoutGroup stackedRows;
        private GameplayHudFrame frame;
        private float columnSpacing, deckSpacing, cardSpacing;
        private float[] gapHeights;
        private float lastActionScale;
        private float minimumActionWidth, seatMinHeight, seatPreferredHeight, seatFlexHeight;
        private UiOpponentDetailInput opponentDetails;
        private readonly List<LayoutElement> seatItems = new List<LayoutElement>();
        private float designWidth, minimumPlayers, preferredPlayers, preferredActions, minimumMap;
        private float upperPreferred, lowerPreferred, lowerMinimum, handHeight, handFlex, deckHeight;
        private Width cityWidth, entrepreneurWidth, handWidth, deckWidth, discardWidth, coveredWidth;
        private Vector2 lastSize;
        private float lastSeats, lastMinimum, lastMapMinimum;
        private bool lastEnterprise, lastEntrepreneur, lastReferenceAspect;

        internal static bool UsesReferenceAspect => Screen.width > 0 && (long)Screen.width * 9 == (long)Screen.height * 16;

        private readonly struct Width
        {
            private readonly float min, pref, flex;
            public Width(LayoutElement item) { min = item.minWidth; pref = item.preferredWidth; flex = item.flexibleWidth; }
            public void Restore(LayoutElement item) { item.minWidth = min; item.preferredWidth = pref; item.flexibleWidth = flex; }
        }

        private void Awake()
        {
            cityElement = city.GetComponent<LayoutElement>();
            upperElement = upperBand.GetComponent<LayoutElement>();
            lowerElement = controlsBand.GetComponent<LayoutElement>();
            tileElement = tileRow.GetComponent<LayoutElement>();
            actionStack = actionContent.GetComponent<VerticalLayoutGroup>();
            mapStack = mapColumn.GetComponent<VerticalLayoutGroup>();
            mainStack = transform.parent.GetComponent<VerticalLayoutGroup>();
            mainButtons = actionContent.GetComponentInChildren<UiDistributedGridLayoutGroup>(true);
            columns = GetComponent<HorizontalLayoutGroup>();
            deckRowLayout = deck.GetComponent<HorizontalLayoutGroup>();
            cardsRowLayout = cardsRow.GetComponent<HorizontalLayoutGroup>();
            cardRowElement = cardsRow.GetComponent<LayoutElement>();
            cardRowHeight = cardRowElement.preferredHeight;
            roundCards = entrepreneurs.GetComponentInChildren<EntrepreneurCardStrip>(true);
            upperRow = upperBand.GetComponent<HorizontalLayoutGroup>();
            lowerRow = controlsBand.GetComponent<HorizontalLayoutGroup>();
            sharedRow = tileRow.GetComponent<HorizontalLayoutGroup>();
            stackedRows = stack.GetComponent<VerticalLayoutGroup>();
            frame = GetComponentInParent<GameplayHudFrame>();
            gapHeights = new float[referenceGaps.Length];
            for (int i = 0; i < referenceGaps.Length; i++) gapHeights[i] = referenceGaps[i].preferredHeight;
            columnSpacing = columns.spacing;
            deckSpacing = deckRowLayout.spacing;
            cardSpacing = cardsRowLayout.spacing;
            designWidth = actions.GetComponentInChildren<UiFitColumnContent>(true).DesignWidth;
            opponentDetails = players.GetComponent<UiOpponentDetailInput>();
            foreach (Transform child in players.transform)
                if (child != city.transform && child != tileRow && child.TryGetComponent(out LayoutElement item))
                    seatItems.Add(item);
            preferredPlayers = players.preferredWidth;
            seatMinHeight = players.minHeight;
            seatPreferredHeight = players.preferredHeight;
            seatFlexHeight = players.flexibleHeight;
            minimumPlayers = Mathf.Max(players.minWidth, preferredPlayers * minimumSeatWidthFraction);
            preferredActions = actions.preferredWidth;
            minimumMap = mapColumn.GetComponent<LayoutElement>().minWidth;
            upperPreferred = upperElement.preferredHeight;
            lowerPreferred = lowerElement.preferredHeight;
            lowerMinimum = lowerElement.minHeight;
            handHeight = hand.minHeight;
            handFlex = hand.flexibleHeight;
            deckHeight = deck.minHeight;
            cityWidth = new Width(cityElement);
            entrepreneurWidth = new Width(entrepreneurs);
            handWidth = new Width(hand);
            deckWidth = new Width(deck);
            discardWidth = new Width(discard);
            coveredWidth = new Width(covered);
        }

        private void OnEnable() => lastSize = Vector2.negativeInfinity;

        private void LateUpdate()
        {
            var root = (RectTransform)transform;
            var size = root.rect.size;
            if (size.x <= 0 || size.y <= 0) return;
            bool enterprise = cooperation.gameObject.activeSelf;
            bool entrepreneur = entrepreneurs.gameObject.activeSelf;
            bool referenceAspect = UsesReferenceAspect;
            float actionScale = Mathf.Max(.01f, actionContent.localScale.x);
            float actionWidthFloor = mainButtons.MinimumScaleInCanvas * designWidth;
            // 在同一画布坐标系取底栏外框，两侧保留与底栏相同的安全区和缩放。
            int leftInset = columns.padding.left, rightInset = columns.padding.right;
            if (frame != null)
            {
                var bar = frame.BottomBar;
                var outer = (RectTransform)mainStack.transform;
                leftInset = Mathf.RoundToInt(outer.InverseTransformPoint(bar.TransformPoint(bar.rect.xMin, 0f, 0f)).x - outer.rect.xMin);
                rightInset = Mathf.RoundToInt(outer.rect.xMax - outer.InverseTransformPoint(bar.TransformPoint(bar.rect.xMax, 0f, 0f)).x);
            }
            float seats = 0f;
            foreach (var item in seatItems)
                if (item.gameObject.activeSelf && !item.ignoreLayout) seats += Mathf.Max(item.minHeight, item.preferredHeight);
            // 原生纵向布局会在换父节点、企业行数变化后更新其最小高度。
            float minimum = Mathf.Max(1f, actionStack.minHeight);
            float mapMinimum = mapStack.minHeight;
            if (size == lastSize && seats == lastSeats && minimum == lastMinimum && mapMinimum == lastMapMinimum &&
                mainStack.padding.left == leftInset && mainStack.padding.right == rightInset && Mathf.Abs(actionScale - lastActionScale) < .0001f &&
                Mathf.Abs(actionWidthFloor - minimumActionWidth) < .01f &&
                enterprise == lastEnterprise && entrepreneur == lastEntrepreneur && referenceAspect == lastReferenceAspect) return;
            lastSize = size; lastSeats = seats; lastMinimum = minimum; lastMapMinimum = mapMinimum;
            lastEnterprise = enterprise; lastEntrepreneur = entrepreneur; lastReferenceAspect = referenceAspect;
            lastActionScale = actionScale;
            minimumActionWidth = actionWidthFloor;
            players.minHeight = seatMinHeight;
            players.preferredHeight = seatPreferredHeight;
            players.flexibleHeight = seatFlexHeight;

            float gap = columnSpacing;
            mainButtons.SetScaleInCanvas(actionScale);
            columns.spacing = upperRow.spacing = lowerRow.spacing = stackedRows.spacing = gap;
            cardsRowLayout.spacing = cardSpacing;
            deckRowLayout.spacing = deckSpacing / actionScale;
            mainStack.padding.left = leftInset;
            mainStack.padding.right = rightInset;
            frame.ArrangeMapAndSupply(false);

            float width = size.x - columns.padding.horizontal, height = size.y - columns.padding.vertical;
            float aspect = width / height;
            float actionAspect = designWidth / minimum;
            bool portrait = !referenceAspect && aspect <= portraitAspect;
            bool wide = !referenceAspect && aspect >= wideAspect && !(entrepreneur && roundCards.ForceHorizontal);
            bool wideCore = wide && !enterprise;
            cardRowElement.minHeight = cardRowElement.preferredHeight = entrepreneur
                ? Mathf.Max(cardRowHeight, roundCards.MinimumHorizontalHeight) : cardRowHeight;
            tileElement.minHeight = wideCore ? Mathf.Max(handHeight, deckHeight, minimumSidePileHeight) : cityElement.minHeight;
            if (!wideCore && tileRow.parent == actionContent) Last(tileRow, players.transform);
            Place(supplyCardsGap, mapColumn, referenceAspect ? 4 : 1);
            sharedRow.spacing = wideCore ? deckRowLayout.spacing : gap;
            bool seatBand = portrait && width < minimumPlayers + minimumActionWidth + gap;
            bool separateCity = wide || seatBand || portrait && width >= minimumPlayers + preferredActions + minimumCityColumnWidth + 2f * gap;
            cityGap.ignoreLayout = separateCity;
            stack.gameObject.SetActive(portrait);
            controlsBand.gameObject.SetActive(portrait);
            opponentDetails.SetDedicatedColumn(separateCity);
            city.SetStandaloneColumn(separateCity);
            if (portrait) ArrangePortrait(width, height, seats, actionAspect, enterprise, entrepreneur, separateCity, seatBand);
            else if (wide) ArrangeWide(root, width, height, actionAspect, enterprise, entrepreneur);
            else ArrangeColumns(root, width, height, seats, actionAspect, enterprise, entrepreneur, referenceAspect);
            bool handBelowDeck = hand.transform.parent == actionContent && deck.transform.parent == actionContent && deck.gameObject.activeSelf;
            if (handBelowDeck)
            {
                Place(hand.transform, actionContent, 4);
                Place(supplyCardsGap, actionContent, 5);
            }
            supplyCardsGap.gameObject.SetActive(handBelowDeck || cardsRow.gameObject.activeSelf);
            for (int i = 0; i < referenceGaps.Length; i++)
            {
                var item = referenceGaps[i];
                float scale = item.transform.parent == actionContent ? actionScale : 1f;
                item.minHeight = item.preferredHeight = gapHeights[i] / scale;
            }
            LayoutRebuilder.MarkLayoutForRebuild((RectTransform)mainStack.transform);
        }

        private void ArrangeWide(RectTransform root, float width, float height, float actionAspect, bool enterprise, bool entrepreneur)
        {
            SetDeck(true);
            SetHandInAction(false);
            cardsRow.gameObject.SetActive(false);
            tileRow.gameObject.SetActive(!enterprise);
            float citySize = city.WidthForHeight(height);
            float actionSize = Mathf.Min(preferredActions, height * actionAspect);
            float entrepreneurRailWidth = entrepreneur ? roundCards.WidthForHeight(height, true) : 0f;
            float gap = columns.spacing;
            float railGaps = entrepreneur ? 2f * gap : gap;
            float rails = handRailWidth + (entrepreneur ? entrepreneurRailWidth : 0f) + railGaps;
            float lower = Mathf.Max(citySize + gap + minimumPlayers, actionSize + rails);
            float wingLimit = (width - minimumMap) * .5f - gap;
            float idealWing = (width - height) * .5f - gap;
            float wing = Mathf.Min(wingLimit, Mathf.Clamp(idealWing, lower, Mathf.Max(lower, citySize + gap + preferredPlayers)));
            if (!enterprise)
            {
                // 三个牌区横铺在同一行，只占一份卡面高度，行动区才能随整列等比放大。
                wing = Mathf.Min(height * actionAspect, wingLimit,
                    Mathf.Clamp(idealWing, citySize + gap + minimumPlayers, citySize + gap + preferredPlayers));
                actionSize = wing;
                citySize = Mathf.Min(citySize, Mathf.Max(0f, wing - gap - minimumPlayers));
                Place(tileRow, actionContent, 2);
                Last(deck.transform, tileRow);
                Last(hand.transform, tileRow);
                SetWidth(deck, (designWidth - sharedRow.spacing) * .5f);
                SetWidth(hand, (designWidth - sharedRow.spacing) * .5f);
                hand.flexibleHeight = 1f;
            }
            SetWidth(cityElement, citySize);
            SetWidth(players, wing - citySize - gap);
            SetWidth(actions, actionSize);
            Last(city.transform, root);
            Last(players.transform, root);
            Last(mapColumn, root);
            if (entrepreneur)
            {
                SetWidth(entrepreneurs, entrepreneurRailWidth);
                Last(entrepreneurs.transform, root);
            }
            else Last(entrepreneurs.transform, cardsRow);
            if (enterprise)
            {
                SetWidth(hand, wing - actionSize - (entrepreneur ? entrepreneurRailWidth : 0f) - railGaps);
                Last(hand.transform, root);
            }
            Last(actions.transform, root);
        }

        private void ArrangeColumns(RectTransform root, float width, float height, float seats, float actionAspect,
            bool enterprise, bool entrepreneur, bool referenceAspect)
        {
            SetDeck(true);
            SetHandInAction(!enterprise);
            if (referenceAspect && enterprise) deck.minHeight = deckHeight;
            float citySize = city.WidthForHeight(height - seats);
            float maximum = Mathf.Min(preferredActions, height * actionAspect, width * .28f);
            bool cityRail = !referenceAspect && enterprise && !entrepreneur && maximum - citySize >= handRailWidth + sharedRow.spacing;
            float wing = cityRail ? maximum : Mathf.Max(minimumPlayers, Mathf.Min(maximum, citySize));
            SetWidth(players, referenceAspect ? preferredPlayers : wing);
            SetWidth(actions, referenceAspect ? preferredActions : wing);
            Last(players.transform, root);
            Last(mapColumn, root);
            Last(actions.transform, root);

            tileRow.gameObject.SetActive(cityRail);
            cardsRow.gameObject.SetActive(enterprise && (!cityRail || entrepreneur));
            entrepreneurWidth.Restore(entrepreneurs);
            handWidth.Restore(hand);
            if (cityRail)
            {
                Last(tileRow, players.transform);
                Last(city.transform, tileRow);
                SetWidth(cityElement, citySize);
                Last(hand.transform, tileRow);
                SetWidth(hand, wing - citySize - sharedRow.spacing);
            }
            else
            {
                cityWidth.Restore(cityElement);
                Last(city.transform, players.transform);
            }
            Last(entrepreneurs.transform, cardsRow);
            if (enterprise && !cityRail) Last(hand.transform, cardsRow);
            if (entrepreneur && (!referenceAspect || roundCards.ForceVertical))
            {
                float available = width - players.preferredWidth - actions.preferredWidth - columns.spacing * 2f - cardsRowLayout.spacing;
                SetWidth(entrepreneurs, Mathf.Min(roundCards.WidthForHeight(cardRowElement.preferredHeight, false), available * .5f));
            }
        }

        private void ArrangePortrait(float width, float height, float seats, float actionAspect, bool enterprise,
            bool entrepreneur, bool separateCity, bool seatBand)
        {
            tileRow.gameObject.SetActive(false);
            height -= stackedRows.spacing;
            if (seatBand)
            {
                // 放不下两列时让玩家独占一行，给完整的行动按钮和样式表留出宽度。
                Place(players.transform, stack, 1);
                SetWidth(players, width);
                players.minHeight = players.preferredHeight = seats;
                players.flexibleHeight = 0f;
                height -= seats + stackedRows.spacing;
            }
            float lowerWidth = width - lowerRow.spacing * (separateCity && !seatBand ? 2f : 1f);
            float lower = (height + lowerPreferred - upperPreferred) * .5f;
            if (!separateCity)
            {
                // 下排两列以同一高度拼满全宽：左列是席位加等比城市，右列是行动模块。
                float required = (lowerWidth - city.HorizontalInsets + city.ArtworkAspect * (seats + city.VerticalInsets)) /
                    (city.ArtworkAspect + actionAspect);
                lower = Mathf.Max(lower, required);
            }
            float minimumUpper = Mathf.Max(upperElement.minHeight, lastMapMinimum);
            lower = Mathf.Clamp(Mathf.Max(lower, minimumActionWidth / actionAspect), lowerMinimum, Mathf.Max(lowerMinimum, height - minimumUpper));
            lowerElement.minHeight = lowerElement.preferredHeight = lower;
            lowerElement.flexibleHeight = 0f;
            bool topPiles = separateCity && !seatBand && enterprise && !entrepreneur;
            SetDeck(!topPiles);
            SetHandInAction(!enterprise || topPiles);
            bool roundRail = entrepreneur && !roundCards.ForceHorizontal;
            bool handUnderMap = enterprise && !roundRail && !topPiles;
            cardsRow.gameObject.SetActive(handUnderMap);
            float railWidth = Mathf.Min(handRailWidth, width * .13f);
            if (roundRail)
            {
                railWidth = roundCards.WidthForHeight(height - lower, true);
                Last(entrepreneurs.transform, upperBand);
                SetWidth(entrepreneurs, railWidth);
            }
            else Last(entrepreneurs.transform, cardsRow);
            if (topPiles)
            {
                Last(discard.transform, upperBand);
                SetWidth(discard, railWidth);
            }
            Last(mapColumn, upperBand);
            if (roundRail)
            {
                Last(hand.transform, upperBand);
                SetWidth(hand, railWidth);
            }
            else if (topPiles)
            {
                Last(covered.transform, upperBand);
                SetWidth(covered, railWidth);
            }
            else if (handUnderMap)
            {
                Last(hand.transform, cardsRow);
                handWidth.Restore(hand);
                if (entrepreneur)
                    SetWidth(entrepreneurs, Mathf.Min(roundCards.WidthForHeight(cardRowElement.preferredHeight, false),
                        (width - cardsRowLayout.spacing) * .5f));
            }

            if (!seatBand) Last(players.transform, controlsBand);
            float citySize = city.WidthForHeight(separateCity ? lower : lower - seats);
            float actionLimit = lower * actionAspect;
            if (seatBand)
            {
                float right = Mathf.Clamp(lowerWidth - citySize, minimumActionWidth, Mathf.Min(preferredActions, actionLimit));
                SetWidth(cityElement, lowerWidth - right);
                SetWidth(actions, right);
                Last(city.transform, controlsBand);
            }
            else if (separateCity)
            {
                citySize = Mathf.Min(citySize, lowerWidth - minimumPlayers - Mathf.Min(preferredActions, actionLimit));
                citySize = Mathf.Max(minimumCityColumnWidth, citySize);
                float right = Mathf.Min(preferredActions, actionLimit, lowerWidth - minimumPlayers - citySize);
                SetWidth(cityElement, citySize);
                SetWidth(players, lowerWidth - citySize - right);
                SetWidth(actions, right);
                Last(city.transform, controlsBand);
            }
            else
            {
                float left = Mathf.Clamp(Mathf.Max(lowerWidth - actionLimit, Mathf.Min(citySize, lowerWidth * .55f)),
                    minimumPlayers, lowerWidth - minimumActionWidth);
                SetWidth(players, left);
                SetWidth(actions, lowerWidth - left);
                cityWidth.Restore(cityElement);
                Last(city.transform, players.transform);
            }
            Last(actions.transform, controlsBand);
        }

        private void SetDeck(bool together)
        {
            deck.gameObject.SetActive(together);
            deckWidth.Restore(deck);
            deck.minHeight = Mathf.Max(deckHeight, minimumSidePileHeight);
            deck.flexibleHeight = cooperation.gameObject.activeSelf ? 1f : 2f;
            if (!together) return;
            Place(deck.transform, actionContent, 2);
            Place(discard.transform, deck.transform, 0);
            Place(covered.transform, deck.transform, 1);
            discardWidth.Restore(discard);
            coveredWidth.Restore(covered);
        }

        private void SetHandInAction(bool side)
        {
            hand.minHeight = side ? Mathf.Max(handHeight, minimumSidePileHeight) : handHeight;
            hand.flexibleHeight = side ? (cooperation.gameObject.activeSelf ? 1f : 2f) : handFlex;
            if (!side) return;
            handWidth.Restore(hand);
            Place(hand.transform, actionContent, deck.transform.GetSiblingIndex() + 1);
        }

        private static void SetWidth(LayoutElement item, float value)
        {
            item.minWidth = item.preferredWidth = Mathf.Max(0f, value);
            item.flexibleWidth = 0f;
        }

        private static void Last(Transform item, Transform parent)
        {
            if (item.parent != parent) item.SetParent(parent, false);
            if (item.GetSiblingIndex() != parent.childCount - 1) item.SetAsLastSibling();
        }

        private static void Place(Transform item, Transform parent, int index)
        {
            if (item.parent != parent) item.SetParent(parent, false);
            if (item.GetSiblingIndex() != index) item.SetSiblingIndex(index);
        }
    }
}

