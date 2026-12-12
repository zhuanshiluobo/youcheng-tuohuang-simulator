using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Cards;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.State;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Domain.Effects
{
    public sealed class OperationCandidateQuery
    {
        public const string Place = "influence.place.slot";
        public const string Remove = "influence.remove.target";
        public const string MoveSource = "influence.move.source";
        public const string MoveDestination = "influence.move.destination";
        public const string Replace = "influence.replace.target";
        public const string Upgrade = "enterprise.upgrade";
        public const string Special = "enterprise.special";

        public static bool Supports(string kind) => kind == Place || kind == Remove || kind == MoveSource ||
            kind == MoveDestination || kind == Replace || kind == Upgrade || kind == Special;
        public CandidatePolicyRegistry Policies { get; } = new CandidatePolicyRegistry();
        private sealed class PersistentPolicy
        {
            internal string Subscription, Ability, Kind;
            internal Func<GameState, CandidateSetDraft, string, IList<CandidatePatch>> Handler;
        }
        private readonly List<PersistentPolicy> persistent = new List<PersistentPolicy>();
        public bool Has(string kind) => Policies.HasMatchingRegistration(kind) || persistent.Exists(policy => policy.Kind == kind);

        public void RegisterPersistentPolicy(string subscription, string ability, string kind,
            Func<GameState, CandidateSetDraft, string, IList<CandidatePatch>> handler)
        {
            if (persistent.Exists(policy => policy.Subscription == subscription)) throw new InvalidOperationException("candidate_policy_duplicate");
            persistent.Add(new PersistentPolicy { Subscription = subscription, Ability = ability, Kind = kind, Handler = handler });
        }

        private CandidatePolicyRegistry ActivePolicies(GameState state, int playerId, string kind)
        {
            var registrations = Policies;
            foreach (var policy in persistent.Where(value => value.Kind == kind))
            foreach (var item in state.ItemZones.Items)
            {
                string itemId = item.ItemId;
                if (item?.ControllerSubject.Kind != ItemSubjectKind.Player || item.ControllerSubject.PlayerId != playerId ||
                    !CharacterLifecycleService.IsSubscriptionActive(state, itemId, policy.Ability)) continue;
                if (registrations == Policies)
                {
                    registrations = new CandidatePolicyRegistry();
                    registrations.RegisterSortPolicy(new CandidateSortPolicy(kind, id => Policies.GetSortKey(kind, id)));
                    foreach (var global in Policies.GetMatching(kind)) registrations.Register(global);
                }
                registrations.Register(new CandidatePolicyRegistration(policy.Subscription + ":" + itemId, kind,
                    ctx => policy.Handler(ctx.State, ctx.Draft, itemId), sourceContentInstanceId: itemId, sourceAbilityId: policy.Ability));
            }
            return registrations;
        }

        public List<string> Apply(EffectExecutionContext context, string kind, IEnumerable<string> legal,
            string sourceItemId = "", int targetPlayerId = 0, List<NormalizedValue> specialOptions = null,
            IEnumerable<string> defaultCandidates = null, int executingPlayerOverride = 0)
            => Apply(context.State, context.Node, executingPlayerOverride > 0 ? executingPlayerOverride : context.Node.PlayerId,
                kind, legal, sourceItemId, targetPlayerId, specialOptions, defaultCandidates);

        public List<string> Apply(GameState state, EffectNodeRuntimeState node, int executingPlayerId, string kind,
            IEnumerable<string> legal, string sourceItemId = "", int targetPlayerId = 0, List<NormalizedValue> specialOptions = null,
            IEnumerable<string> defaultCandidates = null)
        {
            var pool = legal as List<string> ?? legal.ToList();
            var defaults = defaultCandidates == null ? pool : (defaultCandidates as List<string> ?? defaultCandidates.ToList());
            if (pool.Count == 0 || !Has(kind)) return defaults;
            var registrations = ActivePolicies(state, executingPlayerId, kind);
            if (!registrations.HasMatchingRegistration(kind)) return defaults;
            var facts = Object("stateRevision", NormalizedValue.CreateInteger(state.EffectRuntime.StateRevision),
                "effectTypeId", NormalizedValue.CreateString(node.EffectTypeId),
                "sourceId", NormalizedValue.CreateString(node.SourceId), "sourceItemId", NormalizedValue.CreateString(sourceItemId),
                "targetPlayerId", NormalizedValue.CreateInteger(targetPlayerId == 0 ? executingPlayerId : targetPlayerId),
                "reasonId", NormalizedValue.CreateString(Text(node.NormalizedArguments, "reasonId")),
                "causeKind", NormalizedValue.CreateString(Text(node.NormalizedArguments, "causeKind")),
                "itemTypeId", NormalizedValue.CreateString(Text(node.NormalizedArguments, "itemTypeId")));
            var draft = new CandidateSetDraft {
                CandidateSetId = StableIdFactory.Create("candidate", state.GameId, node.EffectId, kind, sourceItemId,
                    executingPlayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    state.EffectRuntime.StateRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Version = 1, CandidateKind = kind, SourceEffectId = node.EffectId, ExecutingPlayerId = executingPlayerId,
                CandidatePoolIds = pool, DefaultCandidateIds = defaults, CurrentIds = new List<string>(defaults), Context = facts, SpecialOptions = specialOptions
            };
            var result = new CandidateSetResolver().Resolve(state, draft, registrations);
            if (!result.Succeeded) throw new InvalidOperationException(result.FaultCode + ":" + result.Diagnostic);
            return result.FinalCandidateIds.ToList();
        }
    }
}
