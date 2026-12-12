using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Domain.Cards
{
    [Serializable]
    public sealed class CharacterSettlementOption
    {
        public string WindowId = string.Empty, LocalId = string.Empty, EntryKind = string.Empty, TargetEffectId = string.Empty, SettlementState = string.Empty;
        public long RegistrationSequence;
        public YC.Domain.Effects.CleanupSourceRequestRef CleanupRequest;
        public string RepeatPolicy = "once", ActiveInvocationId = "";
        public bool CanDeclineWholeEffect;
        public YC.Domain.Presentation.SettlementPresentationDefinition Presentation;
        public string SourceDefinitionId = string.Empty;
        public bool CanInspectSource;
        public YC.Domain.Presentation.GameplayTextRef DisabledReason;
        public string OptionId = string.Empty, InteractionId = string.Empty, OwnerEffectId = string.Empty, SourceItemId = string.Empty, TargetUseId = string.Empty, CandidateId = string.Empty;
        public int AnsweringPlayerId = -1, StateRevision, CandidateSetVersion, RequiredGoldVoucherAmount;
        public string TitleKey = string.Empty, DescriptionKey = string.Empty, DisabledReasonCode = string.Empty;
        public bool IsEnabled, VisibleToViewer;
    }

    public static class CharacterSettlementOptionQuery
    {
        public const string DoubleUseActionId = "character.grant_current_double_use";
        public static string OptionId(string ownerEffectId, string sourceItemId, string actionId) => StableIdFactory.Create("settlement_option", ownerEffectId, sourceItemId, actionId);
        public static bool IsInvoked(EffectNodeRuntimeState owner, string optionId) => Value(owner?.ContinuationData, "invokedOptionIds")?.Items.Any(value => value.StringValue == optionId) == true;
        public static IReadOnlyList<CharacterSettlementOption> GetOptions(GameState state, int viewerPlayerId, string currentUseId)
        {
            var result = new List<CharacterSettlementOption>();
            if (state?.EffectRuntime == null) return result;
            if (string.IsNullOrEmpty(currentUseId)) result.AddRange(YC.Domain.Effects.ContentLifecycleEffectExecutor.GetAwardOptions(state, viewerPlayerId));
            if (string.IsNullOrEmpty(currentUseId)) result.AddRange(CharacterContentEffectExecutor.GetCleanupOptions(state, viewerPlayerId));
            var use = state.CharacterUses.Find(value => value.UseId == currentUseId && value.ExecutingPlayerId == viewerPlayerId);
            if (use == null) return result;
            var owner = state.EffectRuntime.EffectNodes.Find(value => value.EffectId == use.OwnerEffectId);
            if (owner == null) return result;
            var request = state.EffectRuntime.InteractionRequests.LastOrDefault(value => value.OwnerEffectId == owner.EffectId && value.Status == "open" && value.InteractionTypeId == CharacterLifecycleService.ModeInteractionTypeId);
            var persistentZones = new HashSet<string>(state.ItemZones.Zones.Where(z => z.TemplateId == "core.zone.character_persistent").Select(z => z.ZoneId));
            foreach (var item in state.ItemZones.Items.Where(i => i.ControllerSubject.PlayerId == viewerPlayerId))
            {
                string optionId = OptionId(owner.EffectId, item.ItemId, DoubleUseActionId);
                bool invoked = IsInvoked(owner, optionId);
                if (!invoked && !persistentZones.Contains(item.ZoneId)) continue;
                var mode = CharacterLifecycleService.PersistentModes(state, item).FirstOrDefault(m => m.SettlementActionId == DoubleUseActionId);
                if (mode == null) continue;
                string reason = invoked ? "settlement_already_invoked" :
                    use.Finished || request == null || use.CompletedModes.Count > 0 ? "character_window_closed" :
                    state.Phase != YC.Domain.Rules.GamePhase.ActionRound1 && state.Phase != YC.Domain.Rules.GamePhase.ActionRound2 ? "wrong_phase" :
                    state.CurrentPlayerId != viewerPlayerId ? "not_current_player" : state.FindPlayer(viewerPlayerId).CharacterCardLockedThisTurn ? "character_action_round_locked" :
                    use.DoubleUseGranted || use.SourceConsumed ? "character_double_use_already_granted" :
                    CharacterLifecycleService.IsDoubleUseDisabled(owner) ? "character_double_use_disabled" :
                    use.CardInstanceId == item.ItemId ? "character_double_use_source_invalid" : "";
                result.Add(new CharacterSettlementOption { OptionId = optionId, InteractionId = request?.GetStableInteractionId() ?? "", OwnerEffectId = owner.EffectId,
                    SourceItemId = item.ItemId, TargetUseId = use.UseId, CandidateId = item.ItemId, AnsweringPlayerId = viewerPlayerId,
                    StateRevision = state.EffectRuntime.StateRevision, CandidateSetVersion = request?.CandidateSetVersion ?? 0,
                    TitleKey = mode.TitleKey, DescriptionKey = mode.DescriptionKey, DisabledReasonCode = reason, IsEnabled = reason.Length == 0, VisibleToViewer = true });
            }
            return result;
        }
    }
}
