using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    /// <summary>在同一个视口内分配成员与设置所占的空间。</summary>
    [AddComponentMenu("布局/房间主体自适应布局")]
    public sealed class RoomBodyResponsiveLayout : LayoutGroup
    {
        [SerializeField] private RectTransform memberPanel, settingsPanel;
        [SerializeField] private RoomSettingsLayout settingsLayout;
        [SerializeField] private VerticalLayoutGroup memberColumn, seatList;
        [SerializeField] private RoomSeatResponsiveLayout[] seats;
        [SerializeField, Min(0f)] private float columnSpacing = 12f;
        [SerializeField, Min(0f)] private float minimumMemberWidth = 384f;
        [SerializeField, Min(0f)] private float stackedSpacing = 12f;
        [SerializeField, Range(.1f, .9f)] private float stackedMemberShare;
        [SerializeField, Min(1f)] private float memberReferenceHeight;
        private float scaleLimit, sharedScale, memberHeightBudget;

        public override int layoutPriority => 1;

        // 外框图片的原始宽度不参与分栏；只为席位实际内容和成员栏内边距预留空间。
        private float MemberRowWidth => memberColumn != null && seatList != null
            ? Mathf.Max(minimumMemberWidth, memberColumn.padding.horizontal + seatList.preferredWidth)
            : minimumMemberWidth;
        private bool Stacked => rectTransform.rect.width <
            MemberRowWidth + columnSpacing + LayoutUtility.GetMinWidth(settingsPanel);

        public override void CalculateLayoutInputHorizontal()
        {
            base.CalculateLayoutInputHorizontal();
            var preferred = settingsPanel == null ? 0f : LayoutUtility.GetPreferredWidth(settingsPanel);
            SetLayoutInputForAxis(0f, preferred + columnSpacing + MemberRowWidth, 1f, 0);
        }

        public override void SetLayoutHorizontal()
        {
            if (memberPanel == null || settingsLayout == null) return;
            var stacked = Stacked;
            var available = rectTransform.rect.width;
            var settingsWidth = stacked ? available : Mathf.Min(LayoutUtility.GetPreferredWidth(settingsPanel),
                available - columnSpacing - MemberRowWidth);
            var memberWidth = stacked ? available : available - settingsWidth - columnSpacing;
            var height = Mathf.Max(1f, rectTransform.rect.height);
            memberHeightBudget = stacked ? Mathf.Max(1f, (height - stackedSpacing) * stackedMemberShare) : height;
            var settingsHeightBudget = stacked ? Mathf.Max(1f, height - memberHeightBudget - stackedSpacing) : height;
            scaleLimit = Mathf.Clamp(Mathf.Min(memberHeightBudget / memberReferenceHeight,
                settingsHeightBudget / settingsLayout.MinimumPanelHeight,
                settingsWidth / LayoutUtility.GetMinWidth(settingsPanel)), .01f, 1f);
            // 用固定的逻辑宽度测量席位换行，避免长名字的测高结果反过来改变测量宽度。
            var memberLayoutWidth = memberWidth / scaleLimit;
            sharedScale = ScaleForMemberHeight();
            SetPanelScale(memberPanel, sharedScale);
            SetPanelScale(settingsPanel, sharedScale);
            SetChildAlongAxisWithScale(memberPanel, 0, 0f, memberLayoutWidth, sharedScale);
            var settingsX = stacked ? 0f : memberLayoutWidth * sharedScale + columnSpacing;
            SetChildAlongAxisWithScale(settingsPanel, 0, settingsX, (available - settingsX) / sharedScale, sharedScale);
            // 设置列按可用高度决定横向分栏，在子布局测量选项前提供本次视口的高度。
            SetChildAlongAxisWithScale(settingsPanel, 1, stacked ? memberHeightBudget + stackedSpacing : 0f,
                settingsHeightBudget / sharedScale, sharedScale);
        }

        private void SetPanelScale(RectTransform panel, float scale)
        {
            m_Tracker.Add(this, panel, DrivenTransformProperties.Scale);
            panel.localScale = new Vector3(scale, scale, 1f);
        }

        public override void CalculateLayoutInputVertical() => SetLayoutInputForAxis(0f, 0f, 1f, 1);

        private float ScaleForMemberHeight() => Mathf.Min(scaleLimit,
            memberHeightBudget / Mathf.Max(1f, LayoutUtility.GetPreferredHeight(memberPanel)));

        public override void SetLayoutVertical()
        {
            if (memberPanel == null || sharedScale <= 0f) return;
            // 文字高度在纵向阶段才就绪。需要重新分配宽度时让两栏一起进入下一次布局。
            if (!Mathf.Approximately(ScaleForMemberHeight(), sharedScale)) SetDirty();
            SetChildAlongAxisWithScale(memberPanel, 1, 0f, memberHeightBudget / sharedScale, sharedScale);
        }

        /// <summary>只在一次房间 Render 后比较已绑定的四座，不在 Update 中扫描层级。</summary>
        public void RefreshContentLayout()
        {
            var changed = false;
            if (seats != null)
                foreach (var seat in seats)
                    if (seat != null) changed |= seat.CaptureContentChanges();
            if (changed) SetDirty();
        }
    }
}
