using System;
using System.Collections.Generic;

namespace YC.AI.Contracts
{
    [Serializable]
    public sealed class InteractionValueUpdate
    {
        public int CounterpartyPlayerId;
        public int AffectedPlayerId;
        public double ImmediateNetValue;
        public int Round;
        public string SettledUpdateId = string.Empty;
        public List<string> CoverageGaps = new List<string>();
    }

    [Serializable]
    public sealed class InteractionLedger
    {
        public string LedgerVersion = "yc.ledger.v1";
        public string GameId = string.Empty;
        public int ObserverPlayerId = -1;
        public Dictionary<int, double> Relations = new Dictionary<int, double>();
        public HashSet<string> ProcessedSettledUpdateIds = new HashSet<string>(StringComparer.Ordinal);
        public int LastProcessedEventSequence = -1;
        public int UpdateCount;

        public double GetRelation(int counterpartyPlayerId)
        {
            return Relations != null && Relations.TryGetValue(counterpartyPlayerId, out double value) ? value : 0d;
        }
    }
}
