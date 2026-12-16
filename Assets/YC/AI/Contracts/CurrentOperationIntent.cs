using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Effects;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.AI.Contracts
{
    [Serializable]
    public sealed class ConfirmedPaymentReceipt
    {
        public string ReceiptId = string.Empty;
        public string RootEffectId = string.Empty;
        public string NodeEffectId = string.Empty;
        public int ConfirmedAtRevision;
        public AssetDelta PaidDelta = new AssetDelta();
    }

    [Serializable]
    public sealed class PendingOperationStep
    {
        public string CommandId = string.Empty;
        public string RootEffectId = string.Empty;
        public string NodeEffectId = string.Empty;
        public string RequestId = string.Empty;
        public string CandidateId = string.Empty;
        public int SubmittedRevision;
        public AssetDelta ExpectedCost = new AssetDelta();
    }

    /// <summary>
    /// 同一根操作的进度与收据追踪器：
    /// 严格按根操作隔离；接受命令仅记入 PendingCommands，只有投影中出现真实完成节点/收据证据时才记入 ConfirmedReceipts。
    /// </summary>
    [Serializable]
    public sealed class CurrentOperationIntent
    {
        public string OperationId = string.Empty;
        public string RootEffectId = string.Empty;
        public string SourceEffectId = string.Empty;
        public string RequestId = string.Empty;
        public string ActionKind = string.Empty;
        public int StartedRound;
        public int StartedRevision;
        public List<string> SelectedSteps = new List<string>();
        public AssetDelta CommittedCost = new AssetDelta();
        public CandidateEffectSummary ExpectedSummary = new CandidateEffectSummary();
        public List<string> RemainingChoices = new List<string>();
        public List<ConfirmedPaymentReceipt> ConfirmedReceipts = new List<ConfirmedPaymentReceipt>();
        public List<PendingOperationStep> PendingCommands = new List<PendingOperationStep>();

        public bool IsActive => !string.IsNullOrEmpty(OperationId) || !string.IsNullOrEmpty(RootEffectId);

        public void Clear()
        {
            OperationId = string.Empty;
            RootEffectId = string.Empty;
            SourceEffectId = string.Empty;
            RequestId = string.Empty;
            ActionKind = string.Empty;
            StartedRound = 0;
            StartedRevision = 0;
            SelectedSteps.Clear();
            CommittedCost = new AssetDelta();
            ExpectedSummary = new CandidateEffectSummary();
            RemainingChoices.Clear();
            ConfirmedReceipts.Clear();
            PendingCommands.Clear();
        }

        public static string ResolveRootEffectId(GameStateView view, string effectId)
        {
            if (string.IsNullOrEmpty(effectId) || view?.Effects == null || view.Effects.Count == 0)
                return effectId ?? string.Empty;

            var byId = new Dictionary<string, EffectNodeView>(StringComparer.Ordinal);
            for (int i = 0; i < view.Effects.Count; i++)
            {
                var n = view.Effects[i];
                if (n != null && !string.IsNullOrEmpty(n.EffectId))
                    byId[n.EffectId] = n;
            }

            string cur = effectId;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (!string.IsNullOrEmpty(cur) && visited.Add(cur) && byId.TryGetValue(cur, out var node))
            {
                if (string.IsNullOrEmpty(node.ParentEffectId) || !byId.ContainsKey(node.ParentEffectId))
                    break;
                cur = node.ParentEffectId;
            }
            return cur ?? string.Empty;
        }

        public bool TryGetConfirmedPaidForRoot(string rootEffectId, out AssetDelta totalPaid)
        {
            totalPaid = new AssetDelta();
            if (string.IsNullOrEmpty(rootEffectId) || ConfirmedReceipts == null || ConfirmedReceipts.Count == 0)
                return false;

            bool any = false;
            for (int i = 0; i < ConfirmedReceipts.Count; i++)
            {
                var r = ConfirmedReceipts[i];
                if (r == null || !string.Equals(r.RootEffectId, rootEffectId, StringComparison.Ordinal) || r.PaidDelta == null)
                    continue;
                totalPaid.Originium += r.PaidDelta.Originium;
                totalPaid.OriginiumShard += r.PaidDelta.OriginiumShard;
                totalPaid.Iron += r.PaidDelta.Iron;
                totalPaid.PureOriginium += r.PaidDelta.PureOriginium;
                totalPaid.GoldVoucher += r.PaidDelta.GoldVoucher;
                totalPaid.Score += r.PaidDelta.Score;
                any = true;
            }
            return any && !totalPaid.IsZero();
        }

        public bool HasConfirmedReceiptForNode(string rootEffectId, string nodeEffectId)
        {
            if (string.IsNullOrEmpty(rootEffectId) || ConfirmedReceipts == null) return false;
            for (int i = 0; i < ConfirmedReceipts.Count; i++)
            {
                var r = ConfirmedReceipts[i];
                if (r == null || !string.Equals(r.RootEffectId, rootEffectId, StringComparison.Ordinal))
                    continue;
                if (string.IsNullOrEmpty(nodeEffectId) || string.Equals(r.NodeEffectId, nodeEffectId, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 依据当前玩家投影中的正式节点状态与开放请求核对操作进度：
        /// 1. 仅凭投影中已完成的支付节点晋升收据，绝不把主机刚接受的未核实命令算作已付款；
        /// 2. 兄弟操作或外部插入按 RootEffectId 严格隔离；
        /// 3. 根操作已全部终结或跨回合时清理已终结状态。
        /// </summary>
        public void ReconcileFromView(GameStateView view, int seatPlayerId, IReadOnlyList<InteractionView> openRequests)
        {
            if (!IsActive) return;
            if (view == null)
            {
                Clear();
                return;
            }
            if (StartedRound > 0 && view.Round != StartedRound)
            {
                Clear();
                return;
            }

            if (string.IsNullOrEmpty(RootEffectId) && !string.IsNullOrEmpty(SourceEffectId))
            {
                RootEffectId = ResolveRootEffectId(view, SourceEffectId);
            }

            // 扫描投影中的已完成支付节点并绑定到同一 RootEffectId
            if (view.Effects != null && !string.IsNullOrEmpty(RootEffectId))
            {
                var knownReceipts = new HashSet<string>(
                    ConfirmedReceipts.Where(r => r != null && !string.IsNullOrEmpty(r.ReceiptId)).Select(r => r.ReceiptId),
                    StringComparer.Ordinal);

                for (int i = 0; i < view.Effects.Count; i++)
                {
                    var node = view.Effects[i];
                    if (node == null || node.Status != EffectNodeStatus.Completed || string.IsNullOrEmpty(node.EffectId))
                        continue;
                    if (!IsPaymentEffectType(node.EffectTypeId))
                        continue;
                    string nodeRoot = ResolveRootEffectId(view, node.EffectId);
                    if (!string.Equals(nodeRoot, RootEffectId, StringComparison.Ordinal))
                        continue;

                    string receiptId = $"node:{node.EffectId}";
                    if (!knownReceipts.Add(receiptId))
                        continue;

                    var paid = ExtractPaidDeltaFromNode(node);
                    if (!paid.IsZero())
                    {
                        ConfirmedReceipts.Add(new ConfirmedPaymentReceipt
                        {
                            ReceiptId = receiptId,
                            RootEffectId = RootEffectId,
                            NodeEffectId = node.EffectId,
                            ConfirmedAtRevision = view.StateRevision,
                            PaidDelta = paid
                        });
                    }
                }
            }

            // 清理已被投影消耗的待核实请求（请求已关闭）
            if (PendingCommands.Count > 0)
            {
                var openIds = new HashSet<string>(
                    (openRequests ?? Array.Empty<InteractionView>()).Where(r => r != null).Select(r => r.InteractionId),
                    StringComparer.Ordinal);
                PendingCommands.RemoveAll(p =>
                    p == null ||
                    (!string.IsNullOrEmpty(p.RequestId) && !openIds.Contains(p.RequestId) && view.StateRevision > p.SubmittedRevision));
            }

            // 同步更新 CommittedCost 为已确认收据之和（不再由未核实命令虚构）
            if (TryGetConfirmedPaidForRoot(RootEffectId, out var confirmedSum))
            {
                CommittedCost = confirmedSum;
            }
            else
            {
                CommittedCost = new AssetDelta();
            }

            // 判断根操作是否仍在活跃或有挂起的同根请求
            bool hasOpenForRoot = false;
            if (openRequests != null && openRequests.Count > 0)
            {
                for (int i = 0; i < openRequests.Count; i++)
                {
                    var req = openRequests[i];
                    if (req == null) continue;
                    string reqRoot = ResolveRootEffectId(view, !string.IsNullOrEmpty(req.OwnerEffectId) ? req.OwnerEffectId : req.SourceNodeId);
                    if ((!string.IsNullOrEmpty(RootEffectId) && string.Equals(reqRoot, RootEffectId, StringComparison.Ordinal)) ||
                        (!string.IsNullOrEmpty(RequestId) && string.Equals(req.InteractionId, RequestId, StringComparison.Ordinal)))
                    {
                        hasOpenForRoot = true;
                        break;
                    }
                }
            }

            bool rootStillActiveInTree = false;
            if (!string.IsNullOrEmpty(RootEffectId) && view.Effects != null)
            {
                var rootNode = view.Effects.FirstOrDefault(e => e != null && string.Equals(e.EffectId, RootEffectId, StringComparison.Ordinal));
                if (rootNode != null)
                {
                    rootStillActiveInTree = rootNode.Status != EffectNodeStatus.Completed &&
                                            rootNode.Status != EffectNodeStatus.Failed &&
                                            rootNode.Status != EffectNodeStatus.Faulted;
                }
            }

            if (!hasOpenForRoot && !rootStillActiveInTree &&
                (openRequests == null || openRequests.Count == 0 || view.StateRevision > StartedRevision))
            {
                Clear();
            }
        }

        private static bool IsPaymentEffectType(string effectTypeId)
        {
            if (string.IsNullOrEmpty(effectTypeId)) return false;
            return effectTypeId.IndexOf("pay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   effectTypeId.IndexOf("payment", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static AssetDelta ExtractPaidDeltaFromNode(EffectNodeView node)
        {
            var delta = new AssetDelta();
            var args = node?.NormalizedArguments;
            if (args?.Kind != NormalizedValueKind.Object || args.Properties == null)
                return delta;

            string resType = null;
            int amount = 0;
            foreach (var p in args.Properties)
            {
                if (p.Name == "resourceType" && p.Value?.Kind == NormalizedValueKind.String)
                    resType = p.Value.StringValue;
                else if (p.Name == "amount" && p.Value?.Kind == NormalizedValueKind.Integer)
                    amount = (int)p.Value.IntegerValue;
                else if (p.Name == "cost" && p.Value?.Kind == NormalizedValueKind.Object && p.Value.Properties != null)
                {
                    foreach (var cp in p.Value.Properties)
                    {
                        if (cp.Value?.Kind == NormalizedValueKind.Integer &&
                            Enum.TryParse<ResourceType>(cp.Name, true, out var crt))
                        {
                            delta.AddResource(crt, (int)cp.Value.IntegerValue);
                        }
                    }
                }
                else if (p.Value?.Kind == NormalizedValueKind.Integer &&
                         Enum.TryParse<ResourceType>(p.Name, true, out var rt))
                {
                    delta.AddResource(rt, (int)p.Value.IntegerValue);
                }
            }

            if (!string.IsNullOrEmpty(resType) && amount > 0 && Enum.TryParse<ResourceType>(resType, true, out var singleRt))
            {
                delta.AddResource(singleRt, amount);
            }
            return delta;
        }
    }
}
