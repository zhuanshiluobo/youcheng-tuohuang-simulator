using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using YC.AI.Contracts;

namespace YC.AI.Policies
{
    /// <summary>
    /// 合法随机基线：使用独立随机源（不碰游戏 RNG），按候选类别分层均匀抽样，
    /// 避免某个动作仅因目标数量更多（如放置影响力有几十个空位）而被额外偏爱。
    /// </summary>
    public sealed class RandomBaselinePolicy : IBotPolicy
    {
        public string PolicyId => "random_baseline";
        public string Version => "1.0.0";

        public BotDecision SelectDecision(
            BotObservation observation,
            IReadOnlyList<BotCandidate> candidates,
            StrategicContext strategicContext,
            InteractionLedger ledger,
            CurrentOperationIntent operationIntent,
            Random botRandom)
        {
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            if (candidates == null || candidates.Count == 0) return null;

            var sw = Stopwatch.StartNew();
            var rng = botRandom ?? new Random();

            // 必答请求与收集阶段通常只需避免不必要的纯取消死循环
            var preferredPool = candidates.Where(c => !string.Equals(c.Category, "route_select.cancel", StringComparison.Ordinal)).ToList();
            if (preferredPool.Count == 0) preferredPool = candidates.ToList();

            var groups = preferredPool.GroupBy(c => c.Category ?? string.Empty, StringComparer.Ordinal).ToList();
            var chosenGroup = groups[rng.Next(groups.Count)].ToList();
            var chosen = chosenGroup[rng.Next(chosenGroup.Count)];
            double prob = (1.0 / groups.Count) * (1.0 / chosenGroup.Count);

            sw.Stop();
            return new BotDecision
            {
                GameId = observation.GameId,
                PlayerId = observation.SeatPlayerId,
                Round = observation.Round,
                Phase = observation.Phase.ToString(),
                StateRevision = observation.StateRevision,
                RequestId = chosen.RequestId,
                SelectedCandidateId = chosen.CandidateId,
                CommandKind = chosen.CommandKind.ToString(),
                ProfileVersion = "none",
                StrategyVersion = "none",
                DifficultyId = PolicyId,
                StyleId = "neutral",
                Breakdown = new ScoreBreakdown
                {
                    CoverageRatio = chosen.CoverageLevel == ValuationCoverageLevel.Full ? 1.0 :
                        chosen.CoverageLevel == ValuationCoverageLevel.Partial ? 0.5 : 0.0,
                    CoverageGaps = new List<string>(chosen.CoverageGaps)
                },
                SelectionProbability = prob,
                ElapsedMilliseconds = sw.Elapsed.TotalMilliseconds
            };
        }
    }
}
