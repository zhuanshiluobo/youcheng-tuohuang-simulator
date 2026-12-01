using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    public sealed partial class GameplayExpansionUi
    {
        [SerializeField] private ScrollRect cooperationScroll;
        [SerializeField] private RectTransform cooperationContent;
        [SerializeField] private LayoutElement cooperationContentLayout;
        [SerializeField] private LayoutElement cooperationRegionLayout;
        [SerializeField] private GameObject cooperationGap;
        [SerializeField] private LayoutElement cardPileRowLayout;

        private sealed class CooperationRow
        {
            internal GameObject Root;
            internal Text Name;
            internal Image Logo;
            internal Image[] Grades;
            internal GameObject[] EmptySlots;
        }

        private readonly List<CooperationRow> cooperationRows = new List<CooperationRow>();
        private float cooperationBaseHeight = -1f;
        private float cooperationRegionBaseHeight, cooperationRegionMinHeight, cardPileRowBaseHeight, cooperationRowStep;
        private int displayedCooperationCount = -1;
        private bool cooperationReferenceAspect;


        private IReadOnlyList<CooperationRow> PrepareCooperationRows(int count)
        {
            if (cooperationRows.Count == 0)
            {
                cooperationBaseHeight = cooperationContentLayout.preferredHeight;
                cooperationRegionBaseHeight = cooperationRegionLayout.preferredHeight;
                cooperationRegionMinHeight = cooperationRegionLayout.minHeight;
                cardPileRowBaseHeight = cardPileRowLayout.preferredHeight;
                for (int row = 0; row < cooperationNames.Length; row++)
                {
                    var grades = new Image[6]; var empty = new GameObject[6];
                    Array.Copy(cooperationGrades, row * 6, grades, 0, 6);
                    Array.Copy(cooperationEmptySlots, row * 6, empty, 0, 6);
                    cooperationRows.Add(new CooperationRow { Root = cooperationNames[row].transform.parent.gameObject,
                        Name = cooperationNames[row], Logo = cooperationLogos[row], Grades = grades, EmptySlots = empty });
                }
            }
            var first = (RectTransform)cooperationRows[0].Root.transform;
            var second = (RectTransform)cooperationRows[1].Root.transform;
            Vector2 interval = second.anchoredPosition - first.anchoredPosition;
            if (interval.y >= 0f || Math.Abs(interval.x) > .01f)
                throw new InvalidOperationException("企业合作行的原预制体顺序无效。");
            while (cooperationRows.Count < count)
            {
                var prototype = cooperationRows[0];
                var clone = Instantiate(prototype.Root, cooperationContent, false);
                clone.name = prototype.Root.name + " " + (cooperationRows.Count + 1);
                var rect = (RectTransform)clone.transform;
                rect.anchoredPosition = first.anchoredPosition + interval * cooperationRows.Count;
                var grades = new Image[6]; var empty = new GameObject[6];
                for (int level = 0; level < 6; level++)
                {
                    grades[level] = Corresponding(prototype.Root.transform, clone.transform, prototype.Grades[level].transform).GetComponent<Image>();
                    empty[level] = Corresponding(prototype.Root.transform, clone.transform, prototype.EmptySlots[level].transform).gameObject;
                }
                cooperationRows.Add(new CooperationRow { Root = clone,
                    Name = Corresponding(prototype.Root.transform, clone.transform, prototype.Name.transform).GetComponent<Text>(),
                    Logo = Corresponding(prototype.Root.transform, clone.transform, prototype.Logo.transform).GetComponent<Image>(),
                    Grades = grades, EmptySlots = empty });
            }
            cooperationRowStep = -interval.y;
            float height = cooperationBaseHeight + Mathf.Max(0, count - cooperationNames.Length) * cooperationRowStep;
            displayedCooperationCount = count;
            if (!Mathf.Approximately(cooperationContentLayout.preferredHeight, height))
            {
                cooperationContentLayout.preferredHeight = height;
                LayoutRebuilder.MarkLayoutForRebuild(cooperationContent);
            }
            ApplyCooperationLayout(GameplayModuleLayout.UsesReferenceAspect);
            return cooperationRows;
        }

        private void ApplyCooperationLayout(bool referenceAspect)
        {
            cooperationReferenceAspect = referenceAspect;
            // 两个牌区共用一行，第五家借一行高度，后续企业只增加滚动内容。
            float extra = referenceAspect && displayedCooperationCount >= 5 ? cooperationRowStep : 0f;
            cooperationRegionLayout.minHeight = cooperationRegionMinHeight + extra;
            cooperationRegionLayout.preferredHeight = cooperationRegionBaseHeight + extra;
            cardPileRowLayout.preferredHeight = cardPileRowBaseHeight - extra;
            UpdateCooperationScroll();
        }

        private void UpdateCooperationScroll()
        {
            bool scrollable = displayedCooperationCount > (cooperationReferenceAspect ? 5 : 4) &&
                cooperationContentLayout.preferredHeight * cooperationContent.localScale.y > cooperationScroll.viewport.rect.height + .1f;
            if (!scrollable && (cooperationScroll.vertical || Mathf.Abs(cooperationContent.anchoredPosition.y) > .01f))
            {
                cooperationScroll.StopMovement();
                cooperationContent.anchoredPosition = new Vector2(cooperationContent.anchoredPosition.x, 0f);
            }
            cooperationScroll.vertical = scrollable;
        }

        private static Transform Corresponding(Transform originalRoot, Transform cloneRoot, Transform original)
        {
            var path = new Stack<int>();
            for (var node = original; node != originalRoot; node = node.parent)
            {
                if (node == null) throw new InvalidOperationException("企业合作行引用不属于原预制体行。");
                path.Push(node.GetSiblingIndex());
            }
            var target = cloneRoot;
            while (path.Count > 0) target = target.GetChild(path.Pop());
            return target;
        }

        private void ClearCooperationRows()
        {
            cooperationSignature = null;
            displayedCooperationCount = -1;
            if (cooperationBaseHeight >= 0f && cooperationRegionLayout != null && cardPileRowLayout != null && cooperationScroll != null)
                ApplyCooperationLayout(false);
            for (int row = cooperationNames?.Length ?? 0; row < cooperationRows.Count; row++)
                if (cooperationRows[row].Root != null) cooperationRows[row].Root.SetActive(false);
            if (cooperationContentLayout != null && cooperationBaseHeight >= 0f)
            {
                cooperationContentLayout.preferredHeight = cooperationBaseHeight;
                if (cooperationContent != null) LayoutRebuilder.MarkLayoutForRebuild(cooperationContent);
            }
            if (cooperationScroll != null) cooperationScroll.StopMovement();
        }
    }
}
