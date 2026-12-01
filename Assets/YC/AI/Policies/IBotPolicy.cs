using System.Collections.Generic;
using YC.AI.Contracts;

namespace YC.AI.Policies
{
    public interface IBotPolicy
    {
        string PolicyId { get; }
        string Version { get; }
        BotDecision SelectDecision(
            BotObservation observation,
            IReadOnlyList<BotCandidate> candidates,
            StrategicContext strategicContext,
            InteractionLedger ledger,
            CurrentOperationIntent operationIntent,
            System.Random botRandom);
    }
}
