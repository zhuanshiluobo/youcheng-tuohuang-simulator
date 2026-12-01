using YC.Domain.Rules;
using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Items;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Domain.Effects
{
    public static class ResourcePaymentPlanService
    {
        public static bool TryBuild(GameState state, EffectRegistry registry, EffectNodeRuntimeState owner, out PaymentCommitPlan plan, out string reason)
            => TryBuild(state, registry, owner, true, out plan, out reason);

        private static bool TryBuild(GameState state, EffectRegistry registry, EffectNodeRuntimeState owner, bool previewItemMoves,
            out PaymentCommitPlan plan, out string reason)
        {
            plan = null; reason = "payment_plan_invalid"; var p = owner?.Payment;
            if (p?.PaymentProtocolVersion != 2 || p.SelectedSubstitution != null || p.IsCommitted || p.PaymentId != owner.EffectId || p.OwnerEffectId != owner.EffectId || p.PlayerId != owner.PlayerId || p.Preparation?.IsCancelled == true || p.Phase == "cancelled" ||
                owner.Status == EffectNodeStatus.Failed || owner.Status == EffectNodeStatus.Faulted || owner.Status == EffectNodeStatus.Completed || owner.PendingOutcome == EffectPendingOutcome.Failed ||
                !p.BeforePaymentReady || p.SourceDrafts == null || p.SourceEdits == null || p.SourceDrafts.Any(d => d == null || d.Status == "reselect_required") || p.SourceEdits.Any(e => e == null || e.Status == "open") ||
                !ResourcePaymentAllocationService.TryValidate(p.Demand, p.SelectedAllocation, out var gross, out reason) || !PaymentResources.Same(gross, p.PaymentCost)) return false;
            if (p.Preparation != null && (!ResourcePaymentPreparationService.TryQuotePreparation(state, owner, out var quote, out reason,registry) || !PaymentResources.Same(quote, gross))) return false;
            IReadOnlyList<PaymentSourceRule> rules = p.SourceDrafts.Any(d => d.Status != "withdrawn") ?
                ResourcePaymentSourceService.Query(state, registry, owner, gross) : Array.Empty<PaymentSourceRule>();
            var result = new PaymentCommitPlan { PaymentId = p.PaymentId, Generation = p.PaymentGeneration, BuildIdentity = ResourcePaymentSourceService.BuildIdentity(state, owner), FinalCost = gross.Clone() };
            var ids = new HashSet<string>(StringComparer.Ordinal); var keys = new HashSet<string>(StringComparer.Ordinal);
            var totals = new ResourceSet(); var sourceCost = new ResourceSet();
            foreach (var d in p.SourceDrafts.Where(d => d.Status != "withdrawn"))
            {
                if (!p.AllowsSubstitution || d.Status != "valid" || !ResourcePaymentInsertionService.HasPaidBuildCost(state, owner, d.Rule) || d.PaymentId != p.PaymentId || d.PaymentGeneration != p.PaymentGeneration || !keys.Add(ResourcePaymentSourceService.Key(d.Rule)) ||
                    !PaymentResources.Valid(d.Allocation) || d.SelectedItemIds == null) { reason = "payment_source_draft_invalid"; return false; }
                var rule = rules.SingleOrDefault(r => ResourcePaymentSourceService.Key(r) == ResourcePaymentSourceService.Key(d.Rule));
                if (rule == null || ResourcePaymentSourceService.Fingerprint(rule) != ResourcePaymentSourceService.Fingerprint(d.Rule)) { reason = "payment_substitution_source_changed"; return false; }
                long units = PaymentResources.Types.Sum(t => (long)d.Allocation.Get(t));
                if (units < 1 || units > rule.MaxUnits || PaymentResources.Types.Any(t => d.Allocation.Get(t) != 0 && !rule.AllowedResourceTypes.Contains(t)) || d.BuildIdentity != result.BuildIdentity) { reason = "payment_source_allocation_invalid"; return false; }
                try { totals = PaymentResources.Add(totals, d.Allocation); sourceCost = PaymentResources.Add(sourceCost, PaymentResources.Scale(rule.UnitResourceCost, (int)units)); }
                catch (OverflowException) { reason = "payment_cost_overflow"; return false; }
                if (rule.ItemCost != null)
                {
                    if (!ResourcePaymentSourceService.TryPlanItemCost(state, registry, owner, rule, (int)units, d.SelectedItemIds, out var token, out reason)) return false;
                    result.TokenPlans.Add(token);
                }
                else if (d.SelectedItemIds.Count != 0) { reason = "payment_source_items_invalid"; return false; }
                foreach (string id in d.SelectedItemIds) if (!ids.Add(id)) { reason = "payment_source_item_reused"; return false; }
                result.Drafts.Add(GameStateCloneService.DeepClone(d));
            }
            foreach (var group in result.Drafts.GroupBy(d => d.Rule.QuotaScope + "|" + d.Rule.QuotaGroupId))
            {
                long units = group.Sum(d => (long)PaymentResources.Total(d.Allocation));
                if (group.Any(d => units > d.Rule.QuotaLimit || d.Rule.QuotaScope == "build" && result.BuildIdentity.Length == 0)) { reason = "payment_source_quota_exceeded"; return false; }
                if (group.First().Rule.QuotaScope == "build")
                {
                    long paid = state.EffectRuntime.EffectNodes.Where(n => n.EffectId != owner.EffectId && n.Payment?.IsCommitted == true)
                        .SelectMany(n => n.Payment.SourceReceipts ?? new List<PaymentSourceReceipt>()).Where(r => r.BuildIdentity == result.BuildIdentity && r.Rule.QuotaGroupId == group.First().Rule.QuotaGroupId)
                        .Sum(r => (long)PaymentResources.Total(r.Allocation));
                    if (group.Any(d => units + paid > d.Rule.QuotaLimit)) { reason = "payment_source_quota_exceeded"; return false; }
                }
            }
            try
            {
                foreach (var t in PaymentResources.Types)
                { if (totals.Get(t) > gross.Get(t)) { reason = "payment_substitution_overlap"; return false; } result.FinalCost.Set(t, checked(gross.Get(t) - totals.Get(t) + sourceCost.Get(t))); }
            }
            catch (OverflowException) { reason = "payment_cost_overflow"; return false; }
            if (state.FindPlayer(p.PlayerId)?.Resources.CanPay(result.FinalCost) != true) { reason = "insufficient_resource"; return false; }
            if (!previewItemMoves || result.TokenPlans.Count == 0) { plan = result; reason = ""; return true; }
            // 所有物品费用在同一副本顺序预演，包含容量及载体政策，失败不提交前半笔。
            var preview = GameStateCloneService.DeepClone(state); var node = preview.EffectRuntime.EffectNodes.Single(n => n.EffectId == owner.EffectId);
            node.Payment.IsCommitRequested = true; // 只在预演副本进入消费合同，不更改真实请求。
            try { new ItemTransferService().RelocateTokenBatches(new EffectExecutionContext(preview, node, registry, EffectRuntimeLimits.Default), result.TokenPlans.Select(t => t.Request).ToList()); }
            catch (InvalidOperationException invalid) { reason = invalid.Message; return false; }
            plan = result; reason = ""; return true;
        }
        internal const string ItemCostStage = "paying_items";
        internal const string ItemCostChild = "paymentItemMovementId";
        internal const string ItemCostBatch = "payment_transfer_batch";

        public static EffectStepResult Commit(EffectExecutionContext c, NormalizedValue result)
        {
            var owner = c.Node;
            if (owner.FlowStage == ItemCostStage)
            {
                var move = c.State.EffectRuntime.EffectNodes.Find(n => n.EffectId == Text(owner.ContinuationData, ItemCostChild));
                if (move?.Status == EffectNodeStatus.Failed || move?.Status == EffectNodeStatus.Faulted)
                    return EffectStepResult.Failed(move.FailureReason);
                if (move?.Status != EffectNodeStatus.Completed) return EffectStepResult.NoProgress("等待替代物移动结算。");
                if (!owner.Payment.IsCommitted) throw new InvalidOperationException("payment_item_cost_receipt_missing");
            }
            if (owner.Payment.IsCommitted) return EffectStepResult.Completed(result).WithFlowStage("payment_finished");
            if (!TryBuild(c.State, c.Registry, owner, out var plan, out var reason))
            {
                if (reason == "insufficient_resource" && ResourcePaymentPreparationService.TryRetryInsufficientConfirmation(c, out var retry)) return retry;
                return EffectStepResult.Failed(reason);
            }
            if (plan.TokenPlans.Count > 0)
            {
                var move = new EffectSpec(TypeId, MovementArguments(plan)) { PlayerId = owner.PlayerId,
                    DefinitionVersion = TransferDefinitionVersion, Visibility = GameStateVisibilityPolicy.Owner, StableKey = ItemCostChild };
                Set(owner, ItemCostChild, NormalizedValue.CreateString(MovementId(owner, owner.ChildEffectIds.Count)));
                return EffectStepResult.Continue(ItemCostStage).AddChild(move);
            }
            RecordPayment(c, owner, plan, null);
            return EffectStepResult.Completed(result).WithFlowStage("payment_finished");
        }

        internal static string MovementId(EffectNodeRuntimeState owner, int index) => StableIdFactory.Create("effect", owner.EffectId,
            "child", "child_effect", index.ToString(System.Globalization.CultureInfo.InvariantCulture), TypeId, ItemCostChild);

        private static NormalizedValue MovementArguments(PaymentCommitPlan plan)
        {
            if (plan.TokenPlans.Count == 1) return plan.TokenPlans[0].Arguments.Clone();
            var legs = plan.TokenPlans.Select(t => {
                var leg = t.Arguments.Clone();
                leg.Properties.RemoveAll(p => p.Name == "apiVersion" || p.Name == "operation" || p.Name == "player");
                return leg;
            }).ToList();
            bool standardBatch = legs.Select(l => Text(l, "operationProfileId")).Distinct().Count() == 1 &&
                legs.Sum(l => (long)Number(l, "requiredCount")) <= MaximumTokenCount;
            string operation = standardBatch ? "transfer_batch" : ItemCostBatch;
            return Object("apiVersion", NormalizedValue.CreateInteger(4), "player", Value(plan.TokenPlans[0].Arguments, "player").Clone(),
                "operation", NormalizedValue.CreateString(operation), "transfers", NormalizedValue.CreateArray(legs),
                "expectedOrders", NormalizedValue.CreateArray(new List<NormalizedValue>()));
        }

        internal static EffectNodeRuntimeState ItemCostOwner(GameState state, EffectNodeRuntimeState move)
        {
            var owner = state.EffectRuntime.EffectNodes.Find(n => n.EffectId == move.ParentEffectId);
            return owner?.Payment != null && Text(owner.ContinuationData, ItemCostChild) == move.EffectId ? owner : null;
        }

        internal static EffectStepResult ExecuteItemCost(EffectExecutionContext c, EffectNodeRuntimeState owner)
        {
            if (owner.Payment.IsCommitted) return ItemMovementV4.Execute(c);
            if (!owner.Payment.IsCommitRequested || owner.FlowStage != ItemCostStage) return EffectStepResult.Failed("payment_commit_plan_stale");
            if (c.Node.CommonItemMovementV4 == null && c.Node.ItemMovementV4 == null) return ItemMovementV4.Execute(c);
            // 绑定后的实际移动会整批检查并提交，只有界面报价需要另行预演物品移动。
            if (!TryBuild(c.State, c.Registry, owner, false, out var plan, out string reason)) return EffectStepResult.Failed(reason);
            if (plan.TokenPlans.Count == 0 || !MovementArguments(plan).HasSameCanonicalValue(c.Node.NormalizedArguments))
                return EffectStepResult.Failed("payment_commit_plan_changed");

            // 移动物品与扣除余款共用内核的这次工作副本。离场和完成响应可以等待，已提交的费用不会再次消费。
            var step = ItemMovementV4.Execute(c);
            var receipt = c.Node.CommonItemMovementV4?.Receipt ?? c.Node.ItemMovementV4?.Receipt;
            if (receipt != null) RecordPayment(c, ItemCostOwner(c.State, c.Node), plan, receipt);
            return step;
        }

        private static void RecordPayment(EffectExecutionContext c, EffectNodeRuntimeState owner, PaymentCommitPlan plan, TransferReceiptV4 movement)
        {
            var p = owner.Payment;
            if (!p.IsCommitRequested || p.IsCommitted || !c.State.FindPlayer(p.PlayerId).Resources.TryPay(plan.FinalCost))
                throw new InvalidOperationException("payment_balance_changed_during_commit");
            foreach (var d in plan.Drafts)
            {
                var receipt = new PaymentSourceReceipt { PaymentId = plan.PaymentId, PaymentGeneration = plan.Generation, BuildIdentity = plan.BuildIdentity, Rule = d.Rule, Allocation = d.Allocation.Clone(),
                    ActualResourceCost = PaymentResources.Scale(d.Rule.UnitResourceCost, PaymentResources.Total(d.Allocation)), ItemIds = d.SelectedItemIds.ToList(),
                    ReceiptId = StableIdFactory.Create("payment-source-receipt", plan.PaymentId, ResourcePaymentSourceService.Key(d.Rule)) };
                var token = plan.TokenPlans.SingleOrDefault(t => t.RuleKey == ResourcePaymentSourceService.Key(d.Rule));
                if (token != null)
                {
                    receipt.TokenArguments = token.Arguments.Clone();
                    var changes = receipt.ItemIds.Select(id => movement.Result.PositionChanges.Single(change => change.ItemId == id)).ToList();
                    var moved = new ItemTransferResult { Changed = true, MovedCount = changes.Count, MovedItemIds = receipt.ItemIds.ToList(), PositionChanges = changes };
                    receipt.TokenTransfer = ItemTransferService.TokenCommit(token.Request, moved);
                    receipt.OriginalSupplyZoneIds = receipt.ItemIds.Select(id => c.State.ItemZones.Items.Single(i => i.ItemId == id).OriginalSupplyZoneId).ToList();
                    receipt.PositionChanges = GameStateCloneService.DeepClone(changes);
                }
                p.SourceReceipts.Add(receipt);
            }
            p.FinalCost = plan.FinalCost.Clone(); p.IsCommitted = true; p.IsCommitRequested = false; p.Phase = "committed";
            p.FinalReceipt = new PaymentFinalReceipt { ReceiptId = StableIdFactory.Create("payment-receipt", plan.PaymentId), ContentHash = c.Registry.ContentPackHash, DefinitionVersion = owner.DefinitionVersion,
                CostReceiptPolicyVersion = ResourcePaymentSourceService.TokenCostContractVersion,
                Demand = GameStateCloneService.DeepClone(p.Demand), SelectedAllocation = p.SelectedAllocation.Clone(), GrossCost = p.PaymentCost.Clone(), FinalCost = plan.FinalCost.Clone(), SourceReceiptIds = p.SourceReceipts.Select(r => r.ReceiptId).ToList() };
        }
    }
}
