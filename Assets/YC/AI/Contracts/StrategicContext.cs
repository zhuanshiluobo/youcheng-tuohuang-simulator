using System;
using System.Collections.Generic;

namespace YC.AI.Contracts
{
    public enum StrategicTriggerNode
    {
        None,
        T0_BeforeEntrepreneur,
        T1_EnterpriseSelectionAndReveal,
        T2_BeforeEntrance,
        T2b_AfterEntrance,
        T3_RoundPrepare,
        T3b_BeforeCover,
        T4_OperatorDispatchReveal,
        T4b_CharacterSetChanged,
        T5_ConditionInvalidated,
        T6_EndgameTransition
    }

    [Serializable]
    public sealed class StrategicValueAdjustment
    {
        public string SourceId = string.Empty;
        public string TargetKey = string.Empty;
        public double Delta;
        public int ValidUntilRound = 8;
        public string InvalidationCondition = string.Empty;
    }

    [Serializable]
    public sealed class StyleDirectionPlan
    {
        public string CityStyleId = string.Empty;
        public int RotationDegrees;
        public List<int> TargetSlots = new List<int>();
        public int MissingFacilityCount;
        public string SwitchCondition = string.Empty;
    }

    [Serializable]
    public sealed class EnterpriseComboEvaluation
    {
        public string EntrepreneurDefinitionId = string.Empty;
        public string EnterpriseDefinitionId = string.Empty;
        public double ExpectedScore;
        public double ScenarioP10;
        public double ScenarioP90;
        public double ScenarioCoverage;
        public List<string> ValuationGaps = new List<string>();
    }

    public enum StrategicRouteStance
    {
        Undecided,
        RedZone,
        Camp
    }

    [Serializable]
    public sealed class EnterpriseFocusPlan
    {
        public string PrimaryEnterpriseDefId = string.Empty;
        public string SecondaryEnterpriseDefId = string.Empty;
        public string OpeningAcceleratorDefId = string.Empty;
        public int AcceleratorTargetLevel;
        public Dictionary<string, double> EnterpriseTrackScores = new Dictionary<string, double>(StringComparer.Ordinal);
        public string SwitchCondition = string.Empty;
    }

    [Serializable]
    public sealed class StrategicContext
    {
        public string StrategyVersion = "yc.strategy.v2";
        public int SeatPlayerId = -1;
        public StrategicTriggerNode LastTriggerNode = StrategicTriggerNode.None;
        public int LastUpdatedRound;
        public int LastUpdatedRevision = -1;
        public bool Dirty;
        public bool EndgameModeActive;
        public StrategicRouteStance RouteStance = StrategicRouteStance.Undecided;
        public double RouteConfidence;
        public string RouteReason = string.Empty;
        public string SelectedEntrepreneurId = string.Empty;
        public List<string> PreferredEnterpriseIds = new List<string>();
        public EnterpriseFocusPlan EnterpriseFocus;
        public List<EnterpriseComboEvaluation> EnterpriseComboScores = new List<EnterpriseComboEvaluation>();
        public StyleDirectionPlan PrimaryStyleDirection;
        public StyleDirectionPlan BackupStyleDirection;
        public Dictionary<string, double> RolePreferences = new Dictionary<string, double>(StringComparer.Ordinal);
        public List<string> SynergyTags = new List<string>();
        public List<StrategicValueAdjustment> ValueAdjustments = new List<StrategicValueAdjustment>();
        public List<string> InvalidationConditions = new List<string>();
    }
}
