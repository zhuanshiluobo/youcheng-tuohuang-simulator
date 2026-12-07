using System;
using UnityEngine;

namespace YC.Presentation
{
    public enum UiTypographyTier
    {
        PageTitle = 0,
        DialogTitle = 1,
        SectionHeading = 2,
        Body = 3,
        SubHint = 4,
        ButtonPrimary = 5,
        ButtonCompact = 6
    }

    /// <summary>全仓标准 7 级字号阶梯与行距/最小可读字号规范资产。</summary>
    [CreateAssetMenu(fileName = "UiTypographyCatalog", menuName = "YC/Presentation/UI Typography Catalog")]
    public sealed class UiTypographyCatalog : ScriptableObject
    {
        public const int CanonicalMinimumReadableFontSize = 12;

        [Header("7 级标准字号阶梯（1080p 基准）")]
        [SerializeField, Min(12)] private int pageTitle = 40;
        [SerializeField, Min(12)] private int dialogTitle = 30;
        [SerializeField, Min(12)] private int sectionHeading = 24;
        [SerializeField, Min(12)] private int body = 20;
        [SerializeField, Min(12)] private int subHint = 16;
        [SerializeField, Min(12)] private int buttonPrimary = 24;
        [SerializeField, Min(12)] private int buttonCompact = 18;

        [Header("全局可读性下限与行距基准")]
        [SerializeField, Min(12)] private int minimumReadableFontSize = CanonicalMinimumReadableFontSize;
        [SerializeField, Range(1f, 1.6f)] private float defaultLineSpacing = 1f;

        public int PageTitle => pageTitle;
        public int DialogTitle => dialogTitle;
        public int SectionHeading => sectionHeading;
        public int Body => body;
        public int SubHint => subHint;
        public int ButtonPrimary => buttonPrimary;
        public int ButtonCompact => buttonCompact;
        public int MinimumReadableFontSize => minimumReadableFontSize;
        public float DefaultLineSpacing => defaultLineSpacing;

        public int GetSize(UiTypographyTier tier)
        {
            switch (tier)
            {
                case UiTypographyTier.PageTitle: return pageTitle;
                case UiTypographyTier.DialogTitle: return dialogTitle;
                case UiTypographyTier.SectionHeading: return sectionHeading;
                case UiTypographyTier.Body: return body;
                case UiTypographyTier.SubHint: return subHint;
                case UiTypographyTier.ButtonPrimary: return buttonPrimary;
                case UiTypographyTier.ButtonCompact: return buttonCompact;
                default: throw new ArgumentOutOfRangeException(nameof(tier), tier, null);
            }
        }

        public UiFontRole GetDefaultFontRole(UiTypographyTier tier)
        {
            switch (tier)
            {
                case UiTypographyTier.PageTitle:
                case UiTypographyTier.DialogTitle:
                case UiTypographyTier.SectionHeading:
                case UiTypographyTier.ButtonPrimary:
                case UiTypographyTier.ButtonCompact:
                    return UiFontRole.Emphasis;
                case UiTypographyTier.Body:
                case UiTypographyTier.SubHint:
                default:
                    return UiFontRole.Regular;
            }
        }

        public bool TryValidateConfiguration(out string reason)
        {
            if (minimumReadableFontSize < CanonicalMinimumReadableFontSize)
            {
                reason = "UiTypographyCatalog 最小可读字号不能低于 12。";
                return false;
            }
            if (pageTitle < dialogTitle || dialogTitle < sectionHeading || sectionHeading < body ||
                body < subHint || subHint < minimumReadableFontSize ||
                buttonPrimary < buttonCompact || buttonCompact < minimumReadableFontSize)
            {
                reason = "UiTypographyCatalog 7 级字号阶梯必须严格递减且不低于最小可读字号。";
                return false;
            }
            if (float.IsNaN(defaultLineSpacing) || float.IsInfinity(defaultLineSpacing) || defaultLineSpacing < 1f)
            {
                reason = "UiTypographyCatalog 默认行距无效。";
                return false;
            }
            reason = string.Empty;
            return true;
        }
    }
}
