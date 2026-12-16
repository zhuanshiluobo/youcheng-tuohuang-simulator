using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using YC.AI.Contracts;

namespace YC.AI.Diagnostics
{
    public enum BotDecisionDivergenceKind
    {
        None,
        ConfigOrInputMismatch,
        CandidateMissingOrPruned,
        CostOrSemanticsMismatch,
        StrategyNotUpdatedOrGoalMismatch,
        ScoreOrSelectionMismatch,
        SubmissionFailure
    }

    [Serializable]
    public sealed class BotDecisionDivergence
    {
        public int StepIndex;
        public int PlayerId;
        public int Round;
        public string Phase = string.Empty;
        public int StateRevision;
        public string RequestId = string.Empty;
        public BotDecisionDivergenceKind Kind = BotDecisionDivergenceKind.None;
        public string Detail = string.Empty;
        public string BaselineSelectedId = string.Empty;
        public string CandidateSelectedId = string.Empty;
        public double BaselineScore;
        public double CandidateScore;
    }

    [Serializable]
    public sealed class BotTraceDiffReport
    {
        public int ComparedSteps;
        public int TotalDivergences;
        public BotDecisionDivergence FirstDivergence;
        public Dictionary<string, int> CountsByKind = new Dictionary<string, int>(StringComparer.Ordinal);
        public List<BotDecisionDivergence> Divergences = new List<BotDecisionDivergence>();
    }

    /// <summary>
    /// 决策轨迹记录器：记录决策拆分、配置指纹与估值覆盖诊断，支持导出 JSONL 及五步首次分歧比较。
    /// </summary>
    public sealed class BotTraceRecorder
    {
        private readonly List<BotDecision> decisions = new List<BotDecision>();
        public IReadOnlyList<BotDecision> Decisions => decisions;

        public void Record(BotDecision decision)
        {
            if (decision != null) decisions.Add(decision);
        }

        public void Clear() => decisions.Clear();

        public void WriteJsonLines(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentNullException(nameof(filePath));
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var writer = new StreamWriter(filePath, false, new UTF8Encoding(false));
            foreach (var d in decisions)
            {
                writer.WriteLine(JsonConvert.SerializeObject(d, Formatting.None));
            }
        }

        public static List<BotDecision> ReadJsonLines(string filePath)
        {
            var list = new List<BotDecision>();
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return list;
            foreach (string line in File.ReadLines(filePath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var d = JsonConvert.DeserializeObject<BotDecision>(line);
                if (d != null) list.Add(d);
            }
            return list;
        }

        /// <summary>
        /// 按固定五步顺序比较两条轨迹，定位首个分歧并归类为配置差异、候选缺失、语义/成本差异、策略/目标差异、评分选择差异或提交失败。
        /// </summary>
        public static BotTraceDiffReport CompareTraces(
            IReadOnlyList<BotDecision> baseline,
            IReadOnlyList<BotDecision> candidate,
            double scoreTolerance = 1e-5)
        {
            var report = new BotTraceDiffReport();
            int n = Math.Min(baseline?.Count ?? 0, candidate?.Count ?? 0);
            report.ComparedSteps = n;

            for (int i = 0; i < n; i++)
            {
                var a = baseline[i];
                var b = candidate[i];
                var div = CompareStep(i, a, b, scoreTolerance);
                if (div != null && div.Kind != BotDecisionDivergenceKind.None)
                {
                    report.Divergences.Add(div);
                    report.TotalDivergences++;
                    string k = div.Kind.ToString();
                    report.CountsByKind[k] = report.CountsByKind.TryGetValue(k, out int prev) ? prev + 1 : 1;
                    if (report.FirstDivergence == null)
                        report.FirstDivergence = div;
                }
            }
            return report;
        }

        public static BotDecisionDivergence CompareStep(
            int stepIndex,
            BotDecision baseline,
            BotDecision candidate,
            double scoreTolerance = 1e-5)
        {
            if (baseline == null || candidate == null) return null;

            BotDecisionDivergence Make(BotDecisionDivergenceKind kind, string detail) => new BotDecisionDivergence
            {
                StepIndex = stepIndex,
                PlayerId = baseline.PlayerId,
                Round = baseline.Round,
                Phase = baseline.Phase ?? string.Empty,
                StateRevision = baseline.StateRevision,
                RequestId = baseline.RequestId ?? string.Empty,
                Kind = kind,
                Detail = detail,
                BaselineSelectedId = baseline.SelectedCandidateId ?? string.Empty,
                CandidateSelectedId = candidate.SelectedCandidateId ?? string.Empty,
                BaselineScore = baseline.Breakdown?.FinalScore ?? 0.0,
                CandidateScore = candidate.Breakdown?.FinalScore ?? 0.0
            };

            var da = baseline.Diagnostic;
            var db = candidate.Diagnostic;

            // 1. 输入与加载后的参数是否相同
            if (baseline.PlayerId != candidate.PlayerId ||
                baseline.Round != candidate.Round ||
                !string.Equals(baseline.Phase, candidate.Phase, StringComparison.Ordinal) ||
                baseline.StateRevision != candidate.StateRevision ||
                !string.Equals(baseline.RequestId ?? string.Empty, candidate.RequestId ?? string.Empty, StringComparison.Ordinal))
            {
                return Make(BotDecisionDivergenceKind.ConfigOrInputMismatch,
                    $"输入窗口不一致: base=(P{baseline.PlayerId},R{baseline.Round},{baseline.Phase},rev={baseline.StateRevision},req={baseline.RequestId}) vs cand=(P{candidate.PlayerId},R{candidate.Round},{candidate.Phase},rev={candidate.StateRevision},req={candidate.RequestId})");
            }
            if (da != null && db != null &&
                !string.IsNullOrEmpty(da.ConfigFingerprint) &&
                !string.IsNullOrEmpty(db.ConfigFingerprint) &&
                !string.Equals(da.ConfigFingerprint, db.ConfigFingerprint, StringComparison.Ordinal))
            {
                return Make(BotDecisionDivergenceKind.ConfigOrInputMismatch,
                    $"生效配置指纹不同: base={da.ConfigFingerprint} vs cand={db.ConfigFingerprint}");
            }

            // 2. 同一合法答案是否都生成，是否因退避或预算退出
            if (da != null && db != null && da.CandidateKeys != null && db.CandidateKeys != null &&
                (da.CandidateKeys.Count > 0 || db.CandidateKeys.Count > 0))
            {
                var setA = new HashSet<string>(da.CandidateKeys, StringComparer.Ordinal);
                var setB = new HashSet<string>(db.CandidateKeys, StringComparer.Ordinal);
                if (!setA.SetEquals(setB))
                {
                    var onlyA = setA.Except(setB).Take(3).ToArray();
                    var onlyB = setB.Except(setA).Take(3).ToArray();
                    return Make(BotDecisionDivergenceKind.CandidateMissingOrPruned,
                        $"候选键集合不同: onlyBase=[{string.Join(",", onlyA)}] onlyCand=[{string.Join(",", onlyB)}]");
                }
            }

            // 3. 已付成本、归属主体、条件与分支期望是否相同
            if (da != null && db != null)
            {
                if (da.ConfirmedSteps != null && db.ConfirmedSteps != null &&
                    !da.ConfirmedSteps.SequenceEqual(db.ConfirmedSteps, StringComparer.Ordinal))
                {
                    return Make(BotDecisionDivergenceKind.CostOrSemanticsMismatch,
                        $"已确认操作步骤不同: base=[{string.Join(",", da.ConfirmedSteps)}] vs cand=[{string.Join(",", db.ConfirmedSteps)}]");
                }
                if (da.SubjectNetDeltas != null && db.SubjectNetDeltas != null &&
                    (da.SubjectNetDeltas.Count > 0 || db.SubjectNetDeltas.Count > 0))
                {
                    foreach (var pid in da.SubjectNetDeltas.Keys.Union(db.SubjectNetDeltas.Keys))
                    {
                        da.SubjectNetDeltas.TryGetValue(pid, out double va);
                        db.SubjectNetDeltas.TryGetValue(pid, out double vb);
                        if (Math.Abs(va - vb) > scoreTolerance)
                        {
                            return Make(BotDecisionDivergenceKind.CostOrSemanticsMismatch,
                                $"席位 P{pid} 净差额不同: base={va:F4} vs cand={vb:F4}");
                        }
                    }
                }
            }

            // 4. 目标是否仍可行，哪项用途被另一项替代
            if (da != null && db != null && da.AffectedGoalKeys != null && db.AffectedGoalKeys != null &&
                !da.AffectedGoalKeys.SequenceEqual(db.AffectedGoalKeys, StringComparer.Ordinal))
            {
                return Make(BotDecisionDivergenceKind.StrategyNotUpdatedOrGoalMismatch,
                    $"策略/受影响目标不同: base=[{string.Join(",", da.AffectedGoalKeys)}] vs cand=[{string.Join(",", db.AffectedGoalKeys)}]");
            }
            if (!string.Equals(baseline.StrategyVersion ?? string.Empty, candidate.StrategyVersion ?? string.Empty, StringComparison.Ordinal))
            {
                return Make(BotDecisionDivergenceKind.StrategyNotUpdatedOrGoalMismatch,
                    $"策略版本不同: base={baseline.StrategyVersion} vs cand={candidate.StrategyVersion}");
            }

            // 5. 最终得分、难度采样、提交及结算分别发生了什么
            if (da?.SubmissionAccepted == false || db?.SubmissionAccepted == false)
            {
                if (da?.SubmissionAccepted != db?.SubmissionAccepted ||
                    !string.Equals(da?.SubmissionError ?? string.Empty, db?.SubmissionError ?? string.Empty, StringComparison.Ordinal))
                {
                    return Make(BotDecisionDivergenceKind.SubmissionFailure,
                        $"提交回执差异: base=({da?.SubmissionAccepted},{da?.SubmissionError}) vs cand=({db?.SubmissionAccepted},{db?.SubmissionError})");
                }
            }
            double sa = baseline.Breakdown?.FinalScore ?? 0.0;
            double sb = candidate.Breakdown?.FinalScore ?? 0.0;
            if (!string.Equals(baseline.SelectedCandidateId, candidate.SelectedCandidateId, StringComparison.Ordinal) ||
                Math.Abs(sa - sb) > scoreTolerance)
            {
                return Make(BotDecisionDivergenceKind.ScoreOrSelectionMismatch,
                    $"最终得分或选中项不同: base=({baseline.SelectedCandidateId}:{sa:F4}) vs cand=({candidate.SelectedCandidateId}:{sb:F4})");
            }

            return null;
        }
    }
}
