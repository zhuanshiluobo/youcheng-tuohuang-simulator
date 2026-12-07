using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.UI;
using YC.Application.Sessions;
using YC.Domain.Rules;
using YC.Infrastructure.Multiplayer;
using YC.Infrastructure.Persistence;

namespace YC.Presentation
{
    /// <summary>通用窗口的存档业务层；布局与静态基础组件由存档预制体持有，超出初始槽数时克隆首行模板动态扩展。</summary>
    public sealed class MatchSaveWindowView : MonoBehaviour
    {
        [SerializeField] private GenericWindowView window;
        [SerializeField] private Button[] rows;
        [SerializeField] private Text[] rowTexts;
        [SerializeField] private Text[] rowTimes;
        [SerializeField] private Text[] rowPlayerNames;
        [SerializeField] private Image[] rowPlayerIcons;
        [SerializeField] private Text[] rowResources;
        [SerializeField] private Sprite[] playerMarkerSprites;
        [SerializeField] private Button[] deleteButtons;
        [SerializeField] private GenericWindowView deleteConfirmationPrefab;
        [SerializeField] private string timeFormat = "yyyy-MM-dd HH:mm:ss";
        [SerializeField] private Text message;
        [SerializeField] private Button nextMemberButton;
        [SerializeField] private string loadTitle = "读取存档";
        [SerializeField] private string saveTitle = "手动存档";
        [SerializeField] private string seatsTitle = "续局席位";
        [SerializeField] private string loadHint = "选择存档后点击确认读取。";
        [SerializeField] private string saveHint = "可新建独立存档节点或选择已有手动存档覆盖。";
        [SerializeField] private string seatsHint = "为缺席席位选择替补成员。替补将继承该席位的全部状态和私有手牌。";
        [SerializeField] private string overwriteHint = "此手动存档已有记录。确认后将覆盖该文件。";
        [SerializeField] private string loadingHint = "正在检查存档并准备对局…";
        [SerializeField] private string manualLabel = "手动";
        [SerializeField] private string autoLabel = "自动";
        [SerializeField] private string emptyLabel = "空槽位";
        [SerializeField] private string localLabel = "本地对局";
        [SerializeField] private string onlineLabel = "联机对局";
        [SerializeField] private string threePlayerLabel = "三人地图";
        [SerializeField] private string fourPlayerLabel = "四人地图";
        [SerializeField] private string slotFormat = "{0}　{1}　{2}　{3}　回合 {4}　{5}";
        [SerializeField] private string resourceFormat = "源岩 {0}　源石 {1}　异铁 {2}　至纯源石 {3}　金券 {4}";
        [SerializeField] private string unnamedPlayerFormat = "玩家{0}";
        [SerializeField] private string emptyFormat = "{0}　{1}";
        [SerializeField] private string selectedFormat = "▶ {0}";
        [SerializeField] private string errorFormat = "操作失败：{0}";
        [SerializeField] private string seatFormat = "席位 {0}　原操作者：{1}\n当前：{2}　{3}";
        [SerializeField] private string presentLabel = "已到场";
        [SerializeField] private string absentLabel = "保留 / 缺席";
        [SerializeField] private string memberFormat = "待分配成员：{0}\n{1}";
        [SerializeField] private string noMemberLabel = "没有等待分配的成员。原玩家可直接加入对应席位。";

        private sealed class RowWidgets
        {
            public Button RowButton;
            public Text TitleText;
            public Text TimeText;
            public Text PlayerNameText;
            public Image PlayerIconImage;
            public Text ResourceText;
            public Button DeleteButton;
        }

        private sealed class DisplayEntry
        {
            public bool IsNewManual;
            public MatchSaveSlot Slot;
        }

        private enum Mode { Load, Save, Seats }
        private static MatchSaveWindowView activeWindow;
        private static int closedFrame = -1;

        private Mode mode;
        private StartMenuController menu;
        private List<MatchSaveSlot> slots;
        private readonly List<DisplayEntry> displayEntries = new List<DisplayEntry>();
        private readonly List<RowWidgets> rowWidgets = new List<RowWidgets>();
        private readonly List<string> dynamicLabels = new List<string>();
        private ResumeSeatAssignmentPresenter seatPresenter;

        private string titlePath, timePath, playerNamePath, playerIconPath, resourcePath, deletePath;
        private bool templateCaptured;
        private int selected = -1;
        private bool busy;
        private string saveFailure;
        private GenericWindowView deleteConfirmation;

        public static bool IsAnyOpen => activeWindow != null && activeWindow.gameObject.activeInHierarchy;
        public static bool WasClosedThisFrame => closedFrame == Time.frameCount;

        public static void OpenLoad(StartMenuController menu)
        {
            if (menu == null || !menu.CanOpenMatchSave) return;
            Open(Mode.Load, menu);
        }

        public static void OpenSave()
        {
            if (MatchSaveController.Instance == null || !MatchSaveController.Instance.CanSave) return;
            Open(Mode.Save, null);
        }

        public static void OpenSaveFailure(string error)
        {
            OpenSave();
            if (activeWindow != null)
            {
                activeWindow.saveFailure = error;
                activeWindow.message.text = string.Format(activeWindow.errorFormat, error);
            }
        }

        public static void OpenSeats()
        {
            var room = OnlineRoomServiceProvider.GetActive()?.GetCurrentRoom();
            if (room?.Resume == null || room.HasStarted || room.LocalPlayerId != room.HostPlayerId) return;
            Open(Mode.Seats, null);
        }

        private static void Open(Mode mode, StartMenuController menu)
        {
            if (IsAnyOpen) return;
            var prefab = Resources.Load<MatchSaveWindowView>("MatchSaveWindow");
            if (prefab == null) { Debug.LogError("缺少存档窗口预制体 MatchSaveWindow。"); return; }
            var instance = Instantiate(prefab);
            instance.mode = mode;
            instance.menu = menu;
            activeWindow = instance;
            if (mode == Mode.Seats)
            {
                instance.seatPresenter = new ResumeSeatAssignmentPresenter(
                    instance.window, instance.message, instance.nextMemberButton,
                    instance.rows, instance.rowTexts, instance.rowTimes, instance.deleteButtons,
                    i => instance.RefreshRowDetails(i, null),
                    instance.seatsTitle, instance.seatsHint, instance.seatFormat,
                    instance.presentLabel, instance.absentLabel, instance.memberFormat,
                    instance.noMemberLabel, instance.selectedFormat, instance.errorFormat);
                if (!instance.seatPresenter.Refresh())
                {
                    activeWindow = null;
                    Destroy(instance.gameObject);
                    return;
                }
            }
            else
            {
                foreach (var row in instance.rows) row.gameObject.SetActive(false);
                _ = instance.RefreshSlots();
            }
            instance.window.Show();
            if (mode == Mode.Save) GameplayHudFrame.Active?.ShowInformationOverlay(instance.gameObject);
        }

        private void Awake()
        {
            window.Confirmed.AddListener(Confirm);
            InitializeRowPool();
            nextMemberButton.onClick.AddListener(() => seatPresenter?.NextMember());
        }

        private void InitializeRowPool()
        {
            if (rowWidgets.Count > 0) return;
            CaptureTemplatePaths();
            for (int i = 0; i < rows.Length; i++)
            {
                var w = new RowWidgets
                {
                    RowButton = rows[i],
                    TitleText = rowTexts[i],
                    TimeText = rowTimes[i],
                    PlayerNameText = rowPlayerNames[i],
                    PlayerIconImage = rowPlayerIcons[i],
                    ResourceText = rowResources[i],
                    DeleteButton = deleteButtons[i]
                };
                int index = i;
                w.RowButton.onClick.AddListener(() => Select(index));
                w.DeleteButton.onClick.AddListener(() => RequestDelete(index));
                rowWidgets.Add(w);
                dynamicLabels.Add(string.Empty);
            }
        }

        private void CaptureTemplatePaths()
        {
            if (templateCaptured || rows == null || rows.Length == 0 || rows[0] == null) return;
            Transform root = rows[0].transform;
            titlePath = RelativePath(root, rowTexts[0]?.transform);
            timePath = RelativePath(root, rowTimes[0]?.transform);
            playerNamePath = RelativePath(root, rowPlayerNames[0]?.transform);
            playerIconPath = RelativePath(root, rowPlayerIcons[0]?.transform);
            resourcePath = RelativePath(root, rowResources[0]?.transform);
            deletePath = RelativePath(root, deleteButtons[0]?.transform);
            templateCaptured = true;
        }

        private static string RelativePath(Transform root, Transform target)
        {
            if (root == null || target == null) return null;
            if (target == root) return string.Empty;
            var stack = new Stack<string>();
            var cursor = target;
            while (cursor != null && cursor != root)
            {
                stack.Push(cursor.name);
                cursor = cursor.parent;
            }
            return cursor == root ? string.Join("/", stack) : null;
        }

        private static T FindByPath<T>(Transform root, string path) where T : Component
        {
            if (root == null || path == null) return null;
            var target = path.Length == 0 ? root : root.Find(path);
            return target != null ? target.GetComponent<T>() : null;
        }

        private void EnsureRowCapacity(int requiredCount)
        {
            InitializeRowPool();
            if (requiredCount <= rowWidgets.Count || rows == null || rows.Length == 0 || rows[0] == null) return;
            var template = rows[0].gameObject;
            var parent = template.transform.parent;
            while (rowWidgets.Count < requiredCount)
            {
                int index = rowWidgets.Count;
                var clone = Instantiate(template, parent);
                clone.name = "DynamicSaveSlot" + (index + 1);
                var rowButton = clone.GetComponent<Button>();
                var deleteButton = FindByPath<Button>(clone.transform, deletePath);
                rowButton.onClick.RemoveAllListeners();
                rowButton.onClick.AddListener(() => Select(index));
                if (deleteButton != null)
                {
                    deleteButton.onClick.RemoveAllListeners();
                    deleteButton.onClick.AddListener(() => RequestDelete(index));
                }
                rowWidgets.Add(new RowWidgets
                {
                    RowButton = rowButton,
                    TitleText = FindByPath<Text>(clone.transform, titlePath),
                    TimeText = FindByPath<Text>(clone.transform, timePath),
                    PlayerNameText = FindByPath<Text>(clone.transform, playerNamePath),
                    PlayerIconImage = FindByPath<Image>(clone.transform, playerIconPath),
                    ResourceText = FindByPath<Text>(clone.transform, resourcePath),
                    DeleteButton = deleteButton
                });
                dynamicLabels.Add(string.Empty);
            }
        }

        private void OnDisable()
        {
            if (activeWindow != this) return;
            activeWindow = null;
            closedFrame = Time.frameCount;
            if (UnityEngine.Application.isPlaying) Destroy(gameObject);
        }

        private void OnDestroy()
        {
            if (deleteConfirmation != null) Destroy(deleteConfirmation.gameObject);
        }

        private void Update()
        {
            if (mode == Mode.Seats) seatPresenter?.Tick();
        }

        private async Task RefreshSlots()
        {
            SetBusy(true);
            string subtitle = mode == Mode.Save ? saveHint : loadHint;
            window.SetContent(mode == Mode.Save ? saveTitle : loadTitle, string.Empty, subtitle);
            nextMemberButton.gameObject.SetActive(false);
            try
            {
                slots = await MatchSaveController.Ensure().ListSlotPreviewsAsync();
                if (this == null || !isActiveAndEnabled) return;

                displayEntries.Clear();
                if (mode == Mode.Save)
                {
                    displayEntries.Add(new DisplayEntry { IsNewManual = true });
                    foreach (var slot in slots)
                    {
                        if (!slot.IsAutomatic)
                            displayEntries.Add(new DisplayEntry { Slot = slot });
                    }
                    selected = 0;

                    var controller = MatchSaveController.Instance;
                    string gameId = controller?.CurrentGameId;
                    var latestAuto = slots.FirstOrDefault(s => s.IsAutomatic && s.Data != null && s.Error == null && s.Data.GameId == gameId);
                    var hints = new List<string> { saveHint };
                    if (latestAuto != null)
                    {
                        string autoTime = new DateTime(latestAuto.Data.SavedUtcTicks, DateTimeKind.Utc).ToLocalTime().ToString(timeFormat);
                        hints.Add("本局最近自动保存：" + autoTime);
                    }
                    if (controller != null && controller.HasUnconfirmedOnlineProgress)
                        hints.Add("当前窗口尚有未全员确认的操作，手动存档将保存至最近一次全员确认进度。");
                    window.SetContent(saveTitle, string.Empty, string.Join("\n", hints));
                }
                else
                {
                    foreach (var slot in slots)
                        displayEntries.Add(new DisplayEntry { Slot = slot });
                    if (displayEntries.Count == 0)
                        window.SetContent(loadTitle, string.Empty, "暂无可用存档。");
                    selected = -1;
                }

                EnsureRowCapacity(displayEntries.Count);
                for (int i = 0; i < rowWidgets.Count; i++)
                {
                    var w = rowWidgets[i];
                    if (i >= displayEntries.Count)
                    {
                        w.RowButton.gameObject.SetActive(false);
                        dynamicLabels[i] = string.Empty;
                        continue;
                    }

                    var entry = displayEntries[i];
                    w.RowButton.gameObject.SetActive(true);
                    if (entry.IsNewManual)
                    {
                        RefreshRowDetails(i, null);
                        w.TimeText.gameObject.SetActive(false);
                        w.TimeText.text = string.Empty;
                        if (w.DeleteButton != null) w.DeleteButton.gameObject.SetActive(false);
                        dynamicLabels[i] = "＋ 新建手动存档　创建新存档节点（不覆盖已有存档）";
                        continue;
                    }

                    var slot = entry.Slot;
                    var data = slot.Data;
                    w.TimeText.gameObject.SetActive(data != null);
                    w.TimeText.text = data == null ? string.Empty
                        : new DateTime(data.SavedUtcTicks, DateTimeKind.Utc).ToLocalTime().ToString(timeFormat);
                    if (w.DeleteButton != null) w.DeleteButton.gameObject.SetActive(slot.Exists);

                    string kind = slot.IsAutomatic ? (slot.IsLatest ? autoLabel + "（最新）" : autoLabel) : manualLabel;
                    var metadata = data?.ReadArchiveMetadata();
                    RefreshRowDetails(i, data);
                    if (data == null)
                    {
                        dynamicLabels[i] = string.Format(emptyFormat, kind, slot.Error ?? emptyLabel);
                    }
                    else
                    {
                        string modeSummary = FormatModeAndExpansions(metadata?["RuleConfiguration"]);
                        string mapSummary = data.MapId == YC.Domain.Maps.StaticMapDefinitions.ThreePlayerMapId ? threePlayerLabel : fourPlayerLabel;
                        string phaseSummary = FormatPhaseAndActionRound(metadata);
                        dynamicLabels[i] = string.Format(slotFormat, kind,
                            data.Mode == LaunchMode.Local ? localLabel : onlineLabel,
                            modeSummary, mapSummary, data.Round, phaseSummary)
                            + (slot.Error == null ? string.Empty : "\n" + slot.Error);
                    }
                }

                UpdateSelection();
                if (!string.IsNullOrEmpty(saveFailure)) message.text = string.Format(errorFormat, saveFailure);
                else if (mode == Mode.Save) message.text = "将新建一条独立手动存档。";
            }
            catch (Exception ex)
            {
                if (this != null) message.text = string.Format(errorFormat, ex.Message);
            }
            finally
            {
                if (this != null) SetBusy(false);
            }
        }

        private static string FormatModeAndExpansions(JToken configurationToken)
        {
            if (!(configurationToken is JObject config)) return "标准";
            var modes = new List<string>();
            string primaryMode = (string)config["RuleModeId"];
            if (!string.IsNullOrWhiteSpace(primaryMode)) modes.Add(TranslateRuleMode(primaryMode));
            if (config["AdditionalRuleModeIds"] is JArray extraModes)
            {
                foreach (var token in extraModes)
                {
                    string extra = (string)token;
                    if (!string.IsNullOrWhiteSpace(extra) && !modes.Contains(TranslateRuleMode(extra)))
                        modes.Add(TranslateRuleMode(extra));
                }
            }
            string modeLabel = modes.Count > 0 ? string.Join("+", modes) : "标准";

            var expansions = new List<string>();
            if (config["EnabledExpansionIds"] is JArray expansionIds)
            {
                foreach (var token in expansionIds)
                {
                    string id = (string)token;
                    if (string.IsNullOrWhiteSpace(id) || id == "core") continue;
                    expansions.Add(TranslateExpansion(id));
                }
            }
            return expansions.Count > 0 ? modeLabel + " · " + string.Join("+", expansions) : modeLabel;
        }

        private static string TranslateRuleMode(string modeId) =>
            YC.Domain.Presentation.PhaseDisplayCatalog.GetRuleModeName(modeId, compact: true, externalResolver: ResolveExternalRuleModeName);

        private static string TranslateExpansion(string expansionId) =>
            YC.Domain.Presentation.PhaseDisplayCatalog.GetExpansionName(expansionId, externalResolver: ResolveExternalExpansionName);

        private static string ResolveExternalRuleModeName(string modeId)
        {
            try
            {
                var options = ExternalContentRuntime.GetGameplayOptions();
                return options?.Modes?.FirstOrDefault(m => string.Equals(m.Id, modeId, StringComparison.Ordinal))?.DisplayName;
            }
            catch { return null; }
        }

        private static string ResolveExternalExpansionName(string expansionId)
        {
            try
            {
                var options = ExternalContentRuntime.GetGameplayOptions();
                return options?.Expansions?.FirstOrDefault(e => string.Equals(e.Id, expansionId, StringComparison.Ordinal))?.DisplayName;
            }
            catch { return null; }
        }

        private static string FormatPhaseAndActionRound(JObject state)
        {
            int actionRound = (int?)state?["ActionRound"] ?? 0;
            var phaseToken = state?["Phase"];
            if (phaseToken != null && Enum.IsDefined(typeof(GamePhase), (int)phaseToken))
            {
                return YC.Domain.Presentation.PhaseDisplayCatalog.GetPhaseName((GamePhase)(int)phaseToken, actionRound);
            }
            return "行动轮 " + actionRound;
        }

        private int RefreshRowDetails(int index, MatchSaveData data)
        {
            InitializeRowPool();
            if (index < 0 || index >= rowWidgets.Count) return 0;
            var w = rowWidgets[index];
            var state = data?.ReadArchiveMetadata();
            var players = state?["Players"] as JArray;
            int currentPlayerId = (int?)state?["CurrentPlayerId"] ?? -1;
            var currentPlayer = players?.FirstOrDefault(player => (int?)player["PlayerId"] == currentPlayerId);
            if (w.PlayerNameText != null)
            {
                w.PlayerNameText.gameObject.SetActive(currentPlayer != null);
                string playerName = (string)currentPlayer?["Name"];
                if (currentPlayer != null && string.IsNullOrWhiteSpace(playerName))
                    playerName = data.Seats.Find(s => s.PlayerId == currentPlayerId)?.PlayerName;
                w.PlayerNameText.text = currentPlayer == null ? string.Empty
                    : string.IsNullOrWhiteSpace(playerName) ? string.Format(unnamedPlayerFormat, currentPlayerId) : playerName;
            }
            if (w.PlayerIconImage != null)
            {
                int colorIndex = (int?)currentPlayer?["Color"] ?? -1;
                var marker = colorIndex >= 0 && colorIndex < playerMarkerSprites.Length ? playerMarkerSprites[colorIndex] : null;
                w.PlayerIconImage.sprite = marker;
                w.PlayerIconImage.gameObject.SetActive(marker != null);
            }

            // 联机存档展示本人席位资源与分数；本地热座展示当前行动玩家（回退到 LocalPlayerId）资源与分数，避免上下错位。
            int detailPlayerId = data == null ? -1 : (data.Mode == LaunchMode.Local && currentPlayer != null ? currentPlayerId : data.LocalPlayerId);
            var detailPlayer = players?.FirstOrDefault(player => (int?)player["PlayerId"] == detailPlayerId);
            var resources = detailPlayer?["Resources"];
            if (w.ResourceText != null)
            {
                w.ResourceText.gameObject.SetActive(resources != null);
                if (resources == null)
                {
                    w.ResourceText.text = string.Empty;
                }
                else
                {
                    string baseRes = string.Format(resourceFormat,
                        (int?)resources["Originium"] ?? 0, (int?)resources["OriginiumShard"] ?? 0,
                        (int?)resources["Iron"] ?? 0, (int?)resources["PureOriginium"] ?? 0, (int?)resources["GoldVoucher"] ?? 0);
                    int? score = (int?)detailPlayer["Score"];
                    string ownerPrefix = data.Mode == LaunchMode.Host ? "本机 " : string.Empty;
                    w.ResourceText.text = score.HasValue ? $"{ownerPrefix}{score.Value}分　{baseRes}" : baseRes;
                }
            }
            return (int?)state?["ActionRound"] ?? 0;
        }

        private void Select(int index)
        {
            if (busy || index < 0) return;
            if (mode == Mode.Seats)
            {
                seatPresenter?.Select(index);
                return;
            }
            if (index >= displayEntries.Count) return;
            var entry = displayEntries[index];
            if (mode == Mode.Load && (entry.Slot == null || !entry.Slot.Exists)) return;

            selected = index;
            if (entry.IsNewManual)
                message.text = "将新建一条独立手动存档。";
            else if (mode == Mode.Save)
                message.text = entry.Slot.Error ?? overwriteHint;
            else
                message.text = entry.Slot.Error ?? loadHint;
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            if (mode == Mode.Seats)
            {
                seatPresenter?.UpdateSelection();
                return;
            }
            if (mode == Mode.Load && (selected < 0 || selected >= displayEntries.Count || displayEntries[selected].Slot == null || !displayEntries[selected].Slot.Exists))
                selected = -1;

            for (int i = 0; i < rowWidgets.Count; i++)
            {
                var w = rowWidgets[i];
                if (i >= displayEntries.Count)
                {
                    w.RowButton.interactable = false;
                    if (w.DeleteButton != null) w.DeleteButton.interactable = false;
                    continue;
                }
                var entry = displayEntries[i];
                if (w.TitleText != null)
                    w.TitleText.text = i == selected ? string.Format(selectedFormat, dynamicLabels[i]) : dynamicLabels[i];
                w.RowButton.interactable = !busy && (entry.IsNewManual || (entry.Slot != null && entry.Slot.Exists));
                if (w.DeleteButton != null)
                    w.DeleteButton.interactable = !busy && !entry.IsNewManual && entry.Slot != null && entry.Slot.Exists;
            }

            bool canConfirm = selected >= 0 && selected < displayEntries.Count;
            if (canConfirm && mode == Mode.Load)
            {
                var slot = displayEntries[selected].Slot;
                canConfirm = slot != null && slot.Data != null && slot.Error == null;
            }
            window.ConfirmButton.interactable = !busy && canConfirm;
        }

        private void SetBusy(bool value)
        {
            busy = value;
            window.SetInteractionEnabled(!value);
            if (mode == Mode.Seats)
                seatPresenter?.SetBusy(value);
            else
            {
                nextMemberButton.interactable = false;
                UpdateSelection();
            }
        }

        private void RequestDelete(int index)
        {
            if (busy || mode == Mode.Seats || index < 0 || index >= displayEntries.Count) return;
            var entry = displayEntries[index];
            if (entry.IsNewManual || entry.Slot == null || !entry.Slot.Exists || string.IsNullOrEmpty(entry.Slot.SaveId)) return;
            string saveId = entry.Slot.SaveId;
            SetBusy(true);
            deleteConfirmation = Instantiate(deleteConfirmationPrefab);
            deleteConfirmation.Cancelled.AddListener(CancelDelete);
            deleteConfirmation.Confirmed.AddListener(() => DeleteSaveById(saveId));
            deleteConfirmation.Show();
        }

        private void CancelDelete()
        {
            Destroy(deleteConfirmation.gameObject);
            deleteConfirmation = null;
            SetBusy(false);
        }

        private async void DeleteSaveById(string saveId)
        {
            deleteConfirmation.SetInteractionEnabled(false);
            deleteConfirmation.ConfirmButton.interactable = false;
            try
            {
                await MatchSaveController.Ensure().DeleteByIdAsync(saveId);
                if (this == null) return;
                selected = mode == Mode.Save ? 0 : -1;
                await RefreshSlots();
                if (this == null) return;
                if (mode == Mode.Load) message.text = displayEntries.Count == 0 ? "暂无可用存档。" : string.Empty;
                menu?.RefreshMatchSaveAvailability();
            }
            catch (Exception ex)
            {
                if (this == null) return;
                await RefreshSlots();
                if (this == null) return;
                message.text = string.Format(errorFormat, ex.Message);
                menu?.RefreshMatchSaveAvailability();
            }
            finally
            {
                if (this != null)
                {
                    if (deleteConfirmation != null) Destroy(deleteConfirmation.gameObject);
                    deleteConfirmation = null;
                    SetBusy(false);
                }
            }
        }

        private async void Confirm()
        {
            if (busy || selected < 0) return;
            if (mode == Mode.Seats)
            {
                seatPresenter?.Confirm();
                return;
            }
            if (selected >= displayEntries.Count) return;
            var entry = displayEntries[selected];
            if (mode == Mode.Load)
            {
                if (entry.Slot != null && !string.IsNullOrEmpty(entry.Slot.SaveId))
                    LoadSelected(entry.Slot.SaveId, selected);
                return;
            }

            SetBusy(true);
            try
            {
                var saves = MatchSaveController.Ensure();
                bool ok = entry.IsNewManual
                    ? await saves.SaveNewManualAsync()
                    : await saves.SaveManualByIdAsync(entry.Slot.SaveId);
                if (this == null) return;
                if (ok) window.Hide();
                else message.text = string.Format(errorFormat, saves.LastFailure);
            }
            finally { if (this != null) SetBusy(false); }
        }

        private async void LoadSelected(string saveId, int loadingEntryIndex)
        {
            if (busy || menu == null) return;
            SetBusy(true);
            message.text = loadingHint;
            slots = null;
            try
            {
                await Task.Yield();
                using var validation = new MatchSaveData.ValidationScope(reuseUnchangedValidation: true);
                var data = await MatchSaveController.Ensure().ReadForMenuLoadByIdAsync(saveId, validation);
                await menu.RestoreMatchWithValidation(data, validation);
                window.Hide();
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                MatchSaveController.Instance?.ClearPreparedLocalRestore();
                GameLaunchContext.Instance?.ClearRestore();
                if (this != null && isActiveAndEnabled)
                {
                    await RefreshSlots();
                    if (this != null && isActiveAndEnabled)
                    {
                        int restoredIndex = displayEntries.FindIndex(e => e.Slot != null && e.Slot.SaveId == saveId);
                        if (restoredIndex >= 0) selected = restoredIndex;
                        else if (loadingEntryIndex >= 0 && loadingEntryIndex < displayEntries.Count) selected = loadingEntryIndex;
                        UpdateSelection();
                        message.text = string.Format(errorFormat, ex.Message);
                    }
                }
            }
            finally { if (this != null) SetBusy(false); }
        }
    }
}
