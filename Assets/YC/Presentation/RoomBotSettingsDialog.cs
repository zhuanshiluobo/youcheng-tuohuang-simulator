using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.Application.Sessions;
using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    [Serializable]
    public sealed class RoomBotSettingsTextConfig
    {
        public string NameSectionLabel = "名称";
        public string DifficultySectionLabel = "难度档位";
        public string RouteStyleSectionLabel = "行动倾向";
        public string RelationStyleSectionLabel = "困难风格";
        public string AdvancedSectionTitle = "高级效果数值设置";
        public string ResetAllButtonCaption = "全部恢复默认";
        public string AdvancedHintText = "覆盖指定基础效果在人机估值中的参考权重（留作默认则随难度预设）：";
        public string EffectDefaultLabelFormat = "{0}（默认 {1:0.##}）";
        public string StepMinusCaption = "-1";
        public string StepPlusCaption = "+1";
        public string ResetSingleButtonCaption = "默认";
        public string ReadOnlyTitleFormat = "人机信息 · {0}号座位";
        public string EditTitleFormat = "人机设置 · {0}号座位";
        public string AddTitleFormat = "添加人机 · {0}号座位";
        public string SaveButtonCaption = "保存设置";
        public string ConfirmAddButtonCaption = "确认添加";
        public string CloseButtonCaption = "关闭";
        public string CancelButtonCaption = "取消";
        public string CollapseLabel = "收起";
        public string ExpandLabel = "展开";
        public string AdvancedModifiedHeaderFormat = "高级效果数值设置 · 已改{0}项（{1}）";
        public string AdvancedDefaultHeaderFormat = "高级效果数值设置（{0}）";
    }

    /// <summary>
    /// 复用等待房间换座弹窗与帮助滚动区模板运行时构建的人机设置弹窗。
    /// 不修改原有资产预制体节点，也不直接耦合 YC.AI 程序集。
    /// </summary>
    public sealed class RoomBotSettingsDialog : MonoBehaviour
    {
        [SerializeField] private RoomBotSettingsTextConfig textConfig = new RoomBotSettingsTextConfig();
        private RoomBotSettingsTextConfig Text => textConfig ?? (textConfig = new RoomBotSettingsTextConfig());

        private GameObject panelRoot;
        private GameObject relationSectionRoot;
        private Text titleText, summaryText, difficultyDescText, routeDescText, relationDescText, validationText;
        private Text acceptCaption, declineCaption, advancedToggleCaption;
        private Button closeButton, acceptButton, declineButton, advancedToggleButton, resetAllButton;
        private InputField nameInput;
        private RectTransform contentRect, advancedContainer;
        private ScrollRect scrollRect;

        private Text templateText;
        private Button cleanButtonTemplate;
        private Image inputBackgroundTemplate;

        private readonly Dictionary<string, (Button button, Image image, Text label)> difficultyButtons = new Dictionary<string, (Button, Image, Text)>(StringComparer.Ordinal);
        private readonly Dictionary<string, (Button button, Image image, Text label)> routeButtons = new Dictionary<string, (Button, Image, Text)>(StringComparer.Ordinal);
        private readonly Dictionary<string, (Button button, Image image, Text label)> relationButtons = new Dictionary<string, (Button, Image, Text)>(StringComparer.Ordinal);
        private readonly Dictionary<string, EffectRowBinding> effectRows = new Dictionary<string, EffectRowBinding>(StringComparer.Ordinal);

        private int seatIndex;
        private bool isEditMode;
        private bool isReadOnly;
        private bool advancedExpanded;
        private BotSeatProfile workingProfile = BotSeatProfileCatalog.CreateDefault();
        private Action<int, BotSeatProfile, bool> onConfirmed;

        private static readonly Color InkPrimary = new Color(0.14f, 0.17f, 0.18f, 1f);
        private static readonly Color InkSecondary = new Color(0.32f, 0.37f, 0.42f, 1f);
        private static readonly Color OptionNormalBg = Color.white;
        private static readonly Color OptionSelectedBg = new Color(0.20f, 0.48f, 0.62f, 1f);
        private static readonly Color OptionSelectedInk = Color.white;

        private sealed class EffectRowBinding
        {
            public BotEffectValueDescriptor Descriptor;
            public InputField ValueInput;
            public Button MinusButton;
            public Button PlusButton;
            public Button ResetButton;
        }

        public bool IsVisible => panelRoot != null && panelRoot.activeSelf;

        internal Button GetDifficultyButton(string id) =>
            !string.IsNullOrEmpty(id) && difficultyButtons.TryGetValue(id, out var entry) ? entry.button : null;

        public static RoomBotSettingsDialog Create(
            GameObject swapPanelTemplate,
            GameObject helpPanelTemplate,
            Action<int, BotSeatProfile, bool> onConfirmed)
        {
            if (swapPanelTemplate == null || helpPanelTemplate == null) return null;
            var parent = swapPanelTemplate.transform.parent;
            var panelClone = Instantiate(swapPanelTemplate, parent, false);
            panelClone.name = "RoomBotSettingsPanel";
            panelClone.SetActive(false);

            var dialog = panelClone.AddComponent<RoomBotSettingsDialog>();
            dialog.InitializeFromTemplates(panelClone, helpPanelTemplate, onConfirmed);
            return dialog;
        }

        public void OpenForAdd(int targetSeatIndex, BotSeatProfile initial)
        {
            if (panelRoot == null) return;
            seatIndex = targetSeatIndex;
            isEditMode = false;
            isReadOnly = false;
            advancedExpanded = false;
            BotSeatProfileCatalog.TryNormalize(initial, targetSeatIndex, out workingProfile, out _);
            OpenCommon();
        }

        public void OpenForEdit(int targetSeatIndex, BotSeatProfile current, bool readOnly)
        {
            if (panelRoot == null) return;
            seatIndex = targetSeatIndex;
            isEditMode = true;
            isReadOnly = readOnly;
            advancedExpanded = false;
            BotSeatProfileCatalog.TryNormalize(current, targetSeatIndex, out workingProfile, out _);
            OpenCommon();
        }

        public void Hide()
        {
            if (panelRoot != null) panelRoot.SetActive(false);
        }

        private void OpenCommon()
        {
            if (nameInput != null)
            {
                nameInput.SetTextWithoutNotify(workingProfile.DisplayName ?? string.Empty);
                nameInput.interactable = !isReadOnly;
            }
            if (advancedContainer != null) advancedContainer.gameObject.SetActive(advancedExpanded);
            panelRoot.SetActive(true);
            panelRoot.transform.SetAsLastSibling();
            RefreshUiState();
            if (scrollRect != null) scrollRect.verticalNormalizedPosition = 1f;
        }

        private void InitializeFromTemplates(GameObject panelClone, GameObject helpPanelTemplate, Action<int, BotSeatProfile, bool> confirmHandler)
        {
            panelRoot = panelClone;
            onConfirmed = confirmHandler;

            var windowTransform = FindDescendant(panelClone.transform, "RoomSeatSwapWindow") ?? panelClone.transform;
            var windowRect = windowTransform.GetComponent<RectTransform>();
            if (windowRect != null)
            {
                var parentRect = panelClone.GetComponent<RectTransform>();
                var maxW = parentRect != null && parentRect.rect.width > 100f ? Mathf.Min(920f, parentRect.rect.width - 80f) : 920f;
                var maxH = parentRect != null && parentRect.rect.height > 100f ? Mathf.Min(720f, parentRect.rect.height - 80f) : 720f;
                windowRect.sizeDelta = new Vector2(Mathf.Max(680f, maxW), Mathf.Max(560f, maxH));
            }

            // 同步拉伸窗口边框贴合放大后的窗口尺寸，避免边框错位。
            var frameTransform = FindDescendant(windowTransform, "RoomSeatSwapWindowFrame") as RectTransform;
            if (frameTransform != null)
            {
                Stretch(frameTransform, 0f, 0f);
            }

            titleText = FindDescendant(windowTransform, "RoomSwapTitle")?.GetComponent<Text>();
            if (titleText != null)
            {
                var titleRect = titleText.rectTransform;
                titleRect.anchorMin = new Vector2(0f, 1f);
                titleRect.anchorMax = new Vector2(1f, 1f);
                titleRect.pivot = new Vector2(0.5f, 1f);
                titleRect.offsetMin = new Vector2(36f, -76f);
                titleRect.offsetMax = new Vector2(-96f, -20f);
            }

            closeButton = FindDescendant(windowTransform, "RoomSwapClose")?.GetComponent<Button>();
            if (closeButton != null)
            {
                var closeRect = closeButton.GetComponent<RectTransform>();
                closeRect.anchorMin = new Vector2(1f, 1f);
                closeRect.anchorMax = new Vector2(1f, 1f);
                closeRect.pivot = new Vector2(1f, 1f);
                closeRect.anchoredPosition = new Vector2(-24f, -20f);
            }

            acceptButton = FindDescendant(windowTransform, "RoomSwapAccept")?.GetComponent<Button>();
            declineButton = FindDescendant(windowTransform, "RoomSwapDecline")?.GetComponent<Button>();
            acceptCaption = acceptButton != null ? acceptButton.GetComponentInChildren<Text>(true) : null;
            declineCaption = declineButton != null ? declineButton.GetComponentInChildren<Text>(true) : null;

            if (titleText != null) templateText = titleText;

            // 使用纯净的 RoomSwapDecline 作为所有动态按钮模板（不带小人/皇冠残余装饰徽标）。
            if (declineButton != null)
            {
                inputBackgroundTemplate = declineButton.GetComponent<Image>();
                cleanButtonTemplate = Instantiate(declineButton, windowTransform, false);
                cleanButtonTemplate.gameObject.name = "BotCleanButtonTemplate";
                cleanButtonTemplate.gameObject.SetActive(false);
                cleanButtonTemplate.transition = Selectable.Transition.ColorTint;
                var label = cleanButtonTemplate.GetComponentInChildren<Text>(true);
                if (label != null)
                {
                    Stretch(label.rectTransform, 10f, 4f);
                    label.alignment = TextAnchor.MiddleCenter;
                    label.color = InkPrimary;
                    label.fontStyle = FontStyle.Normal;
                    if (FontUtility.IsConfigured)
                    {
                        try { label.font = FontUtility.GetRoleFont(UiFontRole.Regular); }
                        catch (InvalidOperationException) { }
                    }
                    templateText = label;
                }
            }

            // 清除克隆换座弹窗里的原提示与四色换座按钮（绝不改动原 swapPanel）。
            foreach (var childName in new[]
            {
                "RoomSwapPrompt",
                "RoomSwapTargetGreen", "RoomSwapTargetYellow", "RoomSwapTargetBlue", "RoomSwapTargetRed"
            })
            {
                var target = FindDescendant(windowTransform, childName);
                if (target != null)
                {
                    target.gameObject.SetActive(false);
                    DestroySafely(target.gameObject);
                }
            }

            if (closeButton != null)
            {
                closeButton.onClick.RemoveAllListeners();
                closeButton.onClick.AddListener(Hide);
            }
            if (declineButton != null)
            {
                declineButton.onClick.RemoveAllListeners();
                declineButton.onClick.AddListener(Hide);
                declineButton.gameObject.SetActive(true);
            }
            if (acceptButton != null)
            {
                acceptButton.onClick.RemoveAllListeners();
                acceptButton.onClick.AddListener(ConfirmSelection);
                acceptButton.gameObject.SetActive(true);
            }

            // 克隆帮助面板滚动区（含带 Mask 的 Viewport，满足 UI 测试要求），并将内部锚点拉伸适配弹窗主体区域。
            var helpReadingTemplate = FindDescendant(helpPanelTemplate.transform, "RoomHelpReading");
            if (helpReadingTemplate != null)
            {
                var readingClone = Instantiate(helpReadingTemplate.gameObject, windowTransform, false);
                readingClone.name = "RoomBotReading";
                readingClone.SetActive(true);
                var readingRect = readingClone.GetComponent<RectTransform>();
                if (readingRect != null)
                {
                    readingRect.anchorMin = Vector2.zero;
                    readingRect.anchorMax = Vector2.one;
                    readingRect.pivot = new Vector2(0.5f, 0.5f);
                    readingRect.offsetMin = new Vector2(36f, 102f);
                    readingRect.offsetMax = new Vector2(-36f, -84f);
                }

                var scrollbar = FindDescendant(readingClone.transform, "RoomHelpReadingScrollbar") as RectTransform;
                if (scrollbar != null)
                {
                    scrollbar.anchorMin = new Vector2(1f, 0f);
                    scrollbar.anchorMax = new Vector2(1f, 1f);
                    scrollbar.pivot = new Vector2(1f, 0.5f);
                    scrollbar.offsetMin = new Vector2(-14f, 0f);
                    scrollbar.offsetMax = Vector2.zero;
                }

                scrollRect = readingClone.GetComponent<ScrollRect>();
                if (scrollRect != null)
                {
                    scrollRect.horizontal = false;
                    scrollRect.vertical = true;
                    if (scrollRect.viewport != null)
                    {
                        var vpRect = scrollRect.viewport;
                        vpRect.anchorMin = Vector2.zero;
                        vpRect.anchorMax = Vector2.one;
                        vpRect.pivot = new Vector2(0.5f, 0.5f);
                        vpRect.offsetMin = Vector2.zero;
                        vpRect.offsetMax = new Vector2(-22f, 0f);
                    }
                }

                var existingContent = FindDescendant(readingClone.transform, "RoomHelpReadingContent");
                contentRect = existingContent as RectTransform ?? (scrollRect != null ? scrollRect.content : null);
                if (contentRect != null)
                {
                    contentRect.gameObject.name = "RoomBotReadingContent";
                    contentRect.anchorMin = new Vector2(0f, 1f);
                    contentRect.anchorMax = new Vector2(1f, 1f);
                    contentRect.pivot = new Vector2(0.5f, 1f);
                    contentRect.anchoredPosition = Vector2.zero;
                    contentRect.sizeDelta = Vector2.zero;

                    for (var i = contentRect.childCount - 1; i >= 0; i--)
                    {
                        var child = contentRect.GetChild(i).gameObject;
                        child.SetActive(false);
                        DestroySafely(child);
                    }
                    EnsureVerticalLayout(contentRect.gameObject, 8, new RectOffset(8, 10, 4, 8));
                    var fitter = contentRect.GetComponent<ContentSizeFitter>() ?? contentRect.gameObject.AddComponent<ContentSizeFitter>();
                    fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
                    fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                }
            }

            if (contentRect != null)
            {
                BuildBodySections();
                var valObj = CreateUiObject("BotValidationText", contentRect);
                validationText = CreateStyledText(valObj, string.Empty, 20, new Color(0.75f, 0.16f, 0.16f, 1f), TextAnchor.MiddleLeft);
                AddLayoutElement(valObj, 28f);
            }

            // 最后固定底部与关闭按钮到最上层并重新定位到底栏，保证永远不被滚动区遮挡。
            if (acceptButton != null)
            {
                var r = acceptButton.GetComponent<RectTransform>();
                r.anchorMin = new Vector2(0f, 0f);
                r.anchorMax = new Vector2(0.5f, 0f);
                r.pivot = new Vector2(0.5f, 0f);
                r.offsetMin = new Vector2(36f, 24f);
                r.offsetMax = new Vector2(-12f, 82f);
                r.SetAsLastSibling();
            }
            if (declineButton != null)
            {
                var r = declineButton.GetComponent<RectTransform>();
                r.anchorMin = new Vector2(0.5f, 0f);
                r.anchorMax = new Vector2(1f, 0f);
                r.pivot = new Vector2(0.5f, 0f);
                r.offsetMin = new Vector2(12f, 24f);
                r.offsetMax = new Vector2(-36f, 82f);
                r.SetAsLastSibling();
            }
            if (closeButton != null)
            {
                closeButton.transform.SetAsLastSibling();
            }
        }

        private void BuildBodySections()
        {
            // 摘要行
            var summaryObj = CreateUiObject("BotSummaryRow", contentRect);
            summaryText = CreateStyledText(summaryObj, string.Empty, 20, InkSecondary, TextAnchor.MiddleLeft);
            AddLayoutElement(summaryObj, 26f);

            // 名称区
            CreateHorizontalSection("BotNameSection", Text.NameSectionLabel, out var nameBody, 42f);
            nameInput = CreateInputField("BotNameInput", nameBody, 21, InputField.ContentType.Standard, BotSeatProfileCatalog.MaxDisplayNameLength);
            AddLayoutElement(nameInput.gameObject, 40f, flexibleWidth: 1f);
            nameInput.onEndEdit.AddListener(text =>
            {
                if (isReadOnly) return;
                workingProfile.DisplayName = string.IsNullOrWhiteSpace(text) ? BotSeatProfileCatalog.BuildDefaultDisplayName(seatIndex) : text.Trim();
                RefreshUiState();
            });

            // 难度档位区（数据驱动，增减难度无需改界面代码）
            BuildOptionSection(
                "BotDifficultySection",
                Text.DifficultySectionLabel,
                BotSeatProfileCatalog.DifficultyOptions,
                difficultyButtons,
                out difficultyDescText,
                id =>
                {
                    if (isReadOnly) return;
                    workingProfile.DifficultyId = id;
                    RefreshUiState();
                });

            // 行动风格区（当前关闭，固定使用自动搭配/本批训练参数）
            if (BotSeatProfileCatalog.RouteStyleSelectable)
            {
                BuildOptionSection(
                    "BotRouteStyleSection",
                    Text.RouteStyleSectionLabel,
                    BotSeatProfileCatalog.RouteStyleOptions,
                    routeButtons,
                    out routeDescText,
                    id =>
                    {
                        if (isReadOnly) return;
                        workingProfile.RouteStyleId = id;
                        RefreshUiState();
                    });
            }

            // 困难模型风格区（仅在选中困难难度时显示）
            if (BotSeatProfileCatalog.RelationStyleSelectable)
            {
                relationSectionRoot = BuildOptionSection(
                    "BotRelationStyleSection",
                    Text.RelationStyleSectionLabel,
                    BotSeatProfileCatalog.RelationStyleOptions,
                    relationButtons,
                    out relationDescText,
                    id =>
                    {
                        if (isReadOnly) return;
                        workingProfile.RelationStyleId = id;
                        RefreshUiState();
                    });
            }

            // 高级设置折叠栏
            var toggleRow = CreateUiObject("BotAdvancedHeaderRow", contentRect);
            var toggleHlg = toggleRow.AddComponent<HorizontalLayoutGroup>();
            toggleHlg.spacing = 12f;
            toggleHlg.childControlWidth = true;
            toggleHlg.childForceExpandWidth = false;
            toggleHlg.childControlHeight = true;
            toggleHlg.childForceExpandHeight = true;
            AddLayoutElement(toggleRow, 46f);

            advancedToggleButton = CreateOptionButton("BotAdvancedToggleButton", toggleRow.transform, Text.AdvancedSectionTitle, 20);
            advancedToggleCaption = advancedToggleButton.GetComponentInChildren<Text>(true);
            AddLayoutElement(advancedToggleButton.gameObject, 44f, flexibleWidth: 1f);
            advancedToggleButton.onClick.AddListener(() =>
            {
                advancedExpanded = !advancedExpanded;
                if (advancedContainer != null) advancedContainer.gameObject.SetActive(advancedExpanded);
                RefreshUiState();
            });

            resetAllButton = CreateOptionButton("BotResetAllEffectsButton", toggleRow.transform, Text.ResetAllButtonCaption, 18);
            AddLayoutElement(resetAllButton.gameObject, 44f, preferredWidth: 168f);
            resetAllButton.onClick.AddListener(() =>
            {
                if (isReadOnly) return;
                workingProfile.EffectValueOverrides.Clear();
                RefreshUiState();
            });

            var advObj = CreateUiObject("BotAdvancedContainer", contentRect);
            EnsureVerticalLayout(advObj, 8, new RectOffset(6, 6, 4, 8));
            advancedContainer = advObj.GetComponent<RectTransform>();
            advancedContainer.gameObject.SetActive(false);

            var advHintObj = CreateUiObject("BotAdvancedHint", advancedContainer);
            CreateStyledText(advHintObj, Text.AdvancedHintText, 18, InkSecondary, TextAnchor.MiddleLeft);
            AddLayoutElement(advHintObj, 28f);

            foreach (var descriptor in BotSeatProfileCatalog.AdvancedEffectOptions)
            {
                BuildEffectRow(descriptor);
            }
        }

        private GameObject BuildOptionSection(
            string sectionName,
            string label,
            IReadOnlyList<BotOptionDescriptor> options,
            Dictionary<string, (Button, Image, Text)> targetMap,
            out Text descriptionText,
            Action<string> onSelect)
        {
            var sectionObj = CreateUiObject(sectionName, contentRect);
            EnsureVerticalLayout(sectionObj, 4, new RectOffset(0, 0, 0, 2));

            var headerObj = CreateUiObject(sectionName + "Label", sectionObj.transform);
            CreateStyledText(headerObj, label, 21, InkPrimary, TextAnchor.MiddleLeft);
            AddLayoutElement(headerObj, 26f);

            var rowObj = CreateUiObject(sectionName + "Options", sectionObj.transform);
            var hlg = rowObj.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 10f;
            hlg.childControlWidth = true;
            hlg.childForceExpandWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandHeight = true;
            AddLayoutElement(rowObj, 42f);

            foreach (var option in options)
            {
                var btn = CreateOptionButton("Option_" + option.Id, rowObj.transform, option.DisplayName, 20);
                var img = btn.GetComponent<Image>();
                var txt = btn.GetComponentInChildren<Text>(true);
                AddLayoutElement(btn.gameObject, 40f, flexibleWidth: 1f);
                var id = option.Id;
                btn.onClick.AddListener(() => onSelect(id));
                targetMap[id] = (btn, img, txt);
            }

            var descObj = CreateUiObject(sectionName + "Description", sectionObj.transform);
            descriptionText = CreateStyledText(descObj, string.Empty, 17, InkSecondary, TextAnchor.MiddleLeft);
            AddLayoutElement(descObj, 22f);
            return sectionObj;
        }

        private void BuildEffectRow(BotEffectValueDescriptor descriptor)
        {
            var rowObj = CreateUiObject("EffectRow_" + descriptor.Key, advancedContainer);
            var hlg = rowObj.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 8f;
            hlg.childControlWidth = true;
            hlg.childForceExpandWidth = false;
            hlg.childControlHeight = true;
            hlg.childForceExpandHeight = true;
            AddLayoutElement(rowObj, 42f);

            var labelObj = CreateUiObject("EffectLabel", rowObj.transform);
            CreateStyledText(
                labelObj,
                string.Format(CultureInfo.InvariantCulture, Text.EffectDefaultLabelFormat, descriptor.DisplayName, descriptor.DefaultValue),
                19,
                InkPrimary,
                TextAnchor.MiddleLeft);
            AddLayoutElement(labelObj, 40f, flexibleWidth: 1f);

            var minusBtn = CreateOptionButton("MinusButton", rowObj.transform, Text.StepMinusCaption, 19);
            AddLayoutElement(minusBtn.gameObject, 40f, preferredWidth: 58f);

            var input = CreateInputField("ValueInput", rowObj.transform, 19, InputField.ContentType.DecimalNumber, 8);
            AddLayoutElement(input.gameObject, 40f, preferredWidth: 96f);

            var plusBtn = CreateOptionButton("PlusButton", rowObj.transform, Text.StepPlusCaption, 19);
            AddLayoutElement(plusBtn.gameObject, 40f, preferredWidth: 58f);

            var resetBtn = CreateOptionButton("ResetButton", rowObj.transform, Text.ResetSingleButtonCaption, 18);
            AddLayoutElement(resetBtn.gameObject, 40f, preferredWidth: 76f);

            var key = descriptor.Key;
            minusBtn.onClick.AddListener(() => StepEffectValue(descriptor, -1.0));
            plusBtn.onClick.AddListener(() => StepEffectValue(descriptor, 1.0));
            resetBtn.onClick.AddListener(() =>
            {
                if (isReadOnly) return;
                workingProfile.EffectValueOverrides.Remove(key);
                RefreshUiState();
            });
            input.onEndEdit.AddListener(raw =>
            {
                if (isReadOnly) return;
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
                    double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out parsed))
                {
                    SetEffectValue(descriptor, parsed);
                }
                RefreshUiState();
            });

            effectRows[key] = new EffectRowBinding
            {
                Descriptor = descriptor,
                ValueInput = input,
                MinusButton = minusBtn,
                PlusButton = plusBtn,
                ResetButton = resetBtn
            };
        }

        private void StepEffectValue(BotEffectValueDescriptor descriptor, double delta)
        {
            if (isReadOnly) return;
            var current = GetEffectiveValue(descriptor);
            SetEffectValue(descriptor, current + delta);
            RefreshUiState();
        }

        private void SetEffectValue(BotEffectValueDescriptor descriptor, double value)
        {
            var clamped = Math.Max(descriptor.MinValue, Math.Min(descriptor.MaxValue, Math.Round(value, 2, MidpointRounding.AwayFromZero)));
            if (Math.Abs(clamped - descriptor.DefaultValue) <= 0.005)
                workingProfile.EffectValueOverrides.Remove(descriptor.Key);
            else
                workingProfile.EffectValueOverrides[descriptor.Key] = clamped;
        }

        private double GetEffectiveValue(BotEffectValueDescriptor descriptor)
        {
            return workingProfile.EffectValueOverrides != null &&
                workingProfile.EffectValueOverrides.TryGetValue(descriptor.Key, out var value)
                ? value
                : descriptor.DefaultValue;
        }

        private void RefreshUiState()
        {
            bool isHardDifficulty = string.Equals(workingProfile.DifficultyId, "hard", StringComparison.Ordinal);
            if (!isHardDifficulty)
            {
                workingProfile.RelationStyleId = BotSeatProfileCatalog.DefaultRelationStyleId;
            }
            if (relationSectionRoot != null)
            {
                relationSectionRoot.SetActive(BotSeatProfileCatalog.RelationStyleSelectable && isHardDifficulty);
            }

            if (titleText != null)
            {
                string titleFormat = isReadOnly
                    ? Text.ReadOnlyTitleFormat
                    : isEditMode
                        ? Text.EditTitleFormat
                        : Text.AddTitleFormat;
                titleText.text = string.Format(CultureInfo.InvariantCulture, titleFormat, seatIndex + 1);
            }

            if (summaryText != null) summaryText.text = BotSeatProfileCatalog.FormatSummary(workingProfile);
            if (acceptCaption != null) acceptCaption.text = isEditMode ? Text.SaveButtonCaption : Text.ConfirmAddButtonCaption;
            if (declineCaption != null) declineCaption.text = isReadOnly ? Text.CloseButtonCaption : Text.CancelButtonCaption;
            if (acceptButton != null) acceptButton.gameObject.SetActive(!isReadOnly);
            if (declineButton != null)
            {
                declineButton.gameObject.SetActive(true);
                var r = declineButton.GetComponent<RectTransform>();
                r.anchorMin = new Vector2(isReadOnly ? 0.25f : 0.5f, 0f);
                r.anchorMax = new Vector2(isReadOnly ? 0.75f : 1f, 0f);
                r.offsetMin = new Vector2(isReadOnly ? 0f : 12f, 24f);
                r.offsetMax = new Vector2(isReadOnly ? 0f : -36f, 82f);
            }

            RefreshOptionButtons(difficultyButtons, workingProfile.DifficultyId);
            RefreshOptionButtons(routeButtons, workingProfile.RouteStyleId);
            RefreshOptionButtons(relationButtons, workingProfile.RelationStyleId);

            if (difficultyDescText != null)
                difficultyDescText.text = BotSeatProfileCatalog.DifficultyOptions.FirstOrDefault(o => o.Id == workingProfile.DifficultyId)?.Description ?? string.Empty;
            if (routeDescText != null)
                routeDescText.text = BotSeatProfileCatalog.RouteStyleOptions.FirstOrDefault(o => o.Id == workingProfile.RouteStyleId)?.Description ?? string.Empty;
            if (relationDescText != null)
                relationDescText.text = BotSeatProfileCatalog.RelationStyleOptions.FirstOrDefault(o => o.Id == workingProfile.RelationStyleId)?.Description ?? string.Empty;

            var customCount = workingProfile.EffectValueOverrides?.Count ?? 0;
            if (advancedToggleCaption != null)
            {
                var arrow = advancedExpanded ? Text.CollapseLabel : Text.ExpandLabel;
                advancedToggleCaption.text = customCount > 0
                    ? string.Format(CultureInfo.InvariantCulture, Text.AdvancedModifiedHeaderFormat, customCount, arrow)
                    : string.Format(CultureInfo.InvariantCulture, Text.AdvancedDefaultHeaderFormat, arrow);
            }
            if (resetAllButton != null)
            {
                resetAllButton.interactable = !isReadOnly && customCount > 0;
            }

            foreach (var pair in effectRows)
            {
                var row = pair.Value;
                var val = GetEffectiveValue(row.Descriptor);
                var isCustom = workingProfile.EffectValueOverrides != null && workingProfile.EffectValueOverrides.ContainsKey(pair.Key);
                row.ValueInput.SetTextWithoutNotify(val.ToString("0.##", CultureInfo.InvariantCulture));
                row.ValueInput.interactable = !isReadOnly;
                row.MinusButton.interactable = !isReadOnly && val > row.Descriptor.MinValue + 0.005;
                row.PlusButton.interactable = !isReadOnly && val < row.Descriptor.MaxValue - 0.005;
                row.ResetButton.interactable = !isReadOnly && isCustom;
            }

            var valid = BotSeatProfileCatalog.TryNormalize(workingProfile, seatIndex, out _, out var error);
            if (validationText != null) validationText.text = valid ? string.Empty : error;
            if (acceptButton != null) acceptButton.interactable = !isReadOnly && valid;

            if (contentRect != null) LayoutRebuilder.ForceRebuildLayoutImmediate(contentRect);
        }

        private void RefreshOptionButtons(Dictionary<string, (Button button, Image image, Text label)> map, string selectedId)
        {
            foreach (var pair in map)
            {
                var selected = string.Equals(pair.Key, selectedId, StringComparison.Ordinal);
                pair.Value.button.interactable = !isReadOnly || selected;
                if (pair.Value.image != null)
                    pair.Value.image.color = selected ? OptionSelectedBg : OptionNormalBg;
                if (pair.Value.label != null)
                    pair.Value.label.color = selected ? OptionSelectedInk : InkPrimary;
            }
        }

        private void ConfirmSelection()
        {
            if (isReadOnly) { Hide(); return; }
            if (nameInput != null)
                workingProfile.DisplayName = nameInput.text;
            if (!BotSeatProfileCatalog.TryNormalize(workingProfile, seatIndex, out var normalized, out var error))
            {
                if (validationText != null) validationText.text = error;
                return;
            }
            Hide();
            onConfirmed?.Invoke(seatIndex, normalized, isEditMode);
        }

        private GameObject CreateHorizontalSection(string name, string label, out Transform bodyTransform, float height)
        {
            var row = CreateUiObject(name, contentRect);
            var hlg = row.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 12f;
            hlg.childControlWidth = true;
            hlg.childForceExpandWidth = false;
            hlg.childControlHeight = true;
            hlg.childForceExpandHeight = true;
            AddLayoutElement(row, height);

            var labelObj = CreateUiObject(name + "Label", row.transform);
            CreateStyledText(labelObj, label, 22, InkPrimary, TextAnchor.MiddleLeft);
            AddLayoutElement(labelObj, height, preferredWidth: 86f);
            bodyTransform = row.transform;
            return row;
        }

        private Button CreateOptionButton(string name, Transform parent, string caption, int fontSize)
        {
            Button button;
            if (cleanButtonTemplate != null)
            {
                button = Instantiate(cleanButtonTemplate, parent, false);
                button.gameObject.name = name;
                button.gameObject.SetActive(true);
                button.onClick = new Button.ButtonClickedEvent();
                var text = button.GetComponentInChildren<Text>(true);
                if (text != null)
                {
                    text.text = caption;
                    text.fontSize = fontSize;
                    text.color = InkPrimary;
                    text.alignment = TextAnchor.MiddleCenter;
                }
                return button;
            }

            var obj = CreateUiObject(name, parent);
            var img = obj.AddComponent<Image>();
            img.color = OptionNormalBg;
            button = obj.AddComponent<Button>();
            var textObj = CreateUiObject("Label", obj.transform);
            var label = CreateStyledText(textObj, caption, fontSize, InkPrimary, TextAnchor.MiddleCenter);
            Stretch(label.rectTransform);
            return button;
        }

        private InputField CreateInputField(string name, Transform parent, int fontSize, InputField.ContentType contentType, int charLimit)
        {
            var obj = CreateUiObject(name, parent);
            var bg = obj.AddComponent<Image>();
            if (inputBackgroundTemplate != null)
            {
                bg.sprite = inputBackgroundTemplate.sprite;
                bg.type = inputBackgroundTemplate.type;
                bg.material = inputBackgroundTemplate.material;
            }
            bg.color = new Color(0.16f, 0.19f, 0.24f, 0.96f);

            var input = obj.AddComponent<InputField>();
            input.contentType = contentType;
            input.characterLimit = charLimit;

            var textObj = CreateUiObject("Text", obj.transform);
            var text = CreateStyledText(textObj, string.Empty, fontSize, Color.white, TextAnchor.MiddleLeft);
            text.supportRichText = false;
            Stretch(text.rectTransform, 12f, 4f);
            input.textComponent = text;
            return input;
        }

        private Text CreateStyledText(GameObject target, string content, int fontSize, Color color, TextAnchor alignment)
        {
            var text = target.GetComponent<Text>() ?? target.AddComponent<Text>();
            Font roleFont = null;
            try { roleFont = FontUtility.GetRoleFont(UiFontRole.Regular); } catch (InvalidOperationException) { }
            if (roleFont != null)
            {
                text.font = roleFont;
            }
            else if (templateText != null)
            {
                text.font = templateText.font;
            }
            if (templateText != null)
            {
                text.material = templateText.material;
            }
            text.fontStyle = FontStyle.Normal;
            text.text = content;
            text.fontSize = fontSize;
            text.color = color;
            text.alignment = alignment;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            text.raycastTarget = false;
            return text;
        }

        private static GameObject CreateUiObject(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return go;
        }

        private static void EnsureVerticalLayout(GameObject target, float spacing, RectOffset padding)
        {
            var vlg = target.GetComponent<VerticalLayoutGroup>() ?? target.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = spacing;
            vlg.padding = padding;
            vlg.childControlWidth = true;
            vlg.childForceExpandWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandHeight = false;
        }

        private static void AddLayoutElement(GameObject target, float preferredHeight, float preferredWidth = -1f, float flexibleWidth = -1f)
        {
            var le = target.GetComponent<LayoutElement>() ?? target.AddComponent<LayoutElement>();
            le.minHeight = preferredHeight;
            le.preferredHeight = preferredHeight;
            if (preferredWidth >= 0f) le.preferredWidth = preferredWidth;
            if (flexibleWidth >= 0f) le.flexibleWidth = flexibleWidth;
        }

        private static void Stretch(RectTransform rect, float padX = 0f, float padY = 0f)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(padX, padY);
            rect.offsetMax = new Vector2(-padX, -padY);
        }

        private static void DestroySafely(GameObject target)
        {
            if (target == null) return;
            if (UnityEngine.Application.isPlaying) Destroy(target);
            else DestroyImmediate(target);
        }

        private static Transform FindDescendant(Transform root, string targetName)
        {
            if (root == null) return null;
            if (string.Equals(root.name, targetName, StringComparison.Ordinal)) return root;
            for (var i = 0; i < root.childCount; i++)
            {
                var found = FindDescendant(root.GetChild(i), targetName);
                if (found != null) return found;
            }
            return null;
        }
    }
}
