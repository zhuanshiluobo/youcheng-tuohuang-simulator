using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using YC.AI.Config;
using YC.AI.Contracts;
using YC.AI.Coordination;
using YC.AI.Tactical;

namespace YC.AI.Persistence
{
    [Serializable]
    public sealed class BotSeatSnapshotDto
    {
        public int PlayerId;
        public string DifficultyId = "hard";
        public string StyleId = "balanced";
        public string RouteStrategyId = "auto";
        public string DisplayName = string.Empty;
        public Dictionary<string, double> EffectValueOverrides = new Dictionary<string, double>(StringComparer.Ordinal);
        public string ValueProfileVersion = "yc.value_profile.l3_20261214";
        public string ConfigFingerprint = string.Empty;
        public string StrategyVersion = "yc.strategy.v1";
        public int BotRngSeed;
        public ulong RandomState;
        public int SubmittedCommands;
        public int MintedCommandSequence;
        public StrategicContext StrategicContext;
        public CurrentOperationIntent OperationIntent;
        public InteractionLedger Ledger;
    }

    [Serializable]
    public sealed class BotMatchPersistenceDto
    {
        public const int CurrentSchemaVersion = 2;
        public int SchemaVersion = CurrentSchemaVersion;
        public string GameId = string.Empty;
        public List<BotSeatSnapshotDto> Seats = new List<BotSeatSnapshotDto>();
    }

    /// <summary>
    /// P7 人机私有状态持久化（随单文件存档 BotStateJson 保存与恢复）：
    /// 保存参数包版本、席位配置、精确 PRNG 状态、长期上下文、当前操作意图、关系账本及已处理结算位置；
    /// 严禁广播至公网状态。
    /// </summary>
    public static class BotPersistenceState
    {
        public static string Serialize(
            string gameId,
            BotSeatCoordinator coordinator,
            Func<int, (string Diff, string Style, int Seed)> metaLookup = null,
            Func<int, BotSeatConfiguration> configLookup = null)
        {
            if (coordinator == null || coordinator.Seats.Count == 0) return null;
            var dto = new BotMatchPersistenceDto
            {
                GameId = gameId ?? string.Empty
            };
            foreach (var kv in coordinator.Seats)
            {
                var rt = kv.Value;
                var cfg = configLookup?.Invoke(kv.Key);
                string diff = cfg != null ? cfg.Difficulty.ToString().ToLowerInvariant()
                    : (metaLookup != null ? metaLookup(kv.Key).Diff : (rt.Policy?.PolicyId ?? "hard"));
                string style = cfg != null
                    ? (cfg.Difficulty == BotDifficultyId.Hard && cfg.UseHardPreset
                        ? BotDifficultyCatalog.RoomStyleFromHardPreset(cfg.HardPreset)
                        : cfg.Style.ToString().ToLowerInvariant())
                    : (metaLookup != null ? metaLookup(kv.Key).Style : "balanced");
                int seed = cfg != null ? cfg.BotRngSeed
                    : (metaLookup != null ? metaLookup(kv.Key).Seed : kv.Key * 1009);
                string route = cfg != null ? cfg.RouteStrategy.ToString().ToLowerInvariant() : "auto";
                string displayName = cfg?.DisplayName ?? string.Empty;
                var tac = rt.Policy as TacticalDecisionService;
                string profileVersion = tac?.ValueProfile?.Profile?.ProfileVersion ?? "yc.value_profile.l3_20261214";
                var overrides = cfg?.EffectValueOverrides != null && cfg.EffectValueOverrides.Count > 0
                    ? new Dictionary<string, double>(cfg.EffectValueOverrides, StringComparer.Ordinal)
                    : new Dictionary<string, double>(StringComparer.Ordinal);
                string extraKey = BuildSeatExtraFingerprintKey(tac?.PolicyId ?? diff, overrides);
                string configFingerprint = tac != null
                    ? BotConfigResolver.ComputeConfigFingerprint(tac.ValueProfile?.Profile, tac.Options, string.Empty, tac.Version, extraKey)
                    : (rt.Policy?.PolicyId ?? string.Empty);

                dto.Seats.Add(new BotSeatSnapshotDto
                {
                    PlayerId = kv.Key,
                    DifficultyId = diff,
                    StyleId = style,
                    RouteStrategyId = route,
                    DisplayName = displayName,
                    EffectValueOverrides = overrides,
                    ValueProfileVersion = profileVersion,
                    ConfigFingerprint = configFingerprint,
                    StrategyVersion = rt.StrategicContext?.StrategyVersion ?? "yc.strategy.v1",
                    BotRngSeed = seed,
                    RandomState = rt.BotRandom?.State ?? 0UL,
                    SubmittedCommands = rt.SubmittedCommands,
                    MintedCommandSequence = rt.MintedCommandSequence,
                    StrategicContext = rt.StrategicContext,
                    OperationIntent = rt.OperationIntent,
                    Ledger = rt.Ledger
                });
            }
            return JsonConvert.SerializeObject(dto, Formatting.None);
        }

        public static BotMatchPersistenceDto Deserialize(string botStateJson)
        {
            if (string.IsNullOrWhiteSpace(botStateJson)) return null;
            return JsonConvert.DeserializeObject<BotMatchPersistenceDto>(botStateJson);
        }

        public static void RestoreSeatState(
            BotSeatRuntime runtime,
            BotSeatSnapshotDto snapshot,
            int? restoredStateRevision = null,
            int? maxEventSequence = null,
            int snapshotSchemaVersion = BotMatchPersistenceDto.CurrentSchemaVersion)
        {
            if (runtime == null || snapshot == null) return;
            if (snapshot.StrategicContext != null)
            {
                runtime.StrategicContext = snapshot.StrategicContext;
                if (runtime.StrategicContext.SeatPlayerId <= 0)
                    runtime.StrategicContext.SeatPlayerId = runtime.PlayerId;
                if (restoredStateRevision.HasValue && runtime.StrategicContext.LastUpdatedRevision > restoredStateRevision.Value)
                {
                    runtime.StrategicContext.LastUpdatedRevision = 0;
                    runtime.StrategicContext.Dirty = true;
                }
                var tac = runtime.Policy as TacticalDecisionService;
                string currentProfileVersion = tac?.ValueProfile?.Profile?.ProfileVersion;
                string extraKey = BuildSeatExtraFingerprintKey(tac?.PolicyId ?? snapshot.DifficultyId, snapshot.EffectValueOverrides);
                string currentFingerprint = tac != null
                    ? BotConfigResolver.ComputeConfigFingerprint(tac.ValueProfile?.Profile, tac.Options, string.Empty, tac.Version, extraKey)
                    : (runtime.Policy?.PolicyId ?? string.Empty);
                bool versionMismatch = !string.IsNullOrEmpty(currentProfileVersion) &&
                    !string.Equals(snapshot.ValueProfileVersion, currentProfileVersion, StringComparison.Ordinal);
                bool fingerprintMismatch = !string.IsNullOrEmpty(snapshot.ConfigFingerprint) &&
                    !string.IsNullOrEmpty(currentFingerprint) &&
                    !string.Equals(snapshot.ConfigFingerprint, currentFingerprint, StringComparison.Ordinal);
                if (versionMismatch || fingerprintMismatch)
                {
                    runtime.StrategicContext.LastUpdatedRevision = 0;
                    runtime.StrategicContext.DynamicBoardEngines = null;
                    runtime.StrategicContext.Dirty = true;
                }
            }
            if (snapshot.OperationIntent != null)
            {
                runtime.OperationIntent = snapshot.OperationIntent;
                if (runtime.OperationIntent.ConfirmedReceipts == null)
                    runtime.OperationIntent.ConfirmedReceipts = new List<ConfirmedPaymentReceipt>();
                if (runtime.OperationIntent.PendingCommands == null)
                    runtime.OperationIntent.PendingCommands = new List<PendingOperationStep>();
                if (restoredStateRevision.HasValue && runtime.OperationIntent.StartedRevision > restoredStateRevision.Value)
                {
                    runtime.OperationIntent.Clear();
                }
                else if (restoredStateRevision.HasValue)
                {
                    runtime.OperationIntent.ConfirmedReceipts.RemoveAll(r => r == null || r.ConfirmedAtRevision > restoredStateRevision.Value);
                    runtime.OperationIntent.PendingCommands.RemoveAll(p => p == null || p.SubmittedRevision > restoredStateRevision.Value);
                }

                // 兼容旧版存档（SchemaVersion < 2 或收据未记录 ReceiptSchemaVersion >= 2）：
                // 标记 NeedsOfficialReconcile=true，以便首次 ReconcileFromView 用正式投影幂等纠正可能双计的替代实付额；
                // 若历史投影已不可见，则保留明确的待核实状态供上层识别。
                bool isLegacyMatchSchema = snapshotSchemaVersion < BotMatchPersistenceDto.CurrentSchemaVersion;
                bool anyMarkedUnreconciled = false;
                for (int i = 0; i < runtime.OperationIntent.ConfirmedReceipts.Count; i++)
                {
                    var rec = runtime.OperationIntent.ConfirmedReceipts[i];
                    if (rec == null) continue;
                    if (rec.SubstituteResourceCostDelta == null)
                        rec.SubstituteResourceCostDelta = new AssetDelta();
                    if (rec.ConsumedItemIds == null)
                        rec.ConsumedItemIds = new List<string>();
                    if (isLegacyMatchSchema || rec.ReceiptSchemaVersion < ConfirmedPaymentReceipt.CurrentReceiptSchemaVersion)
                    {
                        rec.NeedsOfficialReconcile = true;
                        anyMarkedUnreconciled = true;
                    }
                }
                if (anyMarkedUnreconciled)
                {
                    runtime.OperationIntent.CommittedCost = runtime.OperationIntent.TryGetConfirmedPaidForRoot(
                        runtime.OperationIntent.RootEffectId, out var verifiedPaid)
                        ? verifiedPaid
                        : new AssetDelta();
                }
            }
            if (snapshot.Ledger != null)
            {
                runtime.Ledger = snapshot.Ledger;
                if (runtime.Ledger.ProcessedSettledUpdateIds == null)
                    runtime.Ledger.ProcessedSettledUpdateIds = new HashSet<string>(StringComparer.Ordinal);
                if (runtime.Ledger.Relations == null)
                    runtime.Ledger.Relations = new Dictionary<int, double>();
                if (maxEventSequence.HasValue && runtime.Ledger.LastProcessedEventSequence > maxEventSequence.Value)
                    runtime.Ledger.LastProcessedEventSequence = maxEventSequence.Value;
            }
            runtime.SubmittedCommands = snapshot.SubmittedCommands;
            runtime.MintedCommandSequence = snapshot.MintedCommandSequence;
            runtime.BotRandom = SerializableBotRandom.FromRawState(
                snapshot.RandomState,
                snapshot.BotRngSeed + Math.Max(0, snapshot.SubmittedCommands));
        }
        private static string BuildSeatExtraFingerprintKey(string policyId, Dictionary<string, double> effectOverrides)
        {
            if (effectOverrides == null || effectOverrides.Count == 0)
                return policyId ?? string.Empty;
            var sb = new System.Text.StringBuilder(policyId ?? string.Empty);
            sb.Append("|ov=");
            var keys = new List<string>(effectOverrides.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
            {
                string k = keys[i];
                if (i > 0) sb.Append(',');
                sb.Append(k).Append(':').Append(effectOverrides[k].ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }
    }
}
