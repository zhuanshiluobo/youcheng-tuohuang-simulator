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
        public string OperationScopeEffectId = string.Empty;
        public string NodeEffectId = string.Empty;
        public string RequestId = string.Empty;
        public int PayerPlayerId;
        public bool HasConfirmedFinalReceipt;
        public bool UsedSubstitution;
        public int ConfirmedAtRevision;
        public AssetDelta PaidDelta = new AssetDelta();
        public AssetDelta GrossDelta = new AssetDelta();
        public AssetDelta SubstitutedDelta = new AssetDelta();
        public List<string> ConsumedItemIds = new List<string>();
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
                // 到达独立操作边界（例如独立条件式、角色/设施/企业/事件/能力激活节点）即停止，绝不跨越进入上层共享父容器
                if (IsIndependentOperationBoundary(node))
                    break;
                if (string.IsNullOrEmpty(node.ParentEffectId) || !byId.TryGetValue(node.ParentEffectId, out var parent))
                    break;
                // 若父节点本身是无类型或回合/阶段/序列共享容器，也不跨越进入容器，避免兄弟操作串用同一根
                if (IsSharedContainerNode(parent))
                    break;
                cur = node.ParentEffectId;
            }
            return cur ?? string.Empty;
        }

        private static bool IsIndependentOperationBoundary(EffectNodeView node)
        {
            if (node == null || string.IsNullOrEmpty(node.EffectTypeId)) return false;
            string t = node.EffectTypeId;
            return string.Equals(t, EffectTypeIds.Condition, StringComparison.Ordinal) ||
                   t.EndsWith(".condition", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("ability.", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("character.", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("facility.", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("enterprise.", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("entrepreneur.", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("city_style.", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("event.", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSharedContainerNode(EffectNodeView node)
        {
            if (node == null) return true;
            if (string.IsNullOrEmpty(node.EffectTypeId)) return true;
            string t = node.EffectTypeId;
            return t.IndexOf("mainline", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("phase", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("round", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("turn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("sequence", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("group", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   t.IndexOf("root", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public bool TryGetApplicableConfirmedPaid(
            GameStateView view,
            int seatPlayerId,
            BotCandidate candidate,
            InteractionView openRequest,
            out AssetDelta confirmedPaid)
        {
            confirmedPaid = new AssetDelta();
            if (candidate == null || ConfirmedReceipts == null || ConfirmedReceipts.Count == 0)
                return false;

            string ownerEffectId = !string.IsNullOrEmpty(openRequest?.OwnerEffectId)
                ? openRequest.OwnerEffectId
                : (!string.IsNullOrEmpty(openRequest?.SourceNodeId) ? openRequest.SourceNodeId : SourceEffectId);
            string candScopeId = !string.IsNullOrEmpty(ownerEffectId)
                ? ResolveRootEffectId(view, ownerEffectId)
                : RootEffectId;
            if (string.IsNullOrEmpty(candScopeId))
                return false;

            bool isNewPaymentPrompt = IsPaymentPromptCandidate(view, candidate, openRequest, ownerEffectId);
            bool any = false;
            var seenNodes = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < ConfirmedReceipts.Count; i++)
            {
                var r = ConfirmedReceipts[i];
                if (r == null || r.PaidDelta == null || r.PaidDelta.IsZero())
                    continue;
                // 严格校验付款人：其他玩家的付款绝不可抵扣当前席位费用
                if (r.PayerPlayerId > 0 && seatPlayerId > 0 && r.PayerPlayerId != seatPlayerId)
                    continue;
                string receiptScope = !string.IsNullOrEmpty(r.OperationScopeEffectId) ? r.OperationScopeEffectId : r.RootEffectId;
                if (!string.Equals(receiptScope, candScopeId, StringComparison.Ordinal))
                    continue;

                if (isNewPaymentPrompt)
                {
                    // 新费用/支付确认提示：只允许同一步骤（同一 NodeEffectId 或同一 RequestId）已确认时去重，绝不被同根另一笔付款抵扣
                    bool sameStep = (!string.IsNullOrEmpty(ownerEffectId) && !string.IsNullOrEmpty(r.NodeEffectId) &&
                                     string.Equals(r.NodeEffectId, ownerEffectId, StringComparison.Ordinal)) ||
                                    (!string.IsNullOrEmpty(candidate.RequestId) && !string.IsNullOrEmpty(r.RequestId) &&
                                     string.Equals(r.RequestId, candidate.RequestId, StringComparison.Ordinal));
                    if (!sameStep)
                        continue;
                }

                string dedupKey = !string.IsNullOrEmpty(r.NodeEffectId) ? r.NodeEffectId : r.ReceiptId;
                if (!string.IsNullOrEmpty(dedupKey) && !seenNodes.Add(dedupKey))
                    continue;

                confirmedPaid.Originium += r.PaidDelta.Originium;
                confirmedPaid.OriginiumShard += r.PaidDelta.OriginiumShard;
                confirmedPaid.Iron += r.PaidDelta.Iron;
                confirmedPaid.PureOriginium += r.PaidDelta.PureOriginium;
                confirmedPaid.GoldVoucher += r.PaidDelta.GoldVoucher;
                confirmedPaid.Score += r.PaidDelta.Score;
                any = true;
            }
            return any && !confirmedPaid.IsZero();
        }

        private static bool IsPaymentPromptCandidate(
            GameStateView view,
            BotCandidate candidate,
            InteractionView openRequest,
            string ownerEffectId)
        {
            string cat = candidate?.Category ?? string.Empty;
            string src = candidate?.EffectSummary?.SourceCategory ?? string.Empty;
            string reqKind = !string.IsNullOrEmpty(candidate?.RequestKind) ? candidate.RequestKind : (openRequest?.Kind ?? string.Empty);
            if (cat.IndexOf("payment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                src.IndexOf("payment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                reqKind.IndexOf("payment", StringComparison.OrdinalIgnoreCase) >= 0 ||
                reqKind.IndexOf("pay", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            if (!string.IsNullOrEmpty(ownerEffectId) && view?.Effects != null)
            {
                var ownerNode = view.Effects.FirstOrDefault(e => e != null && string.Equals(e.EffectId, ownerEffectId, StringComparison.Ordinal));
                if (ownerNode != null && IsPaymentEffectType(ownerNode.EffectTypeId))
                    return true;
            }
            return false;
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
            else if (!string.IsNullOrEmpty(SourceEffectId))
            {
                // 确保 RootEffectId 严格收敛到独立操作边界（避免旧数据指向共享上层容器）
                string refined = ResolveRootEffectId(view, SourceEffectId);
                if (!string.IsNullOrEmpty(refined))
                    RootEffectId = refined;
            }

            // 扫描投影中的已完成支付节点：严格校验付款人、独立操作边界与步骤唯一性，按实际结算结果提取实付额
            if (view.Effects != null && !string.IsNullOrEmpty(RootEffectId))
            {
                var knownNodes = new HashSet<string>(
                    ConfirmedReceipts.Where(r => r != null && !string.IsNullOrEmpty(r.NodeEffectId)).Select(r => r.NodeEffectId),
                    StringComparer.Ordinal);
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

                    int nodePayer = ResolvePayerPlayerId(node);
                    if (seatPlayerId > 0 && nodePayer > 0 && nodePayer != seatPlayerId)
                        continue;

                    string nodeScope = ResolveRootEffectId(view, node.EffectId);
                    if (!string.Equals(nodeScope, RootEffectId, StringComparison.Ordinal))
                        continue;

                    string receiptId = $"node:{node.EffectId}";
                    if (!knownNodes.Add(node.EffectId) || !knownReceipts.Add(receiptId))
                        continue;

                    var paid = ExtractActualPaidDeltaFromNode(
                        node, view,
                        out bool hasConfirmedFinalReceipt,
                        out bool usedSub,
                        out var grossDelta,
                        out var substitutedDelta,
                        out var consumedItemIds);
                    // 若存在正式 PaymentFinalReceipt，即使实付为 0（例如全额替代支付）也必须写入收据记录，
                    // 严格区分“已确认实付为零”与“缺少收据证据”，且不再回退读取原始总价
                    if (hasConfirmedFinalReceipt || !paid.IsZero())
                    {
                        ConfirmedReceipts.Add(new ConfirmedPaymentReceipt
                        {
                            ReceiptId = receiptId,
                            RootEffectId = RootEffectId,
                            OperationScopeEffectId = nodeScope,
                            NodeEffectId = node.EffectId,
                            PayerPlayerId = nodePayer > 0 ? nodePayer : seatPlayerId,
                            HasConfirmedFinalReceipt = hasConfirmedFinalReceipt,
                            UsedSubstitution = usedSub,
                            ConfirmedAtRevision = view.StateRevision,
                            PaidDelta = paid,
                            GrossDelta = grossDelta,
                            SubstitutedDelta = substitutedDelta,
                            ConsumedItemIds = consumedItemIds ?? new List<string>()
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
            // 排除替代支付子动作本身（替代支付由宿主结算结果统一核算，防止重复计费）
            if (effectTypeId.IndexOf("substitution", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return effectTypeId.IndexOf("pay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   effectTypeId.IndexOf("payment", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int ResolvePayerPlayerId(EffectNodeView node)
        {
            if (node == null) return -1;
            if (node.PlayerId > 0) return node.PlayerId;
            int fromRes = TryReadPlayerIdFromObject(node.NormalizedResult);
            if (fromRes > 0) return fromRes;
            return TryReadPlayerIdFromObject(node.NormalizedArguments);
        }

        private static int TryReadPlayerIdFromObject(NormalizedValue obj)
        {
            if (obj?.Kind != NormalizedValueKind.Object || obj.Properties == null) return -1;
            foreach (var p in obj.Properties)
            {
                if (p == null || p.Value == null) continue;
                if (p.Name == "playerId" || p.Name == "executingPlayer" || p.Name == "player")
                {
                    if (p.Value.Kind == NormalizedValueKind.Integer && p.Value.IntegerValue > 0)
                        return (int)p.Value.IntegerValue;
                    if (p.Value.Kind == NormalizedValueKind.String &&
                        int.TryParse(p.Value.StringValue, out int parsed) && parsed > 0)
                        return parsed;
                    if (p.Value.Kind == NormalizedValueKind.StableReference &&
                        !string.IsNullOrEmpty(p.Value.ReferenceId))
                    {
                        string s = p.Value.ReferenceId.StartsWith("p", StringComparison.OrdinalIgnoreCase)
                            ? p.Value.ReferenceId.Substring(1)
                            : p.Value.ReferenceId;
                        if (int.TryParse(s, out int refParsed) && refParsed > 0)
                            return refParsed;
                    }
                }
            }
            return -1;
        }

        private static AssetDelta ExtractActualPaidDeltaFromNode(
            EffectNodeView node,
            GameStateView view,
            out bool hasConfirmedFinalReceipt,
            out bool usedSubstitution,
            out AssetDelta grossDelta,
            out AssetDelta substitutedDelta,
            out List<string> consumedItemIds)
        {
            hasConfirmedFinalReceipt = false;
            usedSubstitution = false;
            grossDelta = new AssetDelta();
            substitutedDelta = new AssetDelta();
            consumedItemIds = new List<string>();
            var delta = new AssetDelta();
            if (node == null) return delta;

            // 1. 最高优先级：付款人可见投影中的正式 PaymentReceipt（含 FinalReceipt.FinalCost 与替代源实耗）
            //    若 FinalReceipt 已存在，即使 FinalCost 全为 0 也直接采信，严禁回退原始总费用！
            if (node.PaymentReceipt != null && (node.PaymentReceipt.HasFinalReceipt || node.PaymentReceipt.IsCommitted))
            {
                hasConfirmedFinalReceipt = true;
                AddResourceSetToAssetDelta(node.PaymentReceipt.GrossCost, grossDelta);
                AddResourceSetToAssetDelta(node.PaymentReceipt.FinalCost, delta);
                // 若替代物自身消耗了额外资源（SourceReceipts.ActualResourceCost），并入真实资源实付额
                AddResourceSetToAssetDelta(node.PaymentReceipt.SubstituteActualResourceCost, delta);
                AddResourceSetToAssetDelta(node.PaymentReceipt.SubstitutedAllocation, substitutedDelta);
                if (node.PaymentReceipt.ConsumedItemIds != null && node.PaymentReceipt.ConsumedItemIds.Count > 0)
                {
                    consumedItemIds.AddRange(node.PaymentReceipt.ConsumedItemIds);
                }
                usedSubstitution = !substitutedDelta.IsZero() ||
                                   consumedItemIds.Count > 0 ||
                                   HasStrictReduction(grossDelta, node.PaymentReceipt.FinalCost);
                return delta;
            }

            // 2. 其次读取节点已完成后的结构化结算结果 NormalizedResult
            if (node.NormalizedResult?.Kind == NormalizedValueKind.Object && node.NormalizedResult.Properties != null)
            {
                ExtractResourcesFromNormalizedObject(node.NormalizedResult, delta, ref usedSubstitution);
            }

            // 3. 仅当既无正式 PaymentReceipt 又无结构化 NormalizedResult 资源细目时，才回退读取 NormalizedArguments
            if (delta.IsZero())
            {
                ExtractResourcesFromNormalizedObject(node.NormalizedArguments, delta, ref usedSubstitution);
                grossDelta.Originium = delta.Originium;
                grossDelta.OriginiumShard = delta.OriginiumShard;
                grossDelta.Iron = delta.Iron;
                grossDelta.PureOriginium = delta.PureOriginium;
                grossDelta.GoldVoucher = delta.GoldVoucher;
            }

            // 4. 若该支付节点下存在已完成的替代支付子节点，按实际替代量扣减直接资源消耗（保留实际消耗核对）
            if (view?.Effects != null && !string.IsNullOrEmpty(node.EffectId))
            {
                for (int i = 0; i < view.Effects.Count; i++)
                {
                    var child = view.Effects[i];
                    if (child == null || child.Status != EffectNodeStatus.Completed ||
                        !string.Equals(child.ParentEffectId, node.EffectId, StringComparison.Ordinal))
                        continue;
                    if (child.EffectTypeId != null &&
                        child.EffectTypeId.IndexOf("substitution", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        usedSubstitution = true;
                        var subDelta = new AssetDelta();
                        bool dummy = false;
                        ExtractResourcesFromNormalizedObject(child.NormalizedResult, subDelta, ref dummy);
                        if (subDelta.IsZero())
                            ExtractResourcesFromNormalizedObject(child.NormalizedArguments, subDelta, ref dummy);
                        if (!subDelta.IsZero())
                        {
                            substitutedDelta.Originium += subDelta.Originium;
                            substitutedDelta.OriginiumShard += subDelta.OriginiumShard;
                            substitutedDelta.Iron += subDelta.Iron;
                            substitutedDelta.PureOriginium += subDelta.PureOriginium;
                            substitutedDelta.GoldVoucher += subDelta.GoldVoucher;
                            delta.Originium = Math.Max(0, delta.Originium - subDelta.Originium);
                            delta.OriginiumShard = Math.Max(0, delta.OriginiumShard - subDelta.OriginiumShard);
                            delta.Iron = Math.Max(0, delta.Iron - subDelta.Iron);
                            delta.PureOriginium = Math.Max(0, delta.PureOriginium - subDelta.PureOriginium);
                            delta.GoldVoucher = Math.Max(0, delta.GoldVoucher - subDelta.GoldVoucher);
                        }
                    }
                }
            }
            return delta;
        }

        private static void AddResourceSetToAssetDelta(ResourceSet src, AssetDelta dst)
        {
            if (src == null || dst == null) return;
            dst.Originium += Math.Max(0, src.Originium);
            dst.OriginiumShard += Math.Max(0, src.OriginiumShard);
            dst.Iron += Math.Max(0, src.Iron);
            dst.PureOriginium += Math.Max(0, src.PureOriginium);
            dst.GoldVoucher += Math.Max(0, src.GoldVoucher);
        }

        private static bool HasStrictReduction(AssetDelta gross, ResourceSet finalCost)
        {
            if (gross == null || finalCost == null) return false;
            return finalCost.Originium < gross.Originium ||
                   finalCost.OriginiumShard < gross.OriginiumShard ||
                   finalCost.Iron < gross.Iron ||
                   finalCost.PureOriginium < gross.PureOriginium ||
                   finalCost.GoldVoucher < gross.GoldVoucher;
        }

        private static void ExtractResourcesFromNormalizedObject(NormalizedValue obj, AssetDelta delta, ref bool usedSubstitution)
        {
            if (obj?.Kind != NormalizedValueKind.Object || obj.Properties == null)
                return;

            string resType = null;
            int amount = 0;
            foreach (var p in obj.Properties)
            {
                if (p == null || p.Value == null) continue;
                if ((p.Name == "usedSubstitution" || p.Name == "substituted") && p.Value.Kind == NormalizedValueKind.Boolean && p.Value.BooleanValue)
                {
                    usedSubstitution = true;
                }
                else if (p.Name == "resourceType" && p.Value.Kind == NormalizedValueKind.String)
                {
                    resType = p.Value.StringValue;
                }
                else if ((p.Name == "actualAmount" || p.Name == "paidAmount" || p.Name == "amount") && p.Value.Kind == NormalizedValueKind.Integer)
                {
                    if (p.Name != "amount" || amount == 0)
                        amount = (int)p.Value.IntegerValue;
                }
                else if ((p.Name == "finalCost" || p.Name == "actualCost" || p.Name == "paidResources" || p.Name == "cost" || p.Name == "allocation") &&
                         p.Value.Kind == NormalizedValueKind.Object && p.Value.Properties != null)
                {
                    foreach (var cp in p.Value.Properties)
                    {
                        if (cp?.Value?.Kind == NormalizedValueKind.Integer &&
                            Enum.TryParse<ResourceType>(cp.Name, true, out var crt))
                        {
                            delta.AddResource(crt, (int)cp.Value.IntegerValue);
                        }
                    }
                }
                else if (p.Value.Kind == NormalizedValueKind.Integer &&
                         Enum.TryParse<ResourceType>(p.Name, true, out var rt))
                {
                    delta.AddResource(rt, (int)p.Value.IntegerValue);
                }
            }

            if (delta.IsZero() && !string.IsNullOrEmpty(resType) && amount > 0 && Enum.TryParse<ResourceType>(resType, true, out var singleRt))
            {
                delta.AddResource(singleRt, amount);
            }
        }
    }
}
