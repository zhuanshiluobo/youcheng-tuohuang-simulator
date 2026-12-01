using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

namespace YC.Presentation
{
    public sealed class EntrepreneurCardStrip : MonoBehaviour
    {
        private enum Direction { [InspectorName("自动")] Automatic, [InspectorName("横排")] Horizontal, [InspectorName("竖排")] Vertical }
        [SerializeField, InspectorName("排列方向")] private Direction direction;
        [SerializeField] private ScrollRect scroll;
        [SerializeField] private GridLayoutGroup grid;
        [SerializeField] private RectTransform header, characterHand;
        [SerializeField, Min(0f)] private float minimumInset;
        [SerializeField, Min(1f)] private float maximumCardRatio = 1.5f;

        private Vector2 lastSize;
        private float lastHandWidth;
        private CardPileView handPile;
        private RectTransform Region => (RectTransform)header.parent;
        private float HeaderHeight => -header.offsetMin.y;
        private Vector2 HandSize
        {
            get
            {
                if (!handPile) handPile = characterHand.GetComponentInChildren<CardPileView>(true);
                return handPile.SlotPrefab.Root.sizeDelta * (handPile.SlotScale * characterHand.lossyScale.x / Region.lossyScale.x);
            }
        }
        public float MinimumHorizontalHeight => HeaderHeight + 2f * minimumInset + HandSize.y / Mathf.Sqrt(maximumCardRatio);
        public bool ForceHorizontal => direction == Direction.Horizontal;
        public bool ForceVertical => direction == Direction.Vertical;
        public float WidthForHeight(float height, bool verticalColumn)
        {
            Vector2 card = HandSize;
            float factor = Mathf.Sqrt(maximumCardRatio);
            float innerHeight = Mathf.Max(0f, height - HeaderHeight - 2f * minimumInset);
            // 一列可完整显示五张时只占其所需宽度，多余空间留给相邻模块。
            bool column = direction == Direction.Vertical || (direction == Direction.Automatic && verticalColumn);
            int count = Mathf.Max(1, scroll.content.childCount);
            float scale = Mathf.Clamp(innerHeight / ((column ? count : 1) * card.y), 1f / factor, factor);
            return card.x * scale * (column ? 1 : count) + 2f * minimumInset;
        }
        private Direction lastDirection;
        private bool vertical;
        private void OnEnable() => lastSize = Vector2.negativeInfinity;

        internal void RouteDrag(PointerEventData data)
        {
            if (!scroll.horizontal && !scroll.vertical) return;
            data.pointerDrag = scroll.gameObject;
            scroll.OnInitializePotentialDrag(data);
        }

        private void LateUpdate()
        {
            var region = Region.rect.size;
            var handSize = HandSize;
            float inset = minimumInset;
            if (region == lastSize && lastDirection == direction && Mathf.Approximately(lastHandWidth, handSize.x)) return;
            lastDirection = direction;
            lastSize = region;
            lastHandWidth = handSize.x;
            var available = Vector2.Max(Vector2.zero, region - new Vector2(2f * inset, HeaderHeight + 2f * inset));
            bool nextVertical = direction == Direction.Vertical ||
                (direction == Direction.Automatic && available.y > available.x);
            var count = scroll.content.childCount;
            var cells = nextVertical ? new Vector2(1, count) : new Vector2(count, 1);
            float factor = Mathf.Sqrt(maximumCardRatio);
            float fit = nextVertical ? available.x / handSize.x : available.y / handSize.y;
            grid.cellSize = handSize * Mathf.Clamp(fit, 1f / factor, factor);
            var extent = Vector2.Scale(grid.cellSize, cells);
            var size = Vector2.Min(available, extent);
            var extra = (available - size) * .5f;
            scroll.viewport.offsetMin = extra + Vector2.one * inset;
            scroll.viewport.offsetMax = -extra - new Vector2(inset, HeaderHeight + inset);
            grid.childAlignment = nextVertical ? TextAnchor.UpperCenter : TextAnchor.MiddleLeft;
            grid.constraint = nextVertical ? GridLayoutGroup.Constraint.FixedColumnCount : GridLayoutGroup.Constraint.FixedRowCount;
            scroll.content.sizeDelta = nextVertical ? new Vector2(size.x, Mathf.Max(size.y, extent.y))
                : new Vector2(Mathf.Max(size.x, extent.x), size.y);
            var offset = nextVertical == vertical ? scroll.content.anchoredPosition : Vector2.zero;
            scroll.StopMovement();
            vertical = nextVertical;
            scroll.horizontal = !vertical && extent.x > size.x + .01f;
            scroll.vertical = vertical && extent.y > size.y + .01f;
            scroll.content.anchoredPosition = new Vector2(scroll.horizontal ? Mathf.Clamp(offset.x, size.x - extent.x, 0f) : 0f,
                scroll.vertical ? Mathf.Clamp(offset.y, 0f, extent.y - size.y) : 0f);
        }
    }
}
