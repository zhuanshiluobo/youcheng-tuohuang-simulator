using System.Globalization;
using System.Linq;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Domain.Effects
{
    public static class ResourceCollectionEffectExecutor
    {
        public const string TypeId = "effect.collection.collect";
        public static void Register(EffectRegistry registry)
        {
            RouteResourceSelectionEffectExecutor.Register(registry);
            if (!registry.TryGet(TypeId, out _)) registry.Register(TypeId, Execute, EffectExecutorKind.IntrinsicFlow);
        }
        public static string ValidateArguments(NormalizedValue args) => args?.Kind == NormalizedValueKind.Object &&
            args.Properties.All(p => new[] { "kind", "effectTypeId", "apiVersion", "player", "scope" }.Contains(p.Name)) && Number(args, "apiVersion") == 1 &&
            Text(args, "scope") == "extra" && int.TryParse(Text(args, "player"), NumberStyles.None, CultureInfo.InvariantCulture, out int player) && player > 0 ? "" : "collection_arguments_invalid";
        public static EffectStepResult Execute(EffectExecutionContext context)
        {
            string reason = ValidateArguments(context.Node.NormalizedArguments);
            if (reason.Length > 0) return EffectStepResult.Failed(reason);
            if (context.Node.FlowStage == "")
            {
                int player = context.Node.PlayerId;
                if (Text(context.Node.NormalizedArguments, "player") != player.ToString(CultureInfo.InvariantCulture) || context.State.FindPlayer(player) == null) return EffectStepResult.Failed("invalid_player");
                Set(context.Node, "collectionStartGoldVoucherAmounts", NormalizedValue.CreateArray(context.State.Players.Select(p => Object("playerId", NormalizedValue.CreateInteger(p.PlayerId), "amount", NormalizedValue.CreateInteger(p.Resources.GoldVoucher))).ToList()));
                return EffectStepResult.Continue("common_selection").AddChild(RouteResourceSelectionEffectExecutor.CreateHarvest(player, true, context.Node.SourceId, context.Node.EffectId));
            }
            if (context.Node.FlowStage == "common_selection")
            {
                foreach (var child in context.ChildNodes)
                {
                    if (child.Status == EffectNodeStatus.Failed || child.Status == EffectNodeStatus.Faulted) return EffectStepResult.Failed(child.FailureReason);
                    if (child.Status != EffectNodeStatus.Completed) return EffectStepResult.NoProgress("等待共用选路及额外采集完成。");
                    return EffectStepResult.Completed(child.NormalizedResult);
                }
                return EffectStepResult.NoProgress("等待额外采集选择子节点。");
            }
            return EffectStepResult.Failed("collection_stage_invalid");
        }
    }
}
