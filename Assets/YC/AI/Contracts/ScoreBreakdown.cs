using System;
using System.Collections.Generic;

namespace YC.AI.Contracts
{
    [Serializable]
    public sealed class ScoreBreakdown
    {
        public double BaseNetValue;
        public double ConversionDelta;
        public double LocalSpatialBonus;
        public double StyleMatchBonus;
        public double StrategicBonus;
        public double RelationBonus;
        public double ActionOpportunityCost;
        public double PriorFallbackValue;
        public double FinalScore;
        public double CoverageRatio = 1.0;
        public List<string> Sources = new List<string>();
        public List<string> CoverageGaps = new List<string>();
    }

    [Serializable]
    public sealed class BotDecision
    {
        public string GameId = string.Empty;
        public int PlayerId = -1;
        public int Round;
        public string Phase = string.Empty;
        public int StateRevision;
        public string RequestId = string.Empty;
        public string SelectedCandidateId = string.Empty;
        public string CommandKind = string.Empty;
        public string ProfileVersion = string.Empty;
        public string StrategyVersion = string.Empty;
        public string DifficultyId = string.Empty;
        public string StyleId = string.Empty;
        public ScoreBreakdown Breakdown = new ScoreBreakdown();
        public double SelectionProbability = 1.0;
        public double ElapsedMilliseconds;
        public string FallbackReason = string.Empty;
    }

    [Serializable]
    public sealed class BotEpisodeRecord
    {
        public string GameId = string.Empty;
        public int Seed;
        public int PlayerCount;
        public string RuleModeId = string.Empty;
        public Dictionary<int, string> SeatPolicies = new Dictionary<int, string>();
        public int TotalCommands;
        public int CompletedRounds;
        public Dictionary<int, int> FinalScores = new Dictionary<int, int>();
        public List<int> WinnerPlayerIds = new List<int>();
        public string FaultCode = string.Empty;
        public int FullValuationCount;
        public int PartialValuationCount;
        public int UncoveredValuationCount;
        public int FallbackCount;
        public double ElapsedSeconds;
        public List<BotDecision> Decisions = new List<BotDecision>();
    }
}
