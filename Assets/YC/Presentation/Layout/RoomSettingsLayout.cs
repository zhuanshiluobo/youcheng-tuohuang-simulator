using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    public sealed class RoomSettingsLayout : LayoutGroup
    {
        [SerializeField] private RectTransform maps, modes, expansions, summary;
        [SerializeField] private ScrollRect modeList, packList;
        [SerializeField] private UiFlowLayoutGroup modeFlow;
        [SerializeField] private VerticalLayoutGroup packColumn;
        [SerializeField] private float preferredPanelWidth, minimumSideBySideWidth, preferredMapWidth;
        [SerializeField] private float gap, minimumOptionWidth, expansionWidth, optionsHeight, compactModeHeight, summaryMinimumHeight;
        private bool mapBelow;
        private Vector2 measuredLists;

        public override int layoutPriority => 1;
        internal float MinimumPanelHeight => padding.vertical + compactModeHeight + gap + summaryMinimumHeight;
        private float InnerHeight => Mathf.Max(0f, rectTransform.rect.height - padding.vertical);
        private float OptionsLimit => Mathf.Max(0f, InnerHeight - summaryMinimumHeight - gap);

        public override void CalculateLayoutInputHorizontal()
        {
            base.CalculateLayoutInputHorizontal();
            SetLayoutInputForAxis(minimumSideBySideWidth, preferredPanelWidth, 0f, 0);
        }

        // 列表及视口在框内拉伸，测量包含标题、内边距和滚动条占位。
        private static float WidthInset(ScrollRect list) =>
            -((RectTransform)list.transform).sizeDelta.x - list.viewport.sizeDelta.x - list.content.sizeDelta.x;
        private static float HeightInset(ScrollRect list) =>
            -((RectTransform)list.transform).sizeDelta.y - list.viewport.sizeDelta.y;

        private float ModeHeight(float width) =>
            HeightInset(modeList) + modeFlow.MeasureHeight(width - WidthInset(modeList));

        private float PackHeight(float width)
        {
            var height = HeightInset(packList) + packColumn.padding.vertical;
            var itemWidth = width - WidthInset(packList) - packColumn.padding.horizontal;
            var itemCount = 0;
            foreach (RectTransform item in packList.content)
            {
                if (!item.gameObject.activeSelf) continue;
                if (itemCount++ > 0) height += packColumn.spacing;
                if (!item.TryGetComponent<VerticalLayoutGroup>(out var column))
                {
                    height += LayoutUtility.GetPreferredHeight(item);
                    continue;
                }
                var textWidth = Mathf.Max(1f, itemWidth - column.padding.horizontal);
                height += column.padding.vertical;
                var lines = 0;
                foreach (Transform child in item)
                {
                    if (!child.gameObject.activeSelf) continue;
                    if (child.TryGetComponent<GameplayTextView>(out var docView) && docView.HasDocument)
                    {
                        if (lines++ > 0) height += column.spacing;
                        height += Mathf.Ceil(Mathf.Max(0f, docView.preferredHeight));
                        continue;
                    }
                    if (!child.TryGetComponent<Text>(out var text)) continue;
                    if (lines++ > 0) height += column.spacing;
                    var settings = text.GetGenerationSettings(new Vector2(textWidth, 0f));
                    height += Mathf.Ceil(text.cachedTextGeneratorForLayout.GetPreferredHeight(text.text, settings) / text.pixelsPerUnit);
                }
            }
            return height;
        }

        public override void SetLayoutHorizontal()
        {
            var inner = Mathf.Max(1f, rectTransform.rect.width - padding.horizontal);
            var mapWidth = Mathf.Min(preferredMapWidth, inner * preferredMapWidth / (preferredPanelWidth - padding.horizontal));
            var beside = inner - mapWidth - 2f * gap;
            var packWidth = Mathf.Min(expansionWidth, beside * .5f);
            // 选项放不下时先把地图移入下排，上排的全部宽度交给两个选项列表。
            mapBelow = beside < minimumOptionWidth * 2f || ModeHeight(beside - packWidth) > OptionsLimit ||
                PackHeight(packWidth) > OptionsLimit;
            var available = mapBelow ? inner - gap : beside;
            if (mapBelow)
            {
                mapWidth = Mathf.Min(preferredMapWidth, available * .5f);
                packWidth = Mathf.Min(expansionWidth, available * .5f);
            }
            var modeWidth = available - packWidth;
            if (mapBelow && (ModeHeight(modeWidth) > OptionsLimit || PackHeight(packWidth) > OptionsLimit))
            {
                // 先留出能显示全部模式的最小宽度，其余尽量给扩展描述。
                var low = minimumOptionWidth;
                var high = Mathf.Max(low, available - minimumOptionWidth);
                while (high - low > 1f)
                {
                    var mid = (low + high) * .5f;
                    if (ModeHeight(mid) <= OptionsLimit) high = mid;
                    else low = mid;
                }
                modeWidth = high;
                packWidth = available - modeWidth;
            }
            var optionsX = mapBelow ? padding.left : padding.left + mapWidth + gap;
            SetChildAlongAxis(maps, 0, padding.left, mapWidth);
            SetChildAlongAxis(modes, 0, optionsX, modeWidth);
            SetChildAlongAxis(expansions, 0, optionsX + modeWidth + gap, packWidth);
            SetChildAlongAxis(summary, 0, padding.left + mapWidth + gap, inner - mapWidth - gap);
        }

        public override void CalculateLayoutInputVertical() =>
            SetLayoutInputForAxis(MinimumPanelHeight, MinimumPanelHeight, 0f, 1);

        public override void SetLayoutVertical()
        {
            measuredLists = new Vector2(modeFlow.preferredHeight, packColumn.preferredHeight);
            var modeHeight = HeightInset(modeList) + measuredLists.x;
            var packHeight = HeightInset(packList) + measuredLists.y;
            var desired = Mathf.Max(mapBelow ? compactModeHeight : optionsHeight, Mathf.Max(modeHeight, packHeight));
            var upper = Mathf.Min(OptionsLimit, desired);
            var lowerTop = padding.top + upper + gap;
            var lower = Mathf.Max(0f, InnerHeight - upper - gap);
            SetChildAlongAxis(modes, 1, padding.top, upper);
            SetChildAlongAxis(expansions, 1, padding.top, upper);
            SetChildAlongAxis(maps, 1, mapBelow ? lowerTop : padding.top, mapBelow ? lower : InnerHeight);
            SetChildAlongAxis(summary, 1, lowerTop, lower);
        }

        private void LateUpdate()
        {
            // 内部列表经过 ScrollRect 的视口，内容测高变化不会自动传到外层布局。
            if (modeFlow != null && packColumn != null &&
                measuredLists != new Vector2(modeFlow.preferredHeight, packColumn.preferredHeight)) SetDirty();
        }
    }
}
