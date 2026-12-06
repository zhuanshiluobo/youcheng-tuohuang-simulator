using System.Collections.Generic;
using UnityEngine;
using YC.Application.Sessions;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Presentation
{
    public sealed class FinalScoreController : MonoBehaviour
    {
        [SerializeField] private string startSceneName = "StartScene";
        [SerializeField] private string specialScoreLabel = "特殊计分";
        [SerializeField] private FinalScoreView view;

        private bool initialized;
        private bool gameOverDialogShown;
        private GameObject finalScoreSummaryView;
        private GameObject finalScoreDetailsView;
        private UnityEngine.UI.Text finalScoreDetailsButtonLabel;
        private readonly Dictionary<int, FinalScoreChartView> finalScoreDetailCharts =
            new Dictionary<int, FinalScoreChartView>();
        private readonly Dictionary<int, FinalScoreDetailPlayerRowView> finalScoreDetailSelectorRows =
            new Dictionary<int, FinalScoreDetailPlayerRowView>();

        public bool IsConfigured { get; private set; }
        public bool IsFinalScoreDetailsOpen { get; private set; }
        public int SelectedFinalScorePlayerId { get; private set; } = -1;

        private void Awake()
        {
            TryInitialize();
        }

        private bool TryInitialize()
        {
            if (initialized)
            {
                return IsConfigured;
            }

            initialized = true;
            var reason = string.Empty;
            if (view == null || !view.TryValidateConfiguration(out reason))
            {
                Debug.LogError("[FinalScoreController] 配置无效：" +
                               (view == null ? "缺少 FinalScoreView 引用。" : reason), this);
                enabled = false;
                return false;
            }

            IsConfigured = true;
            finalScoreSummaryView = view.FinalScoreSummaryView;
            finalScoreDetailsView = view.FinalScoreDetailsView;
            finalScoreDetailsButtonLabel = view.FinalScoreDetailsButtonLabel;

            view.FinalScoreDetailsButton.onClick.AddListener(ToggleFinalScoreDetails);
            view.ReturnStartButton.onClick.AddListener(ReturnToStartScene);

            view.GameOverOverlay.SetActive(false);
            finalScoreSummaryView.SetActive(true);
            finalScoreDetailsView.SetActive(false);
            view.FinalScoreMessage.SetActive(false);
            return true;
        }



        public void RefreshFromState(GameState state)
        {
            // Scene root Awake order is undefined. The tabletop controller can request its first
            // refresh before this component receives Awake, so initialization must be idempotent
            // and available on demand instead of relying on sibling object ordering.
            if (!TryInitialize())
            {
                return;
            }

            if (state == null)
            {
                Debug.LogError("[FinalScoreController] 无法刷新：GameState 为空。", this);
                return;
            }


            if (RoundTrackRule.GetRoundIndex(state) >= RoundTrackRule.FinalIndex && state.FinalScoring?.IsResolved == true)
            {
                ShowGameOverDialog(state);
            }
        }

        public void ReturnToStartScene()
        {
            GameLaunchContext.ReturnToStartScene(startSceneName);
        }




        private void ShowGameOverDialog(GameState state)
        {
            if (gameOverDialogShown)
            {
                return;
            }

            gameOverDialogShown = true;
            GameplayHudFrame.Active?.ClearRequest();
            view.GameOverOverlay.SetActive(true);
            GameplayHudFrame.Active?.ConstrainExternalPage(view.GameOverOverlay.transform as RectTransform);
            GameplayHudFrame.Active?.ShowPage(view.GameOverOverlay, false);
            // Canvas须在实际激活后设置overrideSorting；隐藏页的原生setter不能可靠保留该标志。
            view.PrepareGameOverPage();
            PopulateFinalScoreboard(state);
        }

        private void PopulateFinalScoreboard(GameState state)
        {
            ClearFinalScoreDynamics();
            finalScoreSummaryView.SetActive(true);
            finalScoreDetailsView.SetActive(false);
            IsFinalScoreDetailsOpen = false;

            if (state.FinalScoring == null || !state.FinalScoring.IsResolved)
            {
                SelectedFinalScorePlayerId = -1;
                view.WinnerText.text = "胜者：待定";
                view.TiebreakText.text = string.Empty;
                view.FinalScoreMessageText.text = "最终计分尚未生成。";
                view.FinalScoreMessage.SetActive(true);
                view.FinalScoreDetailsButton.interactable = false;
                UpdateFinalScoreDetailsEntryLabel();
                return;
            }

            view.FinalScoreMessage.SetActive(false);
            var orderedScores = BuildOrderedFinalScores(state.FinalScoring.PlayerScores);
            SelectedFinalScorePlayerId = ResolveDefaultDetailsPlayerId(state.FinalScoring, orderedScores);
            view.WinnerText.text = "胜者：" + FormatWinnerIds(state, state.FinalScoring.WinnerPlayerIds);
            view.TiebreakText.text = string.IsNullOrEmpty(state.FinalScoring.TiebreakSummary)
                ? "同分时依次比较剩余金券、至纯源石。"
                : state.FinalScoring.TiebreakSummary;
            view.FinalScoreDetailsButton.interactable = SelectedFinalScorePlayerId >= 0;

            for (var i = 0; i < orderedScores.Count; i++)
            {
                var score = orderedScores[i];
                var player = state.FindPlayer(score.PlayerId);
                var playerName = YC.Domain.Presentation.PlayerDisplayNameResolver.Resolve(player, score.PlayerId);
                var playerColor = player == null ? Color.white : UiTheme.GetPlayerColor(player.Color, 1f);
                var isWinner = state.FinalScoring.WinnerPlayerIds.Contains(score.PlayerId);

                var rankingRow = Instantiate(view.RankingRowTemplate, view.RankingRowsContainer);
                rankingRow.gameObject.SetActive(true);
                rankingRow.Bind(
                    score.PlayerId,
                    playerName,
                    playerColor,
                    score.BaseScore + score.FacilityScore + score.CityStyleScore + score.SpecialScore,
                    score.RegionScore,
                    score.ResourceScore,
                    score.TotalScore,
                    isWinner,
                    i,
                    ShowFinalScoreDetailsForPlayer);

                var selectorRow = Instantiate(view.DetailPlayerRowTemplate, view.DetailPlayerRowsContainer);
                selectorRow.gameObject.SetActive(true);
                selectorRow.Bind(
                    score.PlayerId,
                    playerName,
                    playerColor,
                    playerId => SelectFinalScoreDetailsPlayer(playerId));
                finalScoreDetailSelectorRows[score.PlayerId] = selectorRow;

                var chart = Instantiate(view.ScoreChartTemplate, view.DetailChartsContainer);
                chart.gameObject.SetActive(true);
                chart.Bind(score.PlayerId, playerName, playerColor, BuildFormula(score));
                PopulateScoreBars(chart.BarsContainer, score);
                finalScoreDetailCharts[score.PlayerId] = chart;
            }

            ApplyFinalScoreDetailsSelection();
            UpdateFinalScoreDetailsEntryLabel();
        }

        private void PopulateScoreBars(RectTransform parent, FinalPlayerScoreState score)
        {
            var maxMagnitude = Mathf.Max(
                1,
                Mathf.Abs(score.BaseScore),
                Mathf.Abs(score.FacilityScore),
                Mathf.Abs(score.CityStyleScore),
                Mathf.Abs(score.SpecialScore),
                Mathf.Abs(score.RegionScore),
                Mathf.Abs(score.ResourceScore),
                Mathf.Abs(score.TotalScore));

            AddScoreBar(parent, "Special", specialScoreLabel, score.SpecialScore, maxMagnitude, view.ScoreBarTemplate.TemplateFillColor);
            AddScoreBar(parent, "Base", "基础分", score.BaseScore, maxMagnitude, new Color(0.62f, 0.43f, 0.21f, 1f));
            AddScoreBar(parent, "Facility", "设施分", score.FacilityScore, maxMagnitude, new Color(0.28f, 0.58f, 0.66f, 1f));
            AddScoreBar(parent, "CityStyle", "城市样式分", score.CityStyleScore, maxMagnitude, new Color(0.75f, 0.47f, 0.2f, 1f));
            AddScoreBar(parent, "Region", "区控分", score.RegionScore, maxMagnitude, new Color(0.32f, 0.62f, 0.38f, 1f));
            AddScoreBar(parent, "Resource", "资源分", score.ResourceScore, maxMagnitude, new Color(0.55f, 0.43f, 0.72f, 1f));
            AddScoreBar(parent, "Total", "总分", score.TotalScore, maxMagnitude, new Color(0.84f, 0.66f, 0.27f, 1f));
        }

        private void AddScoreBar(
            RectTransform parent,
            string scoreKey,
            string label,
            int value,
            int maxMagnitude,
            Color fillColor)
        {
            var bar = Instantiate(view.ScoreBarTemplate, parent);
            bar.gameObject.SetActive(true);
            bar.Bind(scoreKey, label, value, maxMagnitude, fillColor);
        }

        private void ClearFinalScoreDynamics()
        {
            ClearDynamicChildren(view.RankingRowsContainer);
            ClearDynamicChildren(view.DetailPlayerRowsContainer);
            ClearDynamicChildren(view.DetailChartsContainer);
            finalScoreDetailCharts.Clear();
            finalScoreDetailSelectorRows.Clear();
        }

        private static void ClearDynamicChildren(RectTransform parent)
        {
            for (var i = parent.childCount - 1; i >= 0; i--)
            {
                var child = parent.GetChild(i).gameObject;
                child.SetActive(false);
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

        public void ToggleFinalScoreDetails()
        {
            if (IsFinalScoreDetailsOpen)
            {
                CloseFinalScoreDetails();
                return;
            }

            OpenFinalScoreDetails();
        }

        public void OpenFinalScoreDetails()
        {
            if (!IsConfigured || SelectedFinalScorePlayerId < 0)
            {
                return;
            }

            finalScoreSummaryView.SetActive(false);
            finalScoreDetailsView.SetActive(true);
            IsFinalScoreDetailsOpen = true;
            UpdateFinalScoreDetailsEntryLabel();
        }

        public void CloseFinalScoreDetails()
        {
            if (!IsConfigured)
            {
                return;
            }

            finalScoreDetailsView.SetActive(false);
            finalScoreSummaryView.SetActive(true);
            IsFinalScoreDetailsOpen = false;
            UpdateFinalScoreDetailsEntryLabel();
        }

        public void ShowFinalScoreDetailsForPlayer(int playerId)
        {
            if (SelectFinalScoreDetailsPlayer(playerId))
            {
                OpenFinalScoreDetails();
            }
        }

        public bool SelectFinalScoreDetailsPlayer(int playerId)
        {
            if (!finalScoreDetailCharts.ContainsKey(playerId))
            {
                return false;
            }

            SelectedFinalScorePlayerId = playerId;
            ApplyFinalScoreDetailsSelection();
            return true;
        }

        private void ApplyFinalScoreDetailsSelection()
        {
            foreach (var pair in finalScoreDetailCharts)
            {
                pair.Value.gameObject.SetActive(pair.Key == SelectedFinalScorePlayerId);
            }

            foreach (var pair in finalScoreDetailSelectorRows)
            {
                pair.Value.SetSelected(pair.Key == SelectedFinalScorePlayerId);
            }
        }

        private void UpdateFinalScoreDetailsEntryLabel()
        {
            finalScoreDetailsButtonLabel.text = IsFinalScoreDetailsOpen ? "<  收起" : "详情  >";
        }



        private string BuildFormula(FinalPlayerScoreState score)
        {
            return "计分公式：基础分 " + score.BaseScore +
                   " + 设施分 " + score.FacilityScore +
                   " + 城市样式分 " + score.CityStyleScore +
                   " + " + specialScoreLabel + " " + score.SpecialScore +
                   " + 区控分 " + score.RegionScore +
                   " + 资源分 " + score.ResourceScore +
                   " = 总分 " + score.TotalScore;
        }

        private static int ResolveDefaultDetailsPlayerId(
            FinalScoringState scoring,
            List<FinalPlayerScoreState> orderedScores)
        {
            if (orderedScores == null || orderedScores.Count == 0)
            {
                return -1;
            }

            if (scoring != null && scoring.WinnerPlayerIds != null)
            {
                for (var i = 0; i < orderedScores.Count; i++)
                {
                    if (scoring.WinnerPlayerIds.Contains(orderedScores[i].PlayerId))
                    {
                        return orderedScores[i].PlayerId;
                    }
                }
            }

            return orderedScores[0].PlayerId;
        }

        private static List<FinalPlayerScoreState> BuildOrderedFinalScores(List<FinalPlayerScoreState> scores)
        {
            var ordered = scores == null
                ? new List<FinalPlayerScoreState>()
                : new List<FinalPlayerScoreState>(scores);
            ordered.Sort((left, right) =>
            {
                var comparison = right.TotalScore.CompareTo(left.TotalScore);
                if (comparison != 0)
                {
                    return comparison;
                }

                comparison = right.GoldVoucherTiebreaker.CompareTo(left.GoldVoucherTiebreaker);
                if (comparison != 0)
                {
                    return comparison;
                }

                comparison = right.PureOriginiumTiebreaker.CompareTo(left.PureOriginiumTiebreaker);
                return comparison != 0 ? comparison : left.PlayerId.CompareTo(right.PlayerId);
            });
            return ordered;
        }

        private static string FormatWinnerIds(GameState state, List<int> winnerPlayerIds)
        {
            if (winnerPlayerIds == null || winnerPlayerIds.Count == 0)
            {
                return "无";
            }

            var result = string.Empty;
            for (var i = 0; i < winnerPlayerIds.Count; i++)
            {
                if (i > 0)
                {
                    result += "、";
                }

                var winnerId = winnerPlayerIds[i];
                result += YC.Domain.Presentation.PlayerDisplayNameResolver.Resolve(state?.FindPlayer(winnerId), winnerId);
            }

            return result;
        }
    }
}
