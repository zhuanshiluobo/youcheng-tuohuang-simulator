using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    /// <summary>保留原生网格，纵向剩余空间均分给各行之间和上下两端。</summary>
    [AddComponentMenu("布局/上下均分间距网格布局")]
    public sealed class UiDistributedGridLayoutGroup : GridLayoutGroup
    {
        [SerializeField, Min(0f)] private float minimumCanvasGap;
        private float scaleInCanvas = 1f;
        public float MinimumScaleInCanvas
        {
            get
            {
                int rows = Mathf.CeilToInt((float)transform.childCount / Mathf.Max(1, constraintCount));
                float roomForGaps = rectTransform.rect.height - padding.vertical - rows * cellSize.y;
                return roomForGaps > 0f ? Mathf.Max(0, rows - 1) * minimumCanvasGap / roomForGaps : 0f;
            }
        }
        public void SetScaleInCanvas(float value)
        {
            if (Mathf.Approximately(value, scaleInCanvas)) return;
            scaleInCanvas = value;
            SetDirty();
        }

        public override void SetLayoutVertical()
        {
            if (constraint != Constraint.FixedColumnCount || rectChildren.Count == 0)
            {
                base.SetLayoutVertical();
                return;
            }

            var rows = Mathf.CeilToInt((float)rectChildren.Count / Mathf.Max(1, constraintCount));
            var authoredSpacing = m_Spacing;
            var authoredCell = m_CellSize;
            var alignment = m_ChildAlignment;
            try
            {
                if (minimumCanvasGap > 0f)
                {
                    float gap = minimumCanvasGap / Mathf.Max(.01f, scaleInCanvas);
                    m_Spacing = Vector2.Max(authoredSpacing, new Vector2(gap, gap));
                    float width = (rectTransform.rect.width - padding.horizontal - (constraintCount - 1) * m_Spacing.x) / constraintCount;
                    m_CellSize.x = Mathf.Min(authoredCell.x, Mathf.Max(1f, width));
                }
                var requiredHeight = padding.vertical + rows * cellSize.y + (rows - 1) * spacing.y;
                var surplus = Mathf.Max(0f, rectTransform.rect.height - requiredHeight);
                m_Spacing.y += surplus / (rows + 1);
                // 居中把剩下的两份空间分给上下两端，保留原来的水平对齐。
                m_ChildAlignment = (TextAnchor)(3 + (int)alignment % 3);
                base.SetLayoutVertical();
            }
            finally
            {
                m_CellSize = authoredCell;
                m_Spacing = authoredSpacing;
                m_ChildAlignment = alignment;
            }
        }
    }
}
