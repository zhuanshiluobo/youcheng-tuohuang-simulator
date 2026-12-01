using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using YC.AI.Contracts;
using YC.AI.Coordination;

namespace YC.AI.Persistence
{
    [Serializable]
    public sealed class BotSeatSnapshotDto
    {
        public int PlayerId;
        public string DifficultyId = "hard";
        public string StyleId = "balanced";
        public string ValueProfileVersion = "yc.value_profile.v1";
        public string StrategyVersion = "yc.strategy.v1";
        public int BotRngSeed;
        public int SubmittedCommands;
        public StrategicContext StrategicContext;
        public CurrentOperationIntent OperationIntent;
        public InteractionLedger Ledger;
    }

    [Serializable]
    public sealed class BotMatchPersistenceDto
    {
        public int SchemaVersion = 1;
        public string GameId = string.Empty;
        public List<BotSeatSnapshotDto> Seats = new List<BotSeatSnapshotDto>();
    }

    /// <summary>
    /// P7 人机私有状态持久化（随单文件存档 BotStateJson 保存与恢复）：
    /// 保存参数包版本、长期上下文、当前操作意图、关系账本及已处理结算位置；
    /// 严禁广播至公网状态。
    /// </summary>
    public static class BotPersistenceState
    {
        public static string Serialize(string gameId, BotSeatCoordinator coordinator, Func<int, (string Diff, string Style, int Seed)> metaLookup = null)
        {
            if (coordinator == null || coordinator.Seats.Count == 0) return null;
            var dto = new BotMatchPersistenceDto
            {
                GameId = gameId ?? string.Empty
            };
            foreach (var kv in coordinator.Seats)
            {
                var rt = kv.Value;
                var meta = metaLookup != null ? metaLookup(kv.Key) : (rt.Policy?.PolicyId ?? "hard", "balanced", kv.Key * 1009);
                dto.Seats.Add(new BotSeatSnapshotDto
                {
                    PlayerId = kv.Key,
                    DifficultyId = meta.Item1,
                    StyleId = meta.Item2,
                    ValueProfileVersion = "yc.value_profile.v1",
                    StrategyVersion = rt.StrategicContext?.StrategyVersion ?? "yc.strategy.v1",
                    BotRngSeed = meta.Item3,
                    SubmittedCommands = rt.SubmittedCommands,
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

        public static void RestoreSeatState(BotSeatRuntime runtime, BotSeatSnapshotDto snapshot)
        {
            if (runtime == null || snapshot == null) return;
            if (snapshot.StrategicContext != null) runtime.StrategicContext = snapshot.StrategicContext;
            if (snapshot.OperationIntent != null) runtime.OperationIntent = snapshot.OperationIntent;
            if (snapshot.Ledger != null)
            {
                runtime.Ledger = snapshot.Ledger;
                if (runtime.Ledger.ProcessedSettledUpdateIds == null)
                    runtime.Ledger.ProcessedSettledUpdateIds = new HashSet<string>(StringComparer.Ordinal);
                if (runtime.Ledger.Relations == null)
                    runtime.Ledger.Relations = new Dictionary<int, double>();
            }
            runtime.SubmittedCommands = snapshot.SubmittedCommands;
            runtime.BotRandom = new Random(snapshot.BotRngSeed + Math.Max(0, snapshot.SubmittedCommands));
        }
    }
}
