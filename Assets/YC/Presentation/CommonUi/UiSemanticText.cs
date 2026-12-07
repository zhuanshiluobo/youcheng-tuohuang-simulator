using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    [RequireComponent(typeof(Text))]
    public sealed class UiSemanticText : MonoBehaviour
    {
        [SerializeField] private UiFontRoles fonts;
        [SerializeField] private UiFontRole role;
        [SerializeField] private FontStyle style = FontStyle.Normal;
        [SerializeField] private float baselineOffset;
        private Text label;

        public UiFontRole Role => role;
        public float BaselineOffset => baselineOffset;

        private void Awake()
        {
            ApplyRole();
        }

        private void OnEnable()
        {
            ApplyRole();
        }

        public void SetValue(string value)
        {
            if (label == null) label = GetComponent<Text>();
            label.text = value ?? string.Empty;
            ApplyRole();
        }

        public void ApplyRole()
        {
            if (label == null) label = GetComponent<Text>();
            if (fonts == null) return;
            var font = fonts.Get(role);
            if (font != null && (fonts.MissingGlyphBoldFallback != null || fonts.MissingGlyphFallback != null))
            {
                bool needsBoldFallback = role == UiFontRole.Emphasis || role == UiFontRole.SpecialWord;
                var fallback = needsBoldFallback && fonts.MissingGlyphBoldFallback != null
                    ? fonts.MissingGlyphBoldFallback
                    : fonts.MissingGlyphFallback;
                for (var i = 0; i < label.text.Length; i++)
                {
                    var glyph = label.text[i];
                    if (glyph == '\n' || glyph == '\r' || glyph == '\t') continue;
                    if (!font.HasCharacter(glyph))
                    {
                        if (fallback != null && fallback.HasCharacter(glyph))
                            font = fallback;
                        else if (fonts.MissingGlyphFallback != null)
                            font = fonts.MissingGlyphFallback;
                        break;
                    }
                }
            }
            if (font != null) label.font = font;
            label.fontStyle = FontStyle.Normal;
        }
    }
}
