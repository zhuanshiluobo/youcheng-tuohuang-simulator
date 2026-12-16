using System;
using System.Collections.Generic;

namespace YC.AI.Contracts
{
    public enum ScoreValueCertainty
    {
        Confirmed,
        Estimated,
        Approximate,
        Unknown
    }

    [Serializable]
    public sealed class ScoreEntry
    {
        public string SourcePath = string.Empty;
        public int SubjectPlayerId;
        public string Dimension = string.Empty;
        public double Value;
        public bool IsDirectScore;
        public ScoreValueCertainty Certainty = ScoreValueCertainty.Confirmed;
        public string ReplacedSource = string.Empty;
        public string CoverageGap = string.Empty;
        public bool IncludedInTotal = true;
    }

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
        public List<ScoreEntry> Entries = new List<ScoreEntry>();
        public bool IsFrozen;

        public void AddEntry(
            string sourcePath,
            int subjectPlayerId,
            string dimension,
            double value,
            bool isDirectScore = false,
            ScoreValueCertainty certainty = ScoreValueCertainty.Confirmed,
            string replacedSource = "",
            string coverageGap = "",
            bool includedInTotal = true)
        {
            if (IsFrozen)
                throw new InvalidOperationException("ScoreBreakdown 已冻结，禁止在提交选择器后再修改明细。");
            Entries.Add(new ScoreEntry
            {
                SourcePath = sourcePath ?? string.Empty,
                SubjectPlayerId = subjectPlayerId,
                Dimension = dimension ?? string.Empty,
                Value = value,
                IsDirectScore = isDirectScore,
                Certainty = certainty,
                ReplacedSource = replacedSource ?? string.Empty,
                CoverageGap = coverageGap ?? string.Empty,
                IncludedInTotal = includedInTotal
            });
        }

        public double ComputeLegacyTotal()
        {
            return BaseNetValue
                 + ConversionDelta
                 + PriorFallbackValue
                 + LocalSpatialBonus
                 + StyleMatchBonus
                 + StrategicBonus
                 + RelationBonus
                 - ActionOpportunityCost;
        }

        public double ComputeEntriesTotal()
        {
            double sum = 0.0;
            if (Entries != null)
            {
                for (int i = 0; i < Entries.Count; i++)
                {
                    var e = Entries[i];
                    if (e != null && e.IncludedInTotal)
                        sum += e.Value;
                }
            }
            return sum;
        }

        public void Freeze()
        {
            IsFrozen = true;
        }

        public bool ValidateIntegrity(out string error, double tolerance = 1e-5)
        {
            error = string.Empty;
            if (double.IsNaN(FinalScore) || double.IsInfinity(FinalScore))
            {
                error = $"FinalScore 非法: {FinalScore}";
                return false;
            }
            double legacy = ComputeLegacyTotal();
            if (Entries != null && Entries.Count > 0)
            {
                double entriesSum = ComputeEntriesTotal();
                if (Math.Abs(entriesSum - FinalScore) > tolerance)
                {
                    error = $"ScoreBreakdown 明细求和 ({entriesSum:F6}) 与 FinalScore ({FinalScore:F6}) 不一致。";
                    return false;
                }
            }
            else if (Math.Abs(legacy - FinalScore) > tolerance)
            {
                error = $"ScoreBreakdown 分项求和 ({legacy:F6}) 与 FinalScore ({FinalScore:F6}) 不一致。";
                return false;
            }
            return true;
        }
    }

    [Serializable]
    public sealed class CandidateExclusionRecord
    {
        public string CandidateId = string.Empty;
        public string Reason = string.Empty;
    }

    [Serializable]
    public sealed class BotDecisionDiagnostic
    {
        public string ConfigFingerprint = string.Empty;
        public string WindowId = string.Empty;
        public string RootOperationId = string.Empty;
        public string AvailableActionSummary = string.Empty;
        public int AllCandidateCount;
        public int SelectableCandidateCount;
        public List<string> CandidateKeys = new List<string>();
        public List<CandidateExclusionRecord> ExcludedCandidates = new List<CandidateExclusionRecord>();
        public List<string> ConfirmedSteps = new List<string>();
        public AssetDelta PendingCost;
        public Dictionary<int, double> SubjectNetDeltas = new Dictionary<int, double>();
        public List<string> AffectedGoalKeys = new List<string>();
        public string SubmittedCommandId = string.Empty;
        public bool? SubmissionAccepted;
        public string SubmissionError = string.Empty;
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
        public BotDecisionDiagnostic Diagnostic;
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
