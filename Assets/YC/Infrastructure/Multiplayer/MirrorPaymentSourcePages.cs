using System;
using System.Collections.Generic;
using Mirror;
using YC.Application.Sessions;
using YC.Domain.Effects;
using YC.Domain.State;

namespace YC.Infrastructure.Multiplayer
{
    public sealed partial class MirrorCommandTransport
    {
        private readonly PaymentSourcePageCache paymentPages = new PaymentSourcePageCache();
        private readonly Dictionary<string, float> paymentPageRequestedAt = new Dictionary<string, float>(StringComparer.Ordinal);
        private string paymentPageScope = "";
        public event Action PaymentSourcePageAvailable;
        private string PaymentPageScope => transportGeneration + "|" + simulationOptions?.GameId + "|" +
            simulationOptions?.SimulationEpoch + "|" + simulationOptions?.MembershipVersion + "|" + clientConnectionToken;
        public PaymentSourceProjection ReadPaymentSourcePage(PaymentSourceQuery query)
        {
            if (!initialized || simulationCoordinator == null || simulationCoordinator.IsStopped || simulationCoordinator.RequiresRecovery ||
                IsRecoveringConfirmedPrefix || query?.PlayerId != localPlayerId || !PaymentSourcePageProtocol.Valid(query) ||
                mode == LaunchMode.Client && !NetworkClient.isConnected) return null;
            string scope = PaymentPageScope;
            if (paymentPageScope != scope)
            { paymentPages.Reset(); paymentPageRequestedAt.Clear(); paymentPageScope = scope; }
            var page = paymentPages.Read(scope, query); if (page != null) return page;
            string id = PaymentSourcePageProtocol.Id(query); float now = ReadUnscaledTime();
            if (paymentPageRequestedAt.TryGetValue(id, out float previous) && now - previous < 3f) return null;
            paymentPages.Retry(query);
            if (!paymentPages.Begin(scope, query)) return null;
            paymentPageRequestedAt[id] = now;
            var request = new PaymentSourcePageRequest { RequestId = id, Query = GameStateCloneService.DeepClone(query) };
            var coordinator = simulationCoordinator;
            // 每个副本查询自己的规则状态，UI 仍只接收本席位的付款来源。
            bool queued = coordinator.TryQueryPaymentSourcePage(localPlayerId, request, result => {
                if (!ReferenceEquals(coordinator, simulationCoordinator) || scope != PaymentPageScope) return;
                if (paymentPages.Accept(scope, result)) PaymentSourcePageAvailable?.Invoke();
            });
            if (!queued) paymentPages.Retry(query);
            return paymentPages.Read(scope, query);
        }
    }
}
