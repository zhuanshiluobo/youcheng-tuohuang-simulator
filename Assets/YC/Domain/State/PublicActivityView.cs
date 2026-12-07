using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Rules;

namespace YC.Domain.State
{
    public static class PublicActivityKind
    {
        public const string None = "";
        public const string Preparation = "preparation";
        public const string Entrance = "entrance";
        public const string CharacterCover = "character_cover";
        public const string ResourceCollection = "resource_collection";
        public const string MainActionSelect = "main_action_select";
        public const string ActionWindowIdle = "action_window_idle";
        public const string BuildFacility = "build_facility";
        public const string MoveCity = "move_city";
        public const string Explore = "explore";
        public const string EventChoice = "event_choice";
        public const string InfluenceOperation = "influence_operation";
        public const string UseCharacterCard = "use_character_card";
        public const string EnterpriseUpgrade = "enterprise_upgrade";
        public const string EnterpriseSpecial = "enterprise_special";
        public const string QuickAction = "quick_action";
        public const string Cleanup = "cleanup";
        public const string CleanupEffect = "cleanup_effect";
        public const string WaitingResponse = "waiting_response";
        public const string ResolvingEffect = "resolving_effect";
    }

    [Serializable]
    public sealed class PublicActivityView
    {
        public string ActivityKind = string.Empty;
        public List<int> ActivePlayerIds = new List<int>();
        public int ActingPlayerId = -1;
        public int RespondingPlayerId = -1;
        public bool IsParallelWindow;
        public bool IsLocalCleanupWindow;
        public int LocalCleanupRequiredCount;
        public int LocalCleanupOptionalCount;
    }

    /// <summary>
    /// 从规则运行态投影仅含类别与玩家归属的公开活动摘要，严禁携带未揭示卡牌或实体身份。
    /// </summary>
    public static class PublicActivityProjector
    {
        public static PublicActivityView Project(GameState state, GameStateViewer viewer, GameStateView view = null)
        {
            var result = new PublicActivityView();
            if (state == null) return result;

            var runtime = state.EffectRuntime;
            bool useWindows = runtime != null && runtime.OperationWindowSchemaVersion > 0;
            IReadOnlyList<OperationWindowState> openWindows = useWindows
                ? OperationWindowService.ReadOpenWindows(state)
                : Array.Empty<OperationWindowState>();

            var openInteractions = CollectOpenInteractions(runtime);
            CollectActivePlayers(state, useWindows, openWindows, openInteractions, result.ActivePlayerIds);

            if (TryResolveThirdPartyResponse(state, useWindows, openWindows, openInteractions, result.ActivePlayerIds,
                out int actingOwnerId, out int respondingPlayerId))
            {
                result.ActingPlayerId = actingOwnerId;
                result.RespondingPlayerId = respondingPlayerId;
                result.ActivityKind = PublicActivityKind.WaitingResponse;
            }
            else if (result.ActivePlayerIds.Count == 1)
            {
                result.ActingPlayerId = result.ActivePlayerIds[0];
            }
            else if (result.ActivePlayerIds.Count > 1)
            {
                result.IsParallelWindow = true;
            }

            PopulateLocalCleanupCounts(state, viewer, view, useWindows, openWindows, result);

            if (string.IsNullOrEmpty(result.ActivityKind))
            {
                result.ActivityKind = ClassifyActivityKind(state, runtime, openWindows, openInteractions, result.ActingPlayerId);
            }

            return result;
        }

        private static List<InteractionRequest> CollectOpenInteractions(EffectRuntimeState runtime)
        {
            var list = new List<InteractionRequest>();
            if (runtime?.InteractionRequests == null) return list;
            for (int i = 0; i < runtime.InteractionRequests.Count; i++)
            {
                var request = runtime.InteractionRequests[i];
                if (request != null && request.Status == "open" && !request.IsInternalMainlineInteraction())
                {
                    list.Add(request);
                }
            }
            return list;
        }

        private static void CollectActivePlayers(
            GameState state,
            bool useWindows,
            IReadOnlyList<OperationWindowState> openWindows,
            IReadOnlyList<InteractionRequest> openInteractions,
            List<int> destination)
        {
            var seen = new HashSet<int>();
            if (useWindows)
            {
                if (openWindows.Count == 0) return;
                AddPlayersFromWindows(openWindows, true, seen, destination);
                if (destination.Count == 0)
                {
                    AddPlayersFromWindows(openWindows, false, seen, destination);
                }
                return;
            }

            for (int i = 0; i < openInteractions.Count; i++)
            {
                int playerId = openInteractions[i].AnsweringPlayerId;
                if (playerId > 0 && seen.Add(playerId)) destination.Add(playerId);
            }
            if (destination.Count == 0 && state.CurrentPlayerId > 0)
            {
                destination.Add(state.CurrentPlayerId);
            }
        }

        private static void AddPlayersFromWindows(
            IReadOnlyList<OperationWindowState> windows,
            bool useAvailable,
            HashSet<int> seen,
            List<int> destination)
        {
            for (int i = 0; i < windows.Count; i++)
            {
                var window = windows[i];
                var ids = useAvailable ? window?.AvailablePlayerIds : window?.AuthorizedPlayerIds;
                if (ids == null) continue;
                for (int j = 0; j < ids.Count; j++)
                {
                    int id = ids[j];
                    if (id > 0 && seen.Add(id)) destination.Add(id);
                }
            }
        }

        private static bool TryResolveThirdPartyResponse(
            GameState state,
            bool useWindows,
            IReadOnlyList<OperationWindowState> openWindows,
            IReadOnlyList<InteractionRequest> openInteractions,
            IReadOnlyList<int> activePlayerIds,
            out int mainOwnerPlayerId,
            out int respondingPlayerId)
        {
            mainOwnerPlayerId = -1;
            respondingPlayerId = -1;

            int candidateOwner = -1;
            if (useWindows)
            {
                var owners = new HashSet<int>();
                for (int i = 0; i < openWindows.Count; i++)
                {
                    var w = openWindows[i];
                    if (w == null) continue;
                    if (w.WindowKind != RoundMainlineNodeTypeIds.PlayerActionWindow &&
                        w.WindowKind != RoundMainlineNodeTypeIds.PlayerCleanupWindow)
                    {
                        continue;
                    }
                    if (w.AuthorizedPlayerIds != null)
                    {
                        for (int j = 0; j < w.AuthorizedPlayerIds.Count; j++)
                        {
                            if (w.AuthorizedPlayerIds[j] > 0) owners.Add(w.AuthorizedPlayerIds[j]);
                        }
                    }
                }
                if (owners.Count == 1) candidateOwner = owners.First();
            }
            else if (state.CurrentPlayerId > 0)
            {
                candidateOwner = state.CurrentPlayerId;
            }

            if (candidateOwner <= 0)
            {
                if (activePlayerIds.Count == 1) candidateOwner = activePlayerIds[0];
                else return false;
            }

            int responder = -1;
            for (int i = openInteractions.Count - 1; i >= 0; i--)
            {
                int answering = openInteractions[i].AnsweringPlayerId;
                if (answering > 0 && answering != candidateOwner)
                {
                    responder = answering;
                    break;
                }
            }

            if (responder <= 0 && state.PendingChoice != null && state.PendingChoice.IsValid() &&
                state.PendingChoice.PlayerId > 0 && state.PendingChoice.PlayerId != candidateOwner)
            {
                responder = state.PendingChoice.PlayerId;
            }
            if (responder <= 0 && state.PendingCardSession != null && state.PendingCardSession.IsValid() &&
                state.PendingCardSession.PlayerId > 0 && state.PendingCardSession.PlayerId != candidateOwner)
            {
                responder = state.PendingCardSession.PlayerId;
            }
            if (responder <= 0 && state.PendingCharacterEffect != null && state.PendingCharacterEffect.IsValid() &&
                state.PendingCharacterEffect.PlayerId > 0 && state.PendingCharacterEffect.PlayerId != candidateOwner)
            {
                responder = state.PendingCharacterEffect.PlayerId;
            }

            if (responder <= 0) return false;
            mainOwnerPlayerId = candidateOwner;
            respondingPlayerId = responder;
            return true;
        }

        private static void PopulateLocalCleanupCounts(
            GameState state,
            GameStateViewer viewer,
            GameStateView view,
            bool useWindows,
            IReadOnlyList<OperationWindowState> openWindows,
            PublicActivityView result)
        {
            if (viewer.Role != GameStateViewerRole.Player || viewer.PlayerId <= 0 || state.Phase != GamePhase.Cleanup)
                return;

            bool isLocalCleanup = useWindows
                ? openWindows.Any(w => w != null &&
                    w.WindowKind == RoundMainlineNodeTypeIds.PlayerCleanupWindow &&
                    w.AvailablePlayerIds != null &&
                    w.AvailablePlayerIds.Contains(viewer.PlayerId))
                : state.CurrentPlayerId == viewer.PlayerId;

            if (!isLocalCleanup) return;
            result.IsLocalCleanupWindow = true;

            int required = 0;
            int optional = 0;

            var window = SettlementHostProtocol.FindActiveWindow(state);
            if (window?.Context != null &&
                !window.IsClosed &&
                window.Context.Kind == SettlementEntryService.PlayerCleanup &&
                window.Context.PlayerId == viewer.PlayerId &&
                window.Entries != null)
            {
                for (int i = 0; i < window.Entries.Count; i++)
                {
                    var entry = window.Entries[i];
                    if (entry == null || entry.EntryKind != SettlementEntryService.CleanupOrder) continue;
                    bool isAvailable = entry.SettlementState == "available" ||
                        (entry.CleanupSource != null && !entry.CleanupSource.Sealed && entry.CleanupSource.ActiveInvocationId.Length == 0);
                    if (!isAvailable) continue;
                    if (entry.WholeEffectPolicy == SettlementWholeEffectPolicy.Required) required++;
                    else if (entry.WholeEffectPolicy == SettlementWholeEffectPolicy.Optional) optional++;
                }
            }

            if (required == 0 && optional == 0 && view?.CharacterSettlementOptions != null)
            {
                for (int i = 0; i < view.CharacterSettlementOptions.Count; i++)
                {
                    var option = view.CharacterSettlementOptions[i];
                    if (option == null ||
                        option.WindowId != view.ActiveSettlementWindowId ||
                        option.AnsweringPlayerId != viewer.PlayerId ||
                        option.EntryKind != SettlementEntryService.CleanupOrder ||
                        option.SettlementState != "available")
                    {
                        continue;
                    }
                    if (option.CanDeclineWholeEffect) optional++;
                    else required++;
                }
            }

            if (required == 0 &&
                view?.SettlementEndAction != null &&
                !view.SettlementEndAction.CanCloseCleanupWindow &&
                view.SettlementEndAction.CloseCleanupWindowReasonCode == "settlement_required_pending")
            {
                required = 1;
            }

            result.LocalCleanupRequiredCount = required;
            result.LocalCleanupOptionalCount = optional;
        }

        private static string ClassifyActivityKind(
            GameState state,
            EffectRuntimeState runtime,
            IReadOnlyList<OperationWindowState> openWindows,
            IReadOnlyList<InteractionRequest> openInteractions,
            int actingPlayerId)
        {
            if (state.Phase == GamePhase.Setup ||
                string.Equals(state.PreparationRuntime?.Stage, "middle", StringComparison.Ordinal) ||
                string.Equals(state.PreparationRuntime?.Stage, "confirming", StringComparison.Ordinal))
            {
                return PublicActivityKind.Preparation;
            }

            if (state.Phase == GamePhase.Entrance ||
                openWindows.Any(w => w != null &&
                    (w.WindowKind == RoundMainlineNodeTypeIds.PlayerEntrance ||
                     w.WindowKind == RoundMainlineNodeTypeIds.PlayerEntranceSetup)))
            {
                return PublicActivityKind.Entrance;
            }

            if (state.Phase == GamePhase.CharacterCover ||
                openWindows.Any(w => w != null && w.WindowKind == RoundMainlineNodeTypeIds.CharacterCover))
            {
                return PublicActivityKind.CharacterCover;
            }

            if (state.Phase == GamePhase.ResourceCollection ||
                openWindows.Any(w => w != null && w.WindowKind == RoundMainlineNodeTypeIds.Collection))
            {
                return PublicActivityKind.ResourceCollection;
            }

            if (actingPlayerId <= 0)
            {
                return PublicActivityKind.None;
            }

            var activeNodes = CollectActivePlayerNodes(runtime, actingPlayerId);
            var playerInteractions = CollectPlayerInteractions(openInteractions, actingPlayerId);
            var activePayments = CollectActivePreparedPayments(runtime, actingPlayerId);
            bool hasActiveCharacterUse = state.CharacterUses != null &&
                state.CharacterUses.Any(u => u != null && !u.Finished && !u.SelectionCancelled && u.ExecutingPlayerId == actingPlayerId);

            if (IsEnterpriseUpgradeActive(activeNodes, playerInteractions))
                return PublicActivityKind.EnterpriseUpgrade;

            if (IsEnterpriseSpecialActive(activeNodes, playerInteractions))
                return PublicActivityKind.EnterpriseSpecial;

            if (IsEventChoiceActive(state, actingPlayerId, activeNodes, playerInteractions))
                return PublicActivityKind.EventChoice;

            if (IsBuildFacilityActive(activeNodes, activePayments, playerInteractions))
                return PublicActivityKind.BuildFacility;

            if (IsMoveCityActive(activeNodes, activePayments, playerInteractions))
                return PublicActivityKind.MoveCity;

            if (IsExploreActive(activeNodes))
                return PublicActivityKind.Explore;

            if (IsInfluenceActive(activeNodes, activePayments))
                return PublicActivityKind.InfluenceOperation;

            if (IsCharacterUseActive(state, actingPlayerId, hasActiveCharacterUse, activeNodes, playerInteractions))
                return PublicActivityKind.UseCharacterCard;

            if (IsQuickActionActive(activeNodes))
                return PublicActivityKind.QuickAction;

            if (state.Phase == GamePhase.Cleanup ||
                openWindows.Any(w => w != null && w.WindowKind == RoundMainlineNodeTypeIds.PlayerCleanupWindow))
            {
                var window = SettlementHostProtocol.FindActiveWindow(state);
                return window != null && !window.IsClosed && !string.IsNullOrEmpty(window.ActiveTargetEffectId)
                    ? PublicActivityKind.CleanupEffect
                    : PublicActivityKind.Cleanup;
            }

            if (state.Phase == GamePhase.ActionRound1 ||
                state.Phase == GamePhase.ActionRound2 ||
                openWindows.Any(w => w != null && w.WindowKind == RoundMainlineNodeTypeIds.PlayerActionWindow))
            {
                bool hasBudget = new MainActionBudgetService().HasAvailableMainAction(state, actingPlayerId);
                return hasBudget ? PublicActivityKind.MainActionSelect : PublicActivityKind.ActionWindowIdle;
            }

            if (activeNodes.Count > 0 || playerInteractions.Count > 0)
            {
                return PublicActivityKind.ResolvingEffect;
            }

            return PublicActivityKind.None;
        }

        private static List<EffectNodeRuntimeState> CollectActivePlayerNodes(EffectRuntimeState runtime, int playerId)
        {
            var list = new List<EffectNodeRuntimeState>();
            if (runtime?.EffectNodes == null) return list;
            for (int i = 0; i < runtime.EffectNodes.Count; i++)
            {
                var node = runtime.EffectNodes[i];
                if (node == null || node.PlayerId != playerId) continue;
                if (node.Status != EffectNodeStatus.Ready &&
                    node.Status != EffectNodeStatus.Running &&
                    node.Status != EffectNodeStatus.Blocked)
                {
                    continue;
                }
                if (IsMainlineContainerNode(node.EffectTypeId)) continue;
                list.Add(node);
            }
            return list;
        }

        private static List<InteractionRequest> CollectPlayerInteractions(IReadOnlyList<InteractionRequest> openInteractions, int playerId)
        {
            var list = new List<InteractionRequest>();
            for (int i = 0; i < openInteractions.Count; i++)
            {
                var request = openInteractions[i];
                if (request.AnsweringPlayerId == playerId) list.Add(request);
            }
            return list;
        }

        private static List<PreparedActionPaymentContext> CollectActivePreparedPayments(EffectRuntimeState runtime, int playerId)
        {
            var list = new List<PreparedActionPaymentContext>();
            if (runtime?.EffectNodes == null) return list;
            for (int i = 0; i < runtime.EffectNodes.Count; i++)
            {
                var node = runtime.EffectNodes[i];
                if (node == null || node.PlayerId != playerId) continue;
                if (node.Status == EffectNodeStatus.Completed ||
                    node.Status == EffectNodeStatus.Failed ||
                    node.Status == EffectNodeStatus.Faulted)
                {
                    continue;
                }
                var payment = node.Payment;
                if (payment?.Preparation != null && !payment.IsCommitted)
                {
                    list.Add(payment.Preparation);
                }
            }
            return list;
        }

        private static bool IsMainlineContainerNode(string effectTypeId)
        {
            switch (effectTypeId)
            {
                case RoundMainlineNodeTypeIds.PlayerEntrance:
                case RoundMainlineNodeTypeIds.PlayerEntranceSetup:
                case RoundMainlineNodeTypeIds.RoundStarted:
                case RoundMainlineNodeTypeIds.CharacterCover:
                case RoundMainlineNodeTypeIds.PlayerActionWindow:
                case RoundMainlineNodeTypeIds.Collection:
                case RoundMainlineNodeTypeIds.PlayerCleanupWindow:
                case RoundMainlineNodeTypeIds.RoundEnded:
                case LuaDomainEffectTypeIds.OpenPlayerTaskGroup:
                case LuaDomainEffectTypeIds.ExecuteMainAction:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsEnterpriseUpgradeActive(
            IReadOnlyList<EffectNodeRuntimeState> nodes,
            IReadOnlyList<InteractionRequest> interactions)
        {
            for (int i = 0; i < interactions.Count; i++)
            {
                var r = interactions[i];
                if (r.InteractionTypeId == "enterprise.upgrade" || r.PromptKey == "enterprise.upgrade.choose")
                    return true;
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.EffectTypeId == LuaDomainEffectTypeIds.UpgradeEnterprise ||
                    n.EffectTypeId == EnterpriseDistinctUpgradeFlow.TypeId ||
                    n.EffectTypeId == EnterpriseEffectExecutor.UpgradeAllPlayersTypeId)
                {
                    return true;
                }
                if (n.EffectTypeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId &&
                    n.FlowStage == "upgrade")
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsEnterpriseSpecialActive(
            IReadOnlyList<EffectNodeRuntimeState> nodes,
            IReadOnlyList<InteractionRequest> interactions)
        {
            for (int i = 0; i < interactions.Count; i++)
            {
                var r = interactions[i];
                if (r.InteractionTypeId == "enterprise.special" ||
                    r.InteractionTypeId == "enterprise.special.group" ||
                    r.InteractionTypeId == "enterprise.special.order")
                {
                    return true;
                }
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.EffectTypeId == LuaDomainEffectTypeIds.ActivateEnterpriseSpecial ||
                    n.EffectTypeId == EnterpriseSpecialSelectionExecutor.ActivateAllTypeId ||
                    n.EffectTypeId == EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsEventChoiceActive(
            GameState state,
            int playerId,
            IReadOnlyList<EffectNodeRuntimeState> nodes,
            IReadOnlyList<InteractionRequest> interactions)
        {
            if (state.PendingChoice != null && state.PendingChoice.IsValid() && state.PendingChoice.PlayerId == playerId)
                return true;
            for (int i = 0; i < interactions.Count; i++)
            {
                var t = interactions[i].InteractionTypeId;
                if (t == EventCardEffectExecutor.OptionInteractionTypeId ||
                    t == EventCardEffectExecutor.InfluenceInteractionTypeId)
                {
                    return true;
                }
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].EffectTypeId == EventCardEffectTypeIds.Resolve) return true;
            }
            return false;
        }

        private static bool IsBuildFacilityActive(
            IReadOnlyList<EffectNodeRuntimeState> nodes,
            IReadOnlyList<PreparedActionPaymentContext> payments,
            IReadOnlyList<InteractionRequest> interactions)
        {
            for (int i = 0; i < payments.Count; i++)
            {
                if (payments[i].ActionKind == "build") return true;
            }
            for (int i = 0; i < interactions.Count; i++)
            {
                var t = interactions[i].InteractionTypeId;
                if (t == FacilitySelectionEffectExecutor.NormalBuildInteractionType ||
                    t == FacilityEntryEffectTypeIds.InteractionType)
                {
                    return true;
                }
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                var n = nodes[i];
                if (n.EffectTypeId == FacilityEntryEffectTypeIds.Build ||
                    n.EffectTypeId == LuaDomainEffectTypeIds.MainActionBuild ||
                    n.EffectTypeId == FacilityEntryEffectTypeIds.Activate ||
                    n.EffectTypeId == FacilityBuildEffectExecutor.PaymentTypeId ||
                    n.EffectTypeId == FacilitySelectionEffectExecutor.PanelTypeId ||
                    FacilityBuildContract.IsSelectionOwner(n))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsMoveCityActive(
            IReadOnlyList<EffectNodeRuntimeState> nodes,
            IReadOnlyList<PreparedActionPaymentContext> payments,
            IReadOnlyList<InteractionRequest> interactions)
        {
            for (int i = 0; i < payments.Count; i++)
            {
                if (payments[i].ActionKind == "city_move") return true;
            }
            for (int i = 0; i < interactions.Count; i++)
            {
                if (interactions[i].InteractionTypeId == CityMoveEffectExecutor.TargetInteractionTypeId) return true;
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                var t = nodes[i].EffectTypeId;
                if (t == CityMoveEffectTypeIds.Move || t == LuaDomainEffectTypeIds.MainActionMoveCity)
                    return true;
            }
            return false;
        }

        private static bool IsExploreActive(IReadOnlyList<EffectNodeRuntimeState> nodes)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].EffectTypeId == ExplorationEffectTypeIds.Explore) return true;
            }
            return false;
        }

        private static bool IsInfluenceActive(
            IReadOnlyList<EffectNodeRuntimeState> nodes,
            IReadOnlyList<PreparedActionPaymentContext> payments)
        {
            for (int i = 0; i < payments.Count; i++)
            {
                if (payments[i].ActionKind == "deploy") return true;
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                switch (nodes[i].EffectTypeId)
                {
                    case EffectTypeIds.PlaceInfluence:
                    case EffectTypeIds.RemoveInfluence:
                    case EffectTypeIds.MoveInfluence:
                    case EffectTypeIds.ReplaceInfluence:
                    case LuaDomainEffectTypeIds.PlaceRoad:
                    case LuaDomainEffectTypeIds.MainActionDeploy:
                    case LuaDomainEffectTypeIds.OperateToken:
                        return true;
                }
            }
            return false;
        }

        private static bool IsCharacterUseActive(
            GameState state,
            int playerId,
            bool hasActiveCharacterUse,
            IReadOnlyList<EffectNodeRuntimeState> nodes,
            IReadOnlyList<InteractionRequest> interactions)
        {
            if (hasActiveCharacterUse) return true;
            if (state.PendingCharacterEffect != null && state.PendingCharacterEffect.IsValid() &&
                state.PendingCharacterEffect.PlayerId == playerId)
            {
                return true;
            }
            for (int i = 0; i < interactions.Count; i++)
            {
                var t = interactions[i].InteractionTypeId;
                if (t == LuaDomainEffectTypeIds.CharacterCardModeInteraction ||
                    t == CharacterLifecycleService.SecondModeInteractionTypeId ||
                    (!string.IsNullOrEmpty(t) && t.StartsWith("character.ability.", StringComparison.Ordinal)))
                {
                    return true;
                }
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                switch (nodes[i].EffectTypeId)
                {
                    case CharacterLifecycleService.UseTypeId:
                    case LuaDomainEffectTypeIds.ActivateCharacterEffect:
                    case LuaDomainEffectTypeIds.DispatchOperator:
                    case LuaDomainEffectTypeIds.MainActionDispatch:
                        return true;
                }
            }
            return false;
        }

        private static bool IsQuickActionActive(IReadOnlyList<EffectNodeRuntimeState> nodes)
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                switch (nodes[i].EffectTypeId)
                {
                    case AbilityActionExecutor.TypeId:
                    case AbilityActionExecutor.DirectTypeId:
                    case CharacterLifecycleService.QuickActionTypeId:
                    case LuaDomainEffectTypeIds.DeclareCityStyle:
                    case LuaDomainEffectTypeIds.MainActionSpecial:
                    case LuaDomainEffectTypeIds.SwitchDepartment:
                    case LuaDomainEffectTypeIds.ResourceSell:
                    case ContentTransactionEffectExecutor.Prefix + "activate_style":
                        return true;
                }
            }
            return false;
        }
    }
}
