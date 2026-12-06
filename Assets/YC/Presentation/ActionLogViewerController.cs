using System;
using System.Collections.Generic;
using YC.Domain.State;
using UnityEngine;
using UnityEngine.UI;

namespace YC.Presentation
{
    public sealed class ActionLogViewerController : MonoBehaviour
    {
        private const float RowHeight = 58f;

        [SerializeField] private ActionLogViewerView view;
        private Func<GameState> stateProvider;
        private bool initialized;
        private bool isOpen;

        public bool IsOpen => isOpen;

        public bool OwnsPage(GameObject page) => view != null && view.OverlayObject == page;

        private void Awake()
        {
            TryInitialize();
        }

        public void Configure(Func<GameState> provider)
        {
            stateProvider = provider;
        }

        public void Open()
        {
            if (!TryInitialize())
            {
                return;
            }

            GameplayHudFrame.Active?.SuspendEffectForInformation();
            GameplayHudFrame.Active?.ConstrainExternalPage(view.OverlayObject.transform as RectTransform);
            Refresh();
            view.OverlayObject.SetActive(true);
            GameplayHudFrame.Active?.ShowPage(view.OverlayObject, false);
            isOpen = true;
        }

        public void Close()
        {
            if (initialized)
            {
                view.OverlayObject.SetActive(false);
                GameplayHudFrame.Active?.HidePage(view.OverlayObject);
            }

            isOpen = false;
        }

        public void Refresh()
        {
            if (!TryInitialize())
            {
                return;
            }

            ClearRows();

            var entries = BuildDisplayEntries(stateProvider == null ? null : stateProvider());
            if (entries.Count == 0)
            {
                CreateRow("暂无成功行动记录", UiTheme.LabelText, 68f);
                return;
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                CreateRow(entry.PlayerLabel + " " + entry.Message, entry.PlayerColor, RowHeight);
            }
        }

        public static List<ActionLogDisplayEntry> BuildDisplayEntries(GameState state)
        {
            var result = new List<ActionLogDisplayEntry>();
            if (state == null || state.Logs == null)
            {
                return result;
            }

            for (var i = 0; i < state.Logs.Count; i++)
            {
                var log = state.Logs[i];
                if (log == null)
                {
                    continue;
                }

                if (string.Equals(log.Kind, GameLogKinds.EndAction, StringComparison.Ordinal) ||
                    string.Equals(log.Kind, GameLogKinds.CharacterCover, StringComparison.Ordinal))
                {
                    continue;
                }

                string message;
                if (!TryPrepareDisplayMessage(log.Message, out message))
                {
                    continue;
                }

                var player = state.FindPlayer(log.PlayerId);
                result.Add(new ActionLogDisplayEntry
                {
                    Sequence = log.Sequence,
                    PlayerId = log.PlayerId,
                    PlayerLabel = YC.Domain.Presentation.PlayerDisplayNameResolver.Resolve(player, log.PlayerId),
                    PlayerColor = player == null ? UiTheme.ValueText : UiTheme.GetPlayerColor(player.Color, 1f),
                    Message = message
                });
            }

            result.Sort((left, right) => left.Sequence.CompareTo(right.Sequence));
            return result;
        }

        private bool TryInitialize()
        {
            if (initialized)
            {
                return true;
            }

            var reason = "View 未绑定。";
            if (view == null || !view.TryValidateConfiguration(out reason))
            {
                Debug.LogError(
                    "ActionLogViewerController 缺少完整编辑器 View 引用：" +
                    reason,
                    this);
                enabled = false;
                return false;
            }

            BindButton(view.OverlayCloseButton, Close);
            BindButton(view.CloseButton, Close);
            view.RowTemplate.gameObject.SetActive(false);
            view.OverlayObject.SetActive(false);
            initialized = true;
            return true;
        }

        private void CreateRow(string value, Color accent, float height)
        {
            // 动态边界：日志条目仅实例化编辑器行模板并绑定文本/颜色/高度。
            var row = Instantiate(view.RowTemplate, view.ContentTransform, false);
            row.gameObject.name = "Action Log Row";
            row.gameObject.SetActive(true);
            row.Bind(value, accent, height);
        }

        private static void BindButton(Button button, UnityEngine.Events.UnityAction action)
        {
            button.onClick.RemoveAllListeners();
            button.onClick.AddListener(action);
        }

        public static bool TryPrepareDisplayMessage(string source, out string message)
        {
            message = (source ?? string.Empty).Trim();
            if (message.Length == 0 ||
                message.IndexOf("ended their action", StringComparison.OrdinalIgnoreCase) >= 0 ||
                message.IndexOf("began exploring", StringComparison.OrdinalIgnoreCase) >= 0 ||
                message.Contains("已盖放角色牌") ||
                message.Contains("盖放了角色牌"))
            {
                message = string.Empty;
                return false;
            }

            var action = StripEnglishPlayerPrefix(message);
            if (action != message)
            {
                message = LocalizeLegacyEnglishAction(action);
                return !string.IsNullOrEmpty(message);
            }

            action = StripChinesePlayerPrefix(message);
            if (action != message)
            {
                const string characterPrefix = "的角色牌";
                if (action.StartsWith(characterPrefix, StringComparison.Ordinal) &&
                    action.Contains("完成全部结算"))
                {
                    var completedIndex = action.IndexOf("已完成", StringComparison.Ordinal);
                    var cardText = completedIndex < 0
                        ? action.Substring(characterPrefix.Length)
                        : action.Substring(characterPrefix.Length, completedIndex - characterPrefix.Length);
                    message = "发动了角色牌" + cardText.Trim() + "，已完成全部结算。";
                }
                else
                {
                    message = action;
                }
            }

            return true;
        }

        private static string LocalizeLegacyEnglishAction(string action)
        {
            action = action.Trim();
            if (action.Equals("ended their action.", StringComparison.OrdinalIgnoreCase) ||
                action.StartsWith("began exploring ", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            if (action.StartsWith("built ", StringComparison.OrdinalIgnoreCase))
            {
                return "建设了设施卡“" + TrimPeriod(action.Substring("built ".Length)) + "”。";
            }

            if (action.StartsWith("deployed influence to ", StringComparison.OrdinalIgnoreCase))
            {
                return "在位置 " + TrimPeriod(action.Substring("deployed influence to ".Length)) + " 部署了 1 个影响力。";
            }

            if (action.StartsWith("dispatched influence ", StringComparison.OrdinalIgnoreCase))
            {
                var countText = TrimPeriod(action.Substring("dispatched influence ".Length));
                countText = countText.Replace(" time(s)", string.Empty);
                return "调度了 " + countText + " 次影响力。";
            }

            if (action.StartsWith("explored ", StringComparison.OrdinalIgnoreCase))
            {
                return "探索了地点 " + TrimPeriod(action.Substring("explored ".Length)) + "。";
            }

            if (action.StartsWith("moved city to ", StringComparison.OrdinalIgnoreCase))
            {
                return "将移动城市移动至地点 " + TrimPeriod(action.Substring("moved city to ".Length)) + "。";
            }

            if (action.StartsWith("resolved exploration event ", StringComparison.OrdinalIgnoreCase))
            {
                return "结算了探索事件“" + TrimPeriod(action.Substring("resolved exploration event ".Length)) + "”。";
            }

            if (action.StartsWith("resolved move city event ", StringComparison.OrdinalIgnoreCase))
            {
                return "结算了移动事件“" + TrimPeriod(action.Substring("resolved move city event ".Length)) + "”。";
            }

            if (action.Equals("collected resources.", StringComparison.OrdinalIgnoreCase))
            {
                return "完成了资源采集。";
            }

            if (action.StartsWith("was chosen as the start player", StringComparison.OrdinalIgnoreCase))
            {
                return "被选为起始玩家，入场阶段开始。";
            }

            if (action.StartsWith("placed their initial city at ", StringComparison.OrdinalIgnoreCase))
            {
                return "将初始移动城市放置在地点 " + TrimPeriod(action.Substring("placed their initial city at ".Length)) + "。";
            }

            if (action.StartsWith("resolved entrance event ", StringComparison.OrdinalIgnoreCase))
            {
                var eventText = TrimPeriod(action.Substring("resolved entrance event ".Length));
                var optionIndex = eventText.IndexOf(" with option ", StringComparison.OrdinalIgnoreCase);
                if (optionIndex >= 0)
                {
                    eventText = eventText.Substring(0, optionIndex);
                }

                return "结算了入场事件“" + eventText + "”。";
            }

            return action;
        }

        private static string StripEnglishPlayerPrefix(string value)
        {
            const string prefix = "Player ";
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }

            var separator = value.IndexOf(' ', prefix.Length);
            return separator < 0 ? value : value.Substring(separator + 1);
        }

        private static string StripChinesePlayerPrefix(string value)
        {
            const string prefix = "玩家 ";
            if (!value.StartsWith(prefix, StringComparison.Ordinal))
            {
                return value;
            }

            var separator = value.IndexOf(' ', prefix.Length);
            return separator < 0 ? value : value.Substring(separator + 1);
        }

        private static string TrimPeriod(string value)
        {
            return value.Trim().TrimEnd('.');
        }

        private void ClearRows()
        {
            for (var i = view.ContentTransform.childCount - 1; i >= 0; i--)
            {
                var child = view.ContentTransform.GetChild(i).gameObject;
                if (child == view.RowTemplate.gameObject)
                {
                    continue;
                }

                if (UnityEngine.Application.isPlaying)
                {
                    Destroy(child);
                }
                else
                {
                    DestroyImmediate(child);
                }
            }
        }
    }

    public sealed class ActionLogDisplayEntry
    {
        public int Sequence;
        public int PlayerId;
        public string PlayerLabel = string.Empty;
        public Color PlayerColor = Color.white;
        public string Message = string.Empty;
    }
}
