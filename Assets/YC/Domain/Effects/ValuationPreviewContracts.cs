using System;
using System.Collections.Generic;
using YC.Domain.State;

namespace YC.Domain.Effects
{
    /// <summary>
    /// 结构化估值预览协议（valuationPreview.v1）的纯领域契约：
    /// 允许 Lua 或内容配置为多段 WithContext 续体、RollDice 随机结果或被动修正面声明可选的
    /// 纯查询估值摘要或预期分支，供 AI 第二层与第三层通用分析，替代在 C# 中按卡名/特征词打特判补丁。
    /// </summary>
    public static class ValuationPreviewModes
    {
        public const string Sequence = "sequence";
        public const string BestOf = "best_of";
        public const string WeightedAverage = "weighted_average";
        public const string BestOfRolls = "best_of_rolls";

        public static bool IsValid(string mode)
        {
            if (string.IsNullOrEmpty(mode)) return true;
            return string.Equals(mode, Sequence, StringComparison.Ordinal) ||
                   string.Equals(mode, BestOf, StringComparison.Ordinal) ||
                   string.Equals(mode, WeightedAverage, StringComparison.Ordinal) ||
                   string.Equals(mode, BestOfRolls, StringComparison.Ordinal);
        }

        public static string Normalize(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return Sequence;
            string m = mode.Trim().ToLowerInvariant();
            if (m == Sequence || m == BestOf || m == WeightedAverage || m == BestOfRolls) return m;
            return string.Empty;
        }
    }

    [Serializable]
    public sealed class ValuationPreviewDelta
    {
        public int Originium;
        public int OriginiumShard;
        public int Iron;
        public int PureOriginium;
        public int GoldVoucher;
        public int Score;
        public int PlaceInfluence;
        public int RemoveInfluence;
        public int RemoveOwnInfluence;
        public int DelayedRemoveOwnInfluence;
        public int ReplaceInfluence;
        public int MoveInfluence;
        public int MainAction;
        public int EnterpriseUpgrade;
        public int EnterpriseSpecial;
        public int CoverCharacter;
        public int BuildFacility;

        public ValuationPreviewDelta Clone()
        {
            return new ValuationPreviewDelta
            {
                Originium = Originium,
                OriginiumShard = OriginiumShard,
                Iron = Iron,
                PureOriginium = PureOriginium,
                GoldVoucher = GoldVoucher,
                Score = Score,
                PlaceInfluence = PlaceInfluence,
                RemoveInfluence = RemoveInfluence,
                RemoveOwnInfluence = RemoveOwnInfluence,
                DelayedRemoveOwnInfluence = DelayedRemoveOwnInfluence,
                ReplaceInfluence = ReplaceInfluence,
                MoveInfluence = MoveInfluence,
                MainAction = MainAction,
                EnterpriseUpgrade = EnterpriseUpgrade,
                EnterpriseSpecial = EnterpriseSpecial,
                CoverCharacter = CoverCharacter,
                BuildFacility = BuildFacility
            };
        }
    }

    [Serializable]
    public sealed class ValuationPreviewOpponentImpact
    {
        public int PlayerId;
        public ValuationPreviewDelta Delta = new ValuationPreviewDelta();
        public bool IsUnknownAmount;

        public ValuationPreviewOpponentImpact Clone()
        {
            return new ValuationPreviewOpponentImpact
            {
                PlayerId = PlayerId,
                Delta = Delta != null ? Delta.Clone() : new ValuationPreviewDelta(),
                IsUnknownAmount = IsUnknownAmount
            };
        }
    }

    [Serializable]
    public sealed class ValuationPreviewSummary
    {
        public ValuationPreviewDelta Delta = new ValuationPreviewDelta();
        public double MechanismBonus;
        public bool IsExchange;
        public bool IsOptional;
        public bool IncludesWholeActionBudget;
        public bool ConsumesMainAction;
        public int ExtraActionCount;
        public List<ValuationPreviewOpponentImpact> OpponentImpacts = new List<ValuationPreviewOpponentImpact>();

        public ValuationPreviewSummary Clone()
        {
            var copy = new ValuationPreviewSummary
            {
                Delta = Delta != null ? Delta.Clone() : new ValuationPreviewDelta(),
                MechanismBonus = MechanismBonus,
                IsExchange = IsExchange,
                IsOptional = IsOptional,
                IncludesWholeActionBudget = IncludesWholeActionBudget,
                ConsumesMainAction = ConsumesMainAction,
                ExtraActionCount = ExtraActionCount,
                OpponentImpacts = new List<ValuationPreviewOpponentImpact>()
            };
            if (OpponentImpacts != null)
            {
                for (int i = 0; i < OpponentImpacts.Count; i++)
                {
                    if (OpponentImpacts[i] != null) copy.OpponentImpacts.Add(OpponentImpacts[i].Clone());
                }
            }
            return copy;
        }
    }

    [Serializable]
    public sealed class ValuationPreviewNode
    {
        public const int CurrentProtocolVersion = 1;
        public const int MaxDepth = 8;
        public const int MaxBranchesPerNode = 32;
        public const int MaxRolls = 12;

        public int ProtocolVersion = CurrentProtocolVersion;
        public string Id = string.Empty;
        public string Mode = ValuationPreviewModes.Sequence;
        public double Weight = 1.0;
        public int Rolls = 1;
        public bool Optional;
        public List<EffectSpec> Effects = new List<EffectSpec>();
        public ValuationPreviewSummary Summary;
        public List<ValuationPreviewNode> Branches = new List<ValuationPreviewNode>();

        public bool TryValidate(out string reason, int depth = 0)
        {
            reason = string.Empty;
            if (depth > MaxDepth)
            {
                reason = "valuation_preview_depth_exceeded";
                return false;
            }
            if (depth == 0 && ProtocolVersion != CurrentProtocolVersion)
            {
                reason = "valuation_preview_protocol_version_unsupported";
                return false;
            }
            string normMode = ValuationPreviewModes.Normalize(Mode);
            if (string.IsNullOrEmpty(normMode))
            {
                reason = "valuation_preview_mode_invalid:" + Mode;
                return false;
            }
            if (double.IsNaN(Weight) || double.IsInfinity(Weight) || Weight <= 0.0)
            {
                reason = "valuation_preview_weight_invalid";
                return false;
            }
            if (Rolls < 1 || Rolls > MaxRolls)
            {
                reason = "valuation_preview_rolls_invalid";
                return false;
            }
            if (Summary != null)
            {
                if (double.IsNaN(Summary.MechanismBonus) || double.IsInfinity(Summary.MechanismBonus))
                {
                    reason = "valuation_preview_bonus_invalid";
                    return false;
                }
                if (Summary.OpponentImpacts != null)
                {
                    if (Summary.OpponentImpacts.Count > 8)
                    {
                        reason = "valuation_preview_opponent_impacts_limit_exceeded";
                        return false;
                    }
                    for (int i = 0; i < Summary.OpponentImpacts.Count; i++)
                    {
                        var imp = Summary.OpponentImpacts[i];
                        if (imp == null || imp.PlayerId < 0)
                        {
                            reason = "valuation_preview_opponent_impact_invalid";
                            return false;
                        }
                    }
                }
            }
            bool hasEffects = Effects != null && Effects.Count > 0;
            bool hasBranches = Branches != null && Branches.Count > 0;
            if (Summary == null && !hasEffects && !hasBranches)
            {
                reason = "valuation_preview_empty_node";
                return false;
            }
            if (Branches != null)
            {
                if (Branches.Count > MaxBranchesPerNode)
                {
                    reason = "valuation_preview_branch_limit_exceeded";
                    return false;
                }
                for (int i = 0; i < Branches.Count; i++)
                {
                    var br = Branches[i];
                    if (br == null)
                    {
                        reason = "valuation_preview_branch_null";
                        return false;
                    }
                    if (!br.TryValidate(out reason, depth + 1)) return false;
                }
            }
            return true;
        }
    }

    public sealed class ValuationPreviewQueryContext
    {
        public GameState State;
        public int PlayerId;
        public string TargetId = string.Empty;
        public string SourceItemId = string.Empty;
        public string ActiveFaceId = string.Empty;
        public EffectSpec TriggerSpec;
        public NormalizedValue ContinuationContext;
    }

    public delegate bool ValuationPreviewProvider(ValuationPreviewQueryContext context, out ValuationPreviewNode preview);
}
