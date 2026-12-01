using System;
using System.Collections.Generic;

namespace YC.AI.Contracts
{
    [Serializable]
    public sealed class CurrentOperationIntent
    {
        public string OperationId = string.Empty;
        public string SourceEffectId = string.Empty;
        public string RequestId = string.Empty;
        public string ActionKind = string.Empty;
        public int StartedRound;
        public int StartedRevision;
        public List<string> SelectedSteps = new List<string>();
        public AssetDelta CommittedCost = new AssetDelta();
        public CandidateEffectSummary ExpectedSummary = new CandidateEffectSummary();
        public List<string> RemainingChoices = new List<string>();
        public bool IsActive => !string.IsNullOrEmpty(OperationId);

        public void Clear()
        {
            OperationId = string.Empty;
            SourceEffectId = string.Empty;
            RequestId = string.Empty;
            ActionKind = string.Empty;
            StartedRound = 0;
            StartedRevision = 0;
            SelectedSteps.Clear();
            CommittedCost = new AssetDelta();
            ExpectedSummary = new CandidateEffectSummary();
            RemainingChoices.Clear();
        }
    }
}
