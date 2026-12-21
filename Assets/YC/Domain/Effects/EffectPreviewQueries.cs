using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using YC.Domain.Cards;
using YC.Domain.Facilities;
using YC.Domain.State;

namespace YC.Domain.Effects
{
    public sealed partial class EffectRegistry
    {
        private Dictionary<string, IReadOnlyList<AbilitySourceDeclaration>> declarationsByDefinitionIndex;
        private IReadOnlyList<AbilitySourceDeclaration> cachedAllDeclarationsReadOnly;
        private readonly object previewIndexLock = new object();

        private readonly object previewResultCacheLock = new object();
        private readonly Dictionary<string, (bool Ok, IList<EffectSpec> S1, IList<EffectSpec> S2, IList<EffectSpec> S3, CharacterModeContract Contract)> previewResultCache =
            new Dictionary<string, (bool, IList<EffectSpec>, IList<EffectSpec>, IList<EffectSpec>, CharacterModeContract)>(StringComparer.Ordinal);
        private const int MaxPreviewResultCacheEntries = 4096;

        private readonly object valuationPreviewLock = new object();
        private readonly Dictionary<string, ValuationPreviewProvider> valuationPreviewProviders =
            new Dictionary<string, ValuationPreviewProvider>(StringComparer.Ordinal);
        private readonly Dictionary<string, (bool Ok, ValuationPreviewNode Node)> valuationPreviewCache =
            new Dictionary<string, (bool, ValuationPreviewNode)>(StringComparer.Ordinal);

        public void RegisterValuationPreview(string key, ValuationPreviewProvider provider, bool overwrite = false)
        {
            if (string.IsNullOrEmpty(key) || provider == null) return;
            lock (valuationPreviewLock)
            {
                if (!overwrite && valuationPreviewProviders.ContainsKey(key)) return;
                valuationPreviewProviders[key] = provider;
                valuationPreviewCache.Clear();
            }
        }

        public bool HasValuationPreview(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            lock (valuationPreviewLock)
            {
                return valuationPreviewProviders.ContainsKey(key);
            }
        }

        public bool TryPreviewStructuredValuation(
            GameState previewState,
            int playerId,
            string targetId,
            out ValuationPreviewNode preview,
            string sourceItemId = "",
            string activeFaceId = "",
            EffectSpec triggerSpec = null)
        {
            preview = null;
            if (previewState?.EffectRuntime == null || string.IsNullOrEmpty(targetId))
                return false;

            ValuationPreviewProvider provider;
            lock (valuationPreviewLock)
            {
                if (!valuationPreviewProviders.TryGetValue(targetId, out provider) || provider == null)
                    return false;
            }

            string trigType = triggerSpec?.EffectTypeId ?? string.Empty;
            string trigArgsDigest = triggerSpec?.NormalizedArguments != null
                ? triggerSpec.NormalizedArguments.ToDeterministicString()
                : string.Empty;
            string trigCtxDigest = triggerSpec?.ContinuationContext != null
                ? triggerSpec.ContinuationContext.ToDeterministicString()
                : string.Empty;
            string cacheKey = $"vp|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{playerId}|{targetId}|{sourceItemId ?? string.Empty}|{activeFaceId ?? string.Empty}|{trigType}|{trigArgsDigest}|{trigCtxDigest}";
            lock (valuationPreviewLock)
            {
                if (valuationPreviewCache.TryGetValue(cacheKey, out var cached))
                {
                    preview = cached.Node;
                    return cached.Ok;
                }
            }

            var qCtx = new ValuationPreviewQueryContext
            {
                State = previewState,
                PlayerId = playerId,
                TargetId = targetId,
                SourceItemId = sourceItemId ?? string.Empty,
                ActiveFaceId = activeFaceId ?? string.Empty,
                TriggerSpec = triggerSpec,
                ContinuationContext = triggerSpec?.ContinuationContext?.Clone()
            };

            ValuationPreviewNode resolved = null;
            bool ok = InvokeWithLuaMemoryGuard(previewState, () =>
            {
                if (provider(qCtx, out var node) && node != null && node.TryValidate(out _))
                {
                    resolved = node;
                }
                return Array.Empty<EffectSpec>();
            }, out _) && resolved != null;

            lock (valuationPreviewLock)
            {
                if (valuationPreviewCache.Count >= MaxPreviewResultCacheEntries)
                    valuationPreviewCache.Clear();
                valuationPreviewCache[cacheKey] = (ok, resolved);
            }

            preview = resolved;
            return ok;
        }

        private void EnsureDeclarationCacheBuiltLocked()
        {
            if (cachedAllDeclarationsReadOnly != null || !HasAbilityCatalog || abilityDeclarations == null)
                return;

            var allCloned = new List<AbilitySourceDeclaration>(abilityDeclarations.Count);
            var byDef = new Dictionary<string, List<AbilitySourceDeclaration>>(StringComparer.Ordinal);
            for (int i = 0; i < abilityDeclarations.Count; i++)
            {
                var src = abilityDeclarations[i];
                if (src == null) continue;
                var cloned = GameStateCloneService.DeepClone(src);
                allCloned.Add(cloned);
                if (string.IsNullOrEmpty(cloned.DefinitionId)) continue;
                if (!byDef.TryGetValue(cloned.DefinitionId, out var list))
                {
                    list = new List<AbilitySourceDeclaration>();
                    byDef[cloned.DefinitionId] = list;
                }
                list.Add(cloned);
            }

            cachedAllDeclarationsReadOnly = allCloned.AsReadOnly();
            declarationsByDefinitionIndex = byDef.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<AbilitySourceDeclaration>)kv.Value.AsReadOnly(), StringComparer.Ordinal);
        }

        private bool TryGetCachedPreview(string key, out (bool Ok, IList<EffectSpec> S1, IList<EffectSpec> S2, IList<EffectSpec> S3, CharacterModeContract Contract) cached)
        {
            lock (previewResultCacheLock)
            {
                return previewResultCache.TryGetValue(key, out cached);
            }
        }

        private void StoreCachedPreview(string key, bool ok, IList<EffectSpec> s1, IList<EffectSpec> s2 = null, IList<EffectSpec> s3 = null, CharacterModeContract contract = null)
        {
            if (!ok)
                return;
            lock (previewResultCacheLock)
            {
                if (previewResultCache.Count >= MaxPreviewResultCacheEntries)
                {
                    previewResultCache.Clear();
                }
                previewResultCache[key] = (ok, s1 ?? Array.Empty<EffectSpec>(), s2 ?? Array.Empty<EffectSpec>(), s3 ?? Array.Empty<EffectSpec>(), contract);
            }
        }

        public IReadOnlyList<AbilitySourceDeclaration> GetAbilityDeclarationsForDefinition(string definitionId)
        {
            if (string.IsNullOrEmpty(definitionId) || abilityDeclarations == null || abilityDeclarations.Count == 0)
            {
                return Array.Empty<AbilitySourceDeclaration>();
            }

            Dictionary<string, IReadOnlyList<AbilitySourceDeclaration>> index;
            lock (previewIndexLock)
            {
                EnsureDeclarationCacheBuiltLocked();
                index = declarationsByDefinitionIndex;
            }

            if (index != null)
            {
                return index.TryGetValue(definitionId, out var matched) ? matched : Array.Empty<AbilitySourceDeclaration>();
            }

            var fallback = new List<AbilitySourceDeclaration>();
            for (int i = 0; i < abilityDeclarations.Count; i++)
            {
                var d = abilityDeclarations[i];
                if (d != null && string.Equals(d.DefinitionId, definitionId, StringComparison.Ordinal))
                    fallback.Add(d);
            }
            return fallback;
        }

        public IReadOnlyList<AbilitySourceDeclaration> GetAllAbilityDeclarationsSummary()
        {
            if (abilityDeclarations == null || abilityDeclarations.Count == 0)
                return Array.Empty<AbilitySourceDeclaration>();

            lock (previewIndexLock)
            {
                EnsureDeclarationCacheBuiltLocked();
                if (cachedAllDeclarationsReadOnly != null)
                    return cachedAllDeclarationsReadOnly;
            }

            return abilityDeclarations.AsReadOnly();
        }

        public bool TryPreviewAbilityActionSpecs(
            GameState previewState,
            AbilitySourceRef sourceRef,
            string actionId,
            NormalizedValue normalizedArgs,
            out IList<EffectSpec> costSpecs,
            out IList<EffectSpec> bodySpecs,
            out IList<EffectSpec> afterSpecs)
        {
            costSpecs = Array.Empty<EffectSpec>();
            bodySpecs = Array.Empty<EffectSpec>();
            afterSpecs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || sourceRef == null || string.IsNullOrEmpty(actionId))
                return false;

            var decl = abilityDeclarations.FirstOrDefault(d =>
                d != null &&
                string.Equals(d.AbilityId, sourceRef.AbilityId, StringComparison.Ordinal) &&
                (string.IsNullOrEmpty(sourceRef.DefinitionId) || string.Equals(d.DefinitionId, sourceRef.DefinitionId, StringComparison.Ordinal)));
            var action = decl?.Actions?.FirstOrDefault(a => a != null && string.Equals(a.ActionId, actionId, StringComparison.Ordinal));
            if (action == null) return false;

            bool cacheable = normalizedArgs == null || normalizedArgs.Properties == null || normalizedArgs.Properties.Count == 0;
            string cacheKey = cacheable
                ? $"act|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{sourceRef.SourceKey}|{sourceRef.AbilityId}|{sourceRef.DefinitionId}|{sourceRef.ItemId}|{sourceRef.ActiveFaceId}|{sourceRef.AuthorizedPlayerId}|{actionId}"
                : string.Empty;
            if (cacheable && TryGetCachedPreview(cacheKey, out var cached))
            {
                costSpecs = cached.S1;
                bodySpecs = cached.S2;
                afterSpecs = cached.S3;
                return cached.Ok;
            }

            bool any = false;
            bool anyFailed = false;
            var args = normalizedArgs ?? NormalizedValue.CreateObject(new List<NormalizedValueEntry>());

            if (!string.IsNullOrEmpty(action.EntryCostRef) && abilityBodies.TryGetValue(action.EntryCostRef, out var costBody))
            {
                if (InvokeWithLuaMemoryGuard(previewState, () => costBody(new AbilityActionCallContext
                {
                    State = previewState,
                    SourceRef = sourceRef,
                    Action = action,
                    Arguments = args
                }), out var c))
                {
                    costSpecs = c;
                    any = true;
                }
                else
                {
                    anyFailed = true;
                }
            }

            if (!string.IsNullOrEmpty(action.BodyHandlerRef) && abilityBodies.TryGetValue(action.BodyHandlerRef, out var mainBody))
            {
                if (InvokeWithLuaMemoryGuard(previewState, () => mainBody(new AbilityActionCallContext
                {
                    State = previewState,
                    SourceRef = sourceRef,
                    Action = action,
                    Arguments = args
                }), out var b))
                {
                    bodySpecs = b;
                    any = true;
                }
                else
                {
                    anyFailed = true;
                }
            }

            if (!string.IsNullOrEmpty(action.EntryAfterEffectsRef) && abilityBodies.TryGetValue(action.EntryAfterEffectsRef, out var afterBody))
            {
                if (InvokeWithLuaMemoryGuard(previewState, () => afterBody(new AbilityActionCallContext
                {
                    State = previewState,
                    SourceRef = sourceRef,
                    Action = action,
                    Arguments = args
                }), out var af))
                {
                    afterSpecs = af;
                    any = true;
                }
                else
                {
                    anyFailed = true;
                }
            }

            if (cacheable && any && !anyFailed)
                StoreCachedPreview(cacheKey, any, costSpecs, bodySpecs, afterSpecs);
            return any;
        }

        public bool TryPreviewAbilityBodyByHandlerRef(
            GameState previewState,
            string handlerRef,
            int playerId,
            string itemId,
            NormalizedValue arguments,
            out IList<EffectSpec> specs)
        {
            specs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || string.IsNullOrEmpty(handlerRef))
                return false;

            string argKey = arguments == null ? string.Empty : arguments.ToDeterministicString();
            string cacheKey = $"hnd|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{handlerRef}|{playerId}|{itemId}|{argKey}";
            if (TryGetCachedPreview(cacheKey, out var cached))
            {
                specs = cached.S1;
                return cached.Ok;
            }

            if (!abilityBodies.TryGetValue(handlerRef, out var body) || body == null)
            {
                StoreCachedPreview(cacheKey, false, Array.Empty<EffectSpec>());
                return false;
            }

            var decl = abilityDeclarations?.FirstOrDefault(d =>
                d != null &&
                (string.Equals(d.HandlerRef, handlerRef, StringComparison.Ordinal) ||
                 (d.Actions != null && d.Actions.Any(a => a != null && string.Equals(a.BodyHandlerRef, handlerRef, StringComparison.Ordinal))) ||
                 (d.AllowedOperations != null && d.AllowedOperations.Contains("cleanup.defer:" + handlerRef))));

            var sourceRef = new AbilitySourceRef
            {
                SourceKey = "ai-preview-handler:" + handlerRef + ":" + (itemId ?? string.Empty),
                ItemId = itemId ?? string.Empty,
                DefinitionId = decl?.DefinitionId ?? string.Empty,
                AbilityId = decl?.AbilityId ?? handlerRef,
                ActiveFaceId = decl?.ActiveFaceId ?? string.Empty,
                DeclarationVersion = decl?.DeclarationVersion ?? string.Empty,
                AuthorizedPlayerId = playerId,
                AuthorizationRef = decl?.AuthorizationPolicy ?? string.Empty,
                EffectiveZoneId = decl?.EffectiveZones?.FirstOrDefault() ?? string.Empty
            };

            bool ok = InvokeWithLuaMemoryGuard(previewState, () => body(new AbilityActionCallContext
            {
                State = previewState,
                SourceRef = sourceRef,
                Arguments = arguments ?? NormalizedValue.CreateObject(new List<NormalizedValueEntry>())
            }), out specs);
            StoreCachedPreview(cacheKey, ok, specs);
            return ok;
        }

        public bool TryPreviewAuthorizedActionSpecs(
            GameState previewState,
            int playerId,
            string itemId,
            string actionId,
            out IList<EffectSpec> costSpecs,
            out IList<EffectSpec> bodySpecs,
            out IList<EffectSpec> afterSpecs)
        {
            costSpecs = Array.Empty<EffectSpec>();
            bodySpecs = Array.Empty<EffectSpec>();
            afterSpecs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || string.IsNullOrEmpty(actionId))
                return false;

            var item = !string.IsNullOrEmpty(itemId)
                ? previewState.ItemZones?.Items?.FirstOrDefault(i => i != null && string.Equals(i.ItemId, itemId, StringComparison.Ordinal))
                : null;
            string defId = item?.DefinitionId ?? string.Empty;

            var decl = abilityDeclarations?.FirstOrDefault(d =>
                d != null &&
                d.Actions != null &&
                d.Actions.Any(a => a != null && string.Equals(a.ActionId, actionId, StringComparison.Ordinal)) &&
                (string.IsNullOrEmpty(defId) || string.Equals(d.DefinitionId, defId, StringComparison.Ordinal)));

            if (decl == null)
                return false;

            var sourceRef = new AbilitySourceRef
            {
                SourceKey = "ai-preview-auth-action:" + actionId + ":" + (itemId ?? string.Empty),
                ItemId = itemId ?? string.Empty,
                DefinitionId = decl.DefinitionId ?? defId,
                AbilityId = decl.AbilityId ?? string.Empty,
                ActiveFaceId = decl.ActiveFaceId ?? string.Empty,
                DeclarationVersion = decl.DeclarationVersion ?? string.Empty,
                AuthorizedPlayerId = playerId,
                AuthorizationRef = decl.AuthorizationPolicy ?? string.Empty,
                EffectiveZoneId = decl.EffectiveZones?.FirstOrDefault() ?? string.Empty
            };

            return TryPreviewAbilityActionSpecs(previewState, sourceRef, actionId, null, out costSpecs, out bodySpecs, out afterSpecs);
        }

        public bool TryPreviewAbilitySourceHandlerSpecs(
            GameState previewState,
            string abilityId,
            int playerId,
            string itemId,
            string activeFaceId,
            out IList<EffectSpec> specs)
        {
            specs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || string.IsNullOrEmpty(abilityId))
                return false;

            string cacheKey = $"src|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{abilityId}|{playerId}|{itemId}|{activeFaceId}";
            if (TryGetCachedPreview(cacheKey, out var cached))
            {
                specs = cached.S1;
                return cached.Ok;
            }

            var decl = abilityDeclarations.FirstOrDefault(d => d != null && string.Equals(d.AbilityId, abilityId, StringComparison.Ordinal));
            if (decl == null || string.IsNullOrEmpty(decl.HandlerRef))
            {
                StoreCachedPreview(cacheKey, false, Array.Empty<EffectSpec>());
                return false;
            }

            if (!abilityBodies.TryGetValue(decl.HandlerRef, out var body))
            {
                StoreCachedPreview(cacheKey, false, Array.Empty<EffectSpec>());
                return false;
            }

            var sourceRef = new AbilitySourceRef
            {
                SourceKey = "ai-preview:" + abilityId + ":" + (itemId ?? string.Empty),
                ItemId = itemId ?? string.Empty,
                DefinitionId = decl.DefinitionId,
                AbilityId = decl.AbilityId,
                ActiveFaceId = activeFaceId ?? decl.ActiveFaceId ?? string.Empty,
                DeclarationVersion = decl.DeclarationVersion,
                AuthorizedPlayerId = playerId,
                AuthorizationRef = decl.AuthorizationPolicy,
                EffectiveZoneId = decl.EffectiveZones.FirstOrDefault() ?? string.Empty
            };

            bool ok = InvokeWithLuaMemoryGuard(previewState, () => body(new AbilityActionCallContext
            {
                State = previewState,
                SourceRef = sourceRef,
                Arguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>())
            }), out specs);
            StoreCachedPreview(cacheKey, ok, specs);
            return ok;
        }

        public bool TryPreviewCharacterModeSpecs(
            GameState previewState,
            int playerId,
            string cardInstanceId,
            string abilityId,
            out CharacterModeContract contract,
            out IList<EffectSpec> immediateSpecs,
            out IList<EffectSpec> cleanupSpecs)
        {
            contract = null;
            immediateSpecs = Array.Empty<EffectSpec>();
            cleanupSpecs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || string.IsNullOrEmpty(abilityId))
                return false;

            string cacheKey = $"char|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{playerId}|{cardInstanceId}|{abilityId}";
            if (TryGetCachedPreview(cacheKey, out var cached))
            {
                contract = cached.Contract;
                immediateSpecs = cached.S1;
                cleanupSpecs = cached.S2;
                return cached.Ok;
            }

            CharacterAbilityContracts.TryGetValue(abilityId, out contract);
            if (!CharacterActivationSubscriptions.TryGetValue(abilityId, out var subscriptionId) || string.IsNullOrEmpty(subscriptionId))
            {
                return false;
            }

            string effectiveCardId = string.IsNullOrEmpty(cardInstanceId)
                ? ("ai-preview-item:" + abilityId)
                : cardInstanceId;

            var ownerNode = new EffectNodeRuntimeState
            {
                EffectId = "ai-preview-char-" + abilityId,
                PlayerId = playerId,
                EffectTypeId = CharacterAbilityEffectExecutor.ActivationEffectTypeId,
                NormalizedArguments = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry
                    {
                        Name = "cardInstanceId",
                        Value = NormalizedValue.CreateStableReference("item", effectiveCardId)
                    }
                })
            };

            bool ok = false;
            bool anyFailed = false;
            var primaryReg = FindEventHandler(subscriptionId);
            if (primaryReg != null)
            {
                var ev = new RuleEvent
                {
                    EventId = "ai-preview-ev-" + abilityId,
                    EventType = CharacterAbilityEffectExecutor.CharacterEffectActivatedEventType,
                    RouteKey = abilityId,
                    PlayerId = playerId,
                    OwnerNodeId = ownerNode.EffectId,
                    SourceEffectId = ownerNode.EffectId,
                    TargetEntityId = effectiveCardId,
                    Payload = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                    {
                        new NormalizedValueEntry { Name = "abilityId", Value = NormalizedValue.CreateString(abilityId) },
                        new NormalizedValueEntry { Name = "cardInstanceId", Value = NormalizedValue.CreateStableReference("item", effectiveCardId) },
                        new NormalizedValueEntry { Name = "cardInstanceRef", Value = NormalizedValue.CreateStableReference("character_card", effectiveCardId) },
                        new NormalizedValueEntry { Name = "sourceItemId", Value = NormalizedValue.CreateStableReference("item", effectiveCardId) }
                    }),
                    HostOnlyPayload = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                    {
                        new NormalizedValueEntry { Name = "cardInstanceRef", Value = NormalizedValue.CreateStableReference("character_card", effectiveCardId) }
                    })
                };
                if (InvokeWithLuaMemoryGuard(previewState,
                    () => primaryReg.Handler(new EffectEventHandlerContext(previewState, ev, ownerNode, primaryReg)),
                    out var imm))
                {
                    immediateSpecs = imm;
                    ok = true;
                }
                else
                {
                    anyFailed = true;
                }
            }

            CharacterCleanupPreviewHandlers.TryGetValue(abilityId, out var directCleanupPreview);
            var cleanupReg = FindEventHandler(subscriptionId + ".cleanup");
            if (directCleanupPreview != null || cleanupReg != null)
            {
                var cleanEv = new RuleEvent
                {
                    EventId = "ai-preview-cleanup-" + abilityId,
                    EventType = "PlayerCleanupStarted",
                    RouteKey = "*",
                    PlayerId = playerId,
                    OwnerNodeId = ownerNode.EffectId,
                    SourceEffectId = ownerNode.EffectId,
                    Payload = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                    {
                        new NormalizedValueEntry { Name = "abilityId", Value = NormalizedValue.CreateString(abilityId) },
                        new NormalizedValueEntry { Name = "cardInstanceRef", Value = NormalizedValue.CreateStableReference("item", effectiveCardId) },
                        new NormalizedValueEntry { Name = "sourceItemId", Value = NormalizedValue.CreateStableReference("item", effectiveCardId) }
                    }),
                    HostOnlyPayload = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                    {
                        new NormalizedValueEntry { Name = "cardInstanceRef", Value = NormalizedValue.CreateStableReference("item", effectiveCardId) }
                    })
                };
                Func<IList<EffectSpec>> invokeCleanup = directCleanupPreview != null
                    ? (Func<IList<EffectSpec>>)(() => directCleanupPreview(new EffectEventHandlerContext(previewState, cleanEv, ownerNode, cleanupReg)))
                    : (() => cleanupReg.Handler(new EffectEventHandlerContext(previewState, cleanEv, ownerNode, cleanupReg)));
                if (InvokeWithLuaMemoryGuard(previewState, invokeCleanup, out var cln))
                {
                    cleanupSpecs = cln;
                    ok = true;
                }
                else
                {
                    anyFailed = true;
                }
            }

            if (ok && !anyFailed)
                StoreCachedPreview(cacheKey, ok, immediateSpecs, cleanupSpecs, contract: contract);
            return ok;
        }

        public bool HasCharacterPersistentEventObserver(string abilityId, string eventType)
        {
            if (string.IsNullOrEmpty(abilityId) || string.IsNullOrEmpty(eventType))
                return false;
            if (HasEventHandler(abilityId + ".persistent." + eventType))
                return true;
            if (!CharacterActivationSubscriptions.TryGetValue(abilityId, out var subscriptionId) ||
                string.IsNullOrEmpty(subscriptionId))
            {
                return false;
            }
            return FindEventHandler(subscriptionId + ".observe." + eventType) != null;
        }

        public bool TryPreviewResourceScoringModifiers(
            GameState previewState,
            int playerId,
            out List<(string ResourceType, int Units, int Points)> entries)
        {
            entries = null;
            if (previewState?.EffectRuntime == null || playerId <= 0)
                return false;

            string resPerm = YC.Domain.Scoring.ScoringModifierProtocol.Permission(YC.Domain.Scoring.ScoringModifierProtocol.Resources);
            if (!ContainsAbilityDeclaration(d => d != null && d.Kind == "ruleQuery" && d.AllowedOperations != null && d.AllowedOperations.Contains(resPerm)))
                return false;

            YC.Domain.Scoring.ScoringModifierQueryService.Register(this);

            List<AbilitySourceRef> sources;
            try
            {
                sources = QuerySources(previewState, playerId, "ruleQuery", queryKind: YC.Domain.Scoring.ScoringModifierProtocol.QueryKind)
                    .Where(s => s != null && s.AuthorizedPlayerId == playerId)
                    .OrderBy(s => s.SourceKey, StringComparer.Ordinal)
                    .ToList();
            }
            catch
            {
                return false;
            }

            if (sources.Count == 0)
                return false;

            var resourceSources = new List<AbilitySourceRef>();
            foreach (var src in sources)
            {
                var decl = abilityDeclarations?.FirstOrDefault(d => d != null && string.Equals(d.AbilityId, src.AbilityId, StringComparison.Ordinal));
                if (decl?.AllowedOperations != null &&
                    decl.AllowedOperations.Contains(YC.Domain.Scoring.ScoringModifierProtocol.Permission(YC.Domain.Scoring.ScoringModifierProtocol.Resources)))
                {
                    resourceSources.Add(src);
                }
            }

            if (resourceSources.Count == 0)
                return false;

            var player = previewState.FindPlayer(playerId);
            if (player == null)
                return false;

            var runtime = previewState.EffectRuntime;
            int prevVersion = runtime.LuaMemoryProtocolVersion;
            bool hadMemories = runtime.LuaMemories != null && runtime.LuaMemories.Count > 0;
            List<LuaEntryMemoryState> prevMemories = hadMemories
                ? runtime.LuaMemories.Select(m => m == null ? null : new LuaEntryMemoryState
                {
                    EntryId = m.EntryId,
                    EntryPoint = m.EntryPoint,
                    ContentHash = m.ContentHash,
                    Value = m.Value?.Clone()
                }).ToList()
                : null;

            try
            {
                ExecutionWorkRetentionScope.NoteExternalStateCallback(previewState);
                using var queryScope = ReadOnlyStateQueryScope.Begin(previewState);

                var resValues = Enum.GetNames(typeof(YC.Domain.Rules.ResourceType))
                    .Select(name => new NormalizedValueEntry
                    {
                        Name = name,
                        Value = NormalizedValue.CreateInteger(player.Resources != null
                            ? player.Resources.Get((YC.Domain.Rules.ResourceType)Enum.Parse(typeof(YC.Domain.Rules.ResourceType), name))
                            : 0)
                    })
                    .ToList();

                var facts = ItemTransferEffectExecutor.Object(
                    "pass", NormalizedValue.CreateString(YC.Domain.Scoring.ScoringModifierProtocol.Resources),
                    "regionId", NormalizedValue.CreateString(string.Empty),
                    "playerId", NormalizedValue.CreateInteger(playerId),
                    "mapId", NormalizedValue.CreateString(previewState.MapId ?? string.Empty),
                    "resources", NormalizedValue.CreateObject(resValues));

                foreach (var src in resourceSources)
                {
                    var qCtx = new AbilityQueryContext
                    {
                        QueryKind = YC.Domain.Scoring.ScoringModifierProtocol.QueryKind,
                        Purpose = YC.Domain.Scoring.ScoringModifierProtocol.Resources,
                        QueryId = "ai-scoring-res-" + playerId + "-" + src.SourceKey,
                        FactsDigest = "ai-preview",
                        MapId = previewState.MapId ?? string.Empty,
                        ContentVersion = ContentPackHash,
                        StateRevision = runtime.StateRevision,
                        SubjectPlayerId = playerId,
                        SourceRef = src,
                        Facts = facts
                    };

                    foreach (var row in QueryRules(previewState, qCtx))
                    {
                        if (row?.Items?.Items == null) continue;
                        foreach (var item in row.Items.Items)
                        {
                            if (ItemTransferEffectExecutor.Text(item, "kind") != YC.Domain.Scoring.ScoringModifierProtocol.Resources)
                                continue;
                            if (ItemTransferEffectExecutor.Number(item, "playerId", -1) != playerId)
                                continue;

                            var parsed = new List<(string ResourceType, int Units, int Points)>();
                            var rawEntries = ItemTransferEffectExecutor.Value(item, "entries");
                            if (rawEntries?.Items != null)
                            {
                                foreach (var entry in rawEntries.Items)
                                {
                                    string rType = ItemTransferEffectExecutor.Text(entry, "resourceType");
                                    int units = ItemTransferEffectExecutor.Number(entry, "units", 0);
                                    int pts = ItemTransferEffectExecutor.Number(entry, "points", 0);
                                    if (!string.IsNullOrEmpty(rType) && units > 0 && pts > 0)
                                        parsed.Add((rType, units, pts));
                                }
                            }
                            entries = parsed;
                            return true;
                        }
                    }
                }
                return false;
            }
            catch
            {
                entries = null;
                return false;
            }
            finally
            {
                runtime.LuaMemoryProtocolVersion = prevVersion;
                if (hadMemories)
                {
                    runtime.LuaMemories = prevMemories;
                }
                else if (runtime.LuaMemories != null && runtime.LuaMemories.Count > 0)
                {
                    runtime.LuaMemories.Clear();
                }
            }
        }

        public bool TryPreviewEnterpriseAbilitySpecs(
            GameState previewState,
            int playerId,
            string enterpriseItemId,
            string abilityId,
            out IList<EffectSpec> specs)
        {
            specs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || EnterpriseDefinitions == null || string.IsNullOrEmpty(abilityId))
                return false;

            string cacheKey = $"ent|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{playerId}|{enterpriseItemId}|{abilityId}";
            if (TryGetCachedPreview(cacheKey, out var cached))
            {
                specs = cached.S1;
                return cached.Ok;
            }

            string effEntItemId = string.IsNullOrEmpty(enterpriseItemId)
                ? ("ai-preview-ent-item:" + abilityId)
                : enterpriseItemId;
            var ownerNode = new EffectNodeRuntimeState
            {
                EffectId = "ai-preview-ent-" + abilityId,
                PlayerId = playerId,
                EffectTypeId = "effect.enterprise.preview"
            };
            var ev = new RuleEvent
            {
                EventId = "ai-preview-ev-ent-" + abilityId,
                EventType = "EnterpriseSpecialEffectActivated",
                PlayerId = playerId,
                OwnerNodeId = ownerNode.EffectId,
                SourceEffectId = ownerNode.EffectId,
                TargetEntityId = effEntItemId,
                Payload = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry { Name = "abilityId", Value = NormalizedValue.CreateString(abilityId) },
                    new NormalizedValueEntry { Name = "enterpriseItemId", Value = NormalizedValue.CreateStableReference("item", effEntItemId) },
                    new NormalizedValueEntry { Name = "sourceItemId", Value = NormalizedValue.CreateStableReference("item", effEntItemId) }
                })
            };

            bool ok = InvokeWithLuaMemoryGuard(previewState,
                () => EnterpriseDefinitions.ResolveAbility(abilityId, new EffectEventHandlerContext(previewState, ev, ownerNode, null)),
                out specs);
            StoreCachedPreview(cacheKey, ok, specs);
            return ok;
        }

        public bool TryPreviewFacilityEntrySpecs(
            GameState previewState,
            int playerId,
            string facilityCardId,
            out IList<EffectSpec> specs,
            int? sourceSlotIndex = null)
        {
            specs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || string.IsNullOrEmpty(facilityCardId))
                return false;

            string slotKey = sourceSlotIndex.HasValue
                ? sourceSlotIndex.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : "-";
            string cacheKey = $"fac|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{playerId}|{facilityCardId}|{slotKey}";
            if (TryGetCachedPreview(cacheKey, out var cached))
            {
                specs = cached.S1;
                return cached.Ok;
            }

            if (!FacilityCardDatabase.TryGet(previewState, facilityCardId, out var def) || def == null)
            {
                StoreCachedPreview(cacheKey, false, Array.Empty<EffectSpec>());
                return false;
            }

            var regInfo = FacilityContentRegistrationCatalog.Create(def);
            if (!regInfo.HasEntryEffect)
            {
                StoreCachedPreview(cacheKey, true, Array.Empty<EffectSpec>());
                return true;
            }

            var reg = FindEventHandler(regInfo.SubscriptionId);
            if (reg == null && !string.IsNullOrEmpty(regInfo.RouteKey))
            {
                reg = FindEventHandler("content." + regInfo.RouteKey);
            }
            if (reg == null && !string.IsNullOrEmpty(regInfo.RouteKey))
            {
                string facIndexKey = CreateHandlerIndexKey(regInfo.EventType, regInfo.RouteKey, EffectHandlerRole.Primary);
                if (eventHandlerIndex.TryGetValue(facIndexKey, out var facList) && facList != null && facList.Count > 0)
                {
                    reg = facList[0];
                }
            }
            if (reg == null)
            {
                StoreCachedPreview(cacheKey, false, Array.Empty<EffectSpec>());
                return false;
            }

            var ownerNode = new EffectNodeRuntimeState
            {
                EffectId = "ai-preview-fac-" + facilityCardId,
                PlayerId = playerId,
                EffectTypeId = FacilityEntryEffectTypeIds.Build
            };
            var payloadEntries = new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry { Name = "facilityId", Value = NormalizedValue.CreateString(facilityCardId) },
                new NormalizedValueEntry { Name = "effectId", Value = NormalizedValue.CreateString(def.EffectId ?? string.Empty) }
            };
            if (sourceSlotIndex.HasValue)
            {
                payloadEntries.Add(new NormalizedValueEntry
                {
                    Name = "sourceSlotIndex",
                    Value = NormalizedValue.CreateInteger(sourceSlotIndex.Value)
                });
            }
            var ev = new RuleEvent
            {
                EventId = "ai-preview-ev-fac-" + facilityCardId,
                EventType = regInfo.EventType,
                RouteKey = regInfo.RouteKey,
                PlayerId = playerId,
                OwnerNodeId = ownerNode.EffectId,
                SourceEffectId = ownerNode.EffectId,
                TargetEntityId = facilityCardId,
                Payload = NormalizedValue.CreateObject(payloadEntries)
            };

            bool ok = InvokeWithLuaMemoryGuard(previewState,
                () => reg.Handler(new EffectEventHandlerContext(previewState, ev, ownerNode, reg)),
                out specs);
            StoreCachedPreview(cacheKey, ok, specs);
            return ok;
        }

        public bool TryPreviewEventCardSpecs(
            GameState previewState,
            int playerId,
            string eventCardId,
            string choiceId,
            string primaryInfluenceSlotId,
            out IList<EffectSpec> specs)
        {
            specs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || string.IsNullOrEmpty(eventCardId))
                return false;

            string cacheKey = $"ev|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{playerId}|{eventCardId}|{choiceId}|{primaryInfluenceSlotId}";
            if (TryGetCachedPreview(cacheKey, out var cached))
            {
                specs = cached.S1;
                return cached.Ok;
            }

            string routeKey = string.IsNullOrEmpty(choiceId)
                ? StableIdFactory.Create("event-choice-immediate", eventCardId)
                : EventCardOptionIdFactory.CreateChoice(eventCardId, choiceId);

            string indexKey = CreateHandlerIndexKey(EventCardEffectEventTypeIds.Resolved, routeKey, EffectHandlerRole.Primary);
            EffectEventHandlerRegistration reg = null;
            if (eventHandlerIndex.TryGetValue(indexKey, out var list) && list != null && list.Count > 0)
            {
                reg = list[0];
            }
            if (reg == null)
            {
                StoreCachedPreview(cacheKey, false, Array.Empty<EffectSpec>());
                return false;
            }

            var ownerNode = new EffectNodeRuntimeState
            {
                EffectId = "ai-preview-event-" + routeKey,
                PlayerId = playerId,
                EffectTypeId = EventCardEffectTypeIds.Resolve
            };
            var card = EventCardDatabase.Get(previewState, eventCardId);
            var ev = new RuleEvent
            {
                EventId = "ai-preview-ev-" + routeKey,
                EventType = EventCardEffectEventTypeIds.Resolved,
                RouteKey = routeKey,
                PlayerId = playerId,
                OwnerNodeId = ownerNode.EffectId,
                SourceEffectId = ownerNode.EffectId,
                Payload = NormalizedValue.CreateObject(new List<NormalizedValueEntry>
                {
                    new NormalizedValueEntry { Name = "cardId", Value = NormalizedValue.CreateString(eventCardId) },
                    new NormalizedValueEntry { Name = "choiceId", Value = NormalizedValue.CreateString(choiceId ?? string.Empty) },
                    new NormalizedValueEntry { Name = "optionId", Value = NormalizedValue.CreateString(string.IsNullOrEmpty(choiceId) ? string.Empty : routeKey) },
                    new NormalizedValueEntry { Name = "eventColor", Value = NormalizedValue.CreateString(card != null ? card.Color.ToString() : string.Empty) },
                    new NormalizedValueEntry { Name = "primaryInfluenceSlotId", Value = NormalizedValue.CreateString(primaryInfluenceSlotId ?? string.Empty) }
                })
            };

            bool ok = InvokeWithLuaMemoryGuard(previewState,
                () => reg.Handler(new EffectEventHandlerContext(previewState, ev, ownerNode, reg)),
                out specs);
            StoreCachedPreview(cacheKey, ok, specs);
            return ok;
        }

        /// <summary>
        /// 轻量非终局区域计分修正预览：跳过完整基线克隆与哈希校验，仅对活跃非公司自定义 scoringModifiers.v1 来源求值。
        /// </summary>
        public sealed class LightweightRegionScoringPreview
        {
            public string RegionId = string.Empty;
            public int ScoreValue;
            public Dictionary<int, int> EffectiveCounts = new Dictionary<int, int>();
            public Dictionary<int, int> CityCounts = new Dictionary<int, int>();
            public List<int> TieClaimPlayerIds = new List<int>();
            public Dictionary<int, int> TieWinValueDeltaByPlayer = new Dictionary<int, int>();
        }

        public bool TryPreviewRegionScoringModifiers(
            GameState previewState,
            YC.Domain.Maps.IMapQueryService mapQuery,
            out Dictionary<string, LightweightRegionScoringPreview> regionsById)
        {
            regionsById = null;
            if (previewState?.EffectRuntime == null || mapQuery?.Map?.Regions == null)
                return false;

            YC.Domain.Scoring.ScoringModifierQueryService.Register(this);

            List<AbilitySourceRef> sources;
            try
            {
                sources = QuerySources(previewState, -1, "ruleQuery", queryKind: YC.Domain.Scoring.ScoringModifierProtocol.QueryKind)
                    .Where(s => s != null && !string.Equals(s.DefinitionId, YC.Domain.Influence.CompanyInfluenceRules.ContractDefinitionId, StringComparison.Ordinal))
                    .OrderBy(s => s.SourceKey, StringComparer.Ordinal)
                    .ToList();
            }
            catch
            {
                return false;
            }

            if (sources.Count == 0)
                return false;

            var runtime = previewState.EffectRuntime;
            int prevVersion = runtime.LuaMemoryProtocolVersion;
            bool hadMemories = runtime.LuaMemories != null && runtime.LuaMemories.Count > 0;
            List<LuaEntryMemoryState> prevMemories = hadMemories
                ? runtime.LuaMemories.Select(m => m == null ? null : new LuaEntryMemoryState
                {
                    EntryId = m.EntryId,
                    EntryPoint = m.EntryPoint,
                    ContentHash = m.ContentHash,
                    Value = m.Value?.Clone()
                }).ToList()
                : null;

            try
            {
                ExecutionWorkRetentionScope.NoteExternalStateCallback(previewState);
                using var queryScope = ReadOnlyStateQueryScope.Begin(previewState);

                var declBySourceKey = new Dictionary<string, AbilitySourceDeclaration>(StringComparer.Ordinal);
                var influenceSources = new List<AbilitySourceRef>();
                var tieSources = new List<AbilitySourceRef>();
                var valueSources = new List<AbilitySourceRef>();
                foreach (var src in sources)
                {
                    var decl = abilityDeclarations?.FirstOrDefault(d => d != null && string.Equals(d.AbilityId, src.AbilityId, StringComparison.Ordinal));
                    if (decl == null || decl.AllowedOperations == null) continue;
                    declBySourceKey[src.SourceKey] = decl;
                    if (decl.AllowedOperations.Contains(YC.Domain.Scoring.ScoringModifierProtocol.Permission(YC.Domain.Scoring.ScoringModifierProtocol.Influence)))
                        influenceSources.Add(src);
                    if (decl.AllowedOperations.Contains(YC.Domain.Scoring.ScoringModifierProtocol.Permission(YC.Domain.Scoring.ScoringModifierProtocol.Tie)))
                        tieSources.Add(src);
                    if (decl.AllowedOperations.Contains(YC.Domain.Scoring.ScoringModifierProtocol.Permission(YC.Domain.Scoring.ScoringModifierProtocol.Value)))
                        valueSources.Add(src);
                }

                if (influenceSources.Count == 0 && tieSources.Count == 0 && valueSources.Count == 0)
                    return false;

                var orderedPlayers = previewState.Players?.Where(p => p != null && p.PlayerId > 0).OrderBy(p => p.PlayerId).ToList()
                    ?? new List<PlayerState>();
                var playerIds = orderedPlayers.Select(p => p.PlayerId).ToList();

                // 统计各区基础玩家影响力与公司契约影响力
                var physicalByRegion = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
                var companyRules = new YC.Domain.Influence.CompanyInfluenceRules(mapQuery);
                var contractPlayers = new List<int>();
                foreach (int pid in playerIds)
                {
                    if (YC.Domain.Influence.CompanyInfluenceRules.HasContract(previewState, pid))
                        contractPlayers.Add(pid);
                }

                if (YC.Domain.Items.ItemZoneLegacyProjection.IsActive(previewState))
                {
                    var itemQuery = new YC.Domain.Items.ItemZoneQuery();
                    foreach (var item in previewState.ItemZones.Items)
                    {
                        if (item == null || !itemQuery.IsInfluence(previewState, item.ItemId)) continue;
                        if (item.OwnerSubject == null || item.OwnerSubject.Kind != YC.Domain.Items.ItemSubjectKind.Player || item.OwnerSubject.PlayerId <= 0)
                            continue;
                        string regId = YC.Domain.Influence.InfluenceSubjectQuery.GetRegionId(previewState, item.ItemId);
                        if (string.IsNullOrEmpty(regId)) continue;
                        if (!physicalByRegion.TryGetValue(regId, out var counts))
                        {
                            counts = new Dictionary<int, int>();
                            physicalByRegion[regId] = counts;
                        }
                        int ownerPid = item.OwnerSubject.PlayerId;
                        counts[ownerPid] = counts.TryGetValue(ownerPid, out int cur) ? cur + 1 : 1;
                    }
                }
                else if (previewState.Map?.Influences != null)
                {
                    foreach (var inf in previewState.Map.Influences)
                    {
                        if (inf == null || inf.PlayerId <= 0) continue;
                        if (inf.OwnerSubject?.SubjectType == "company") continue;
                        var reg = mapQuery.Map.Regions.FirstOrDefault(r =>
                            r != null && ((!string.IsNullOrEmpty(inf.LocationId) && r.LocationIds != null && r.LocationIds.Contains(inf.LocationId)) ||
                                          (!string.IsNullOrEmpty(inf.RouteId) && r.RouteIds != null && r.RouteIds.Contains(inf.RouteId))));
                        if (reg == null) continue;
                        if (!physicalByRegion.TryGetValue(reg.RegionId, out var counts))
                        {
                            counts = new Dictionary<int, int>();
                            physicalByRegion[reg.RegionId] = counts;
                        }
                        counts[inf.PlayerId] = counts.TryGetValue(inf.PlayerId, out int cur) ? cur + 1 : 1;
                    }
                }

                var resultDict = new Dictionary<string, LightweightRegionScoringPreview>(StringComparer.Ordinal);
                foreach (var region in mapQuery.Map.Regions.OrderBy(r => r.RegionId, StringComparer.Ordinal))
                {
                    if (region == null || string.IsNullOrEmpty(region.RegionId)) continue;
                    var physCounts = new Dictionary<int, int>();
                    var cityCounts = new Dictionary<int, int>();
                    var effCounts = new Dictionary<int, int>();
                    physicalByRegion.TryGetValue(region.RegionId, out var regionPhys);

                    foreach (var pl in orderedPlayers)
                    {
                        int p = regionPhys != null && regionPhys.TryGetValue(pl.PlayerId, out int pc) ? pc : 0;
                        int comp = contractPlayers.Contains(pl.PlayerId)
                            ? companyRules.GetControlContribution(previewState, region.RegionId, pl.PlayerId)
                            : 0;
                        int c = !string.IsNullOrEmpty(pl.CityLocationId) && region.LocationIds != null && region.LocationIds.Contains(pl.CityLocationId) ? 2 : 0;
                        physCounts[pl.PlayerId] = p;
                        cityCounts[pl.PlayerId] = c;
                        effCounts[pl.PlayerId] = p + comp + c;
                    }

                    var itemPreview = new LightweightRegionScoringPreview
                    {
                        RegionId = region.RegionId,
                        ScoreValue = region.ScoreValue,
                        EffectiveCounts = effCounts,
                        CityCounts = cityCounts
                    };

                    if (influenceSources.Count > 0)
                    {
                        var infFacts = BuildLightweightRegionFacts(
                            YC.Domain.Scoring.ScoringModifierProtocol.Influence,
                            region.RegionId,
                            region.ScoreValue,
                            physCounts,
                            cityCounts,
                            effCounts,
                            Array.Empty<int>(),
                            -1,
                            string.Empty,
                            Array.Empty<(string SourceKey, string RuleId, int PlayerId)>());

                        foreach (var src in influenceSources)
                        {
                            try
                            {
                                var qCtx = new AbilityQueryContext
                                {
                                    QueryKind = YC.Domain.Scoring.ScoringModifierProtocol.QueryKind,
                                    Purpose = YC.Domain.Scoring.ScoringModifierProtocol.Influence,
                                    QueryId = "ai-scoring-inf-" + region.RegionId + "-" + src.SourceKey,
                                    FactsDigest = "ai-preview",
                                    MapId = previewState.MapId,
                                    ContentVersion = ContentPackHash,
                                    StateRevision = runtime.StateRevision,
                                    SubjectPlayerId = src.AuthorizedPlayerId,
                                    SourceRef = src,
                                    Facts = infFacts
                                };
                                foreach (var row in QueryRules(previewState, qCtx))
                                {
                                    if (row?.Items?.Items == null) continue;
                                    foreach (var item in row.Items.Items)
                                    {
                                        if (ItemTransferEffectExecutor.Text(item, "kind") != YC.Domain.Scoring.ScoringModifierProtocol.Influence)
                                            continue;
                                        int targetPid = ItemTransferEffectExecutor.Number(item, "playerId", -1);
                                        int delta = ItemTransferEffectExecutor.Number(item, "delta", 0);
                                        if (targetPid > 0 && delta != 0)
                                        {
                                            effCounts[targetPid] = (effCounts.TryGetValue(targetPid, out int v) ? v : 0) + delta;
                                            if (cityCounts.TryGetValue(targetPid, out int cw) && cw > 0)
                                                cityCounts[targetPid] = cw + delta;
                                        }
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    if (tieSources.Count > 0)
                    {
                        foreach (var src in tieSources)
                        {
                            int srcPid = src.AuthorizedPlayerId;
                            if (srcPid <= 0) continue;
                            int otherPid = playerIds.FirstOrDefault(id => id != srcPid);
                            if (otherPid <= 0) otherPid = srcPid + 1;
                            var probePositive = new[] { Math.Min(srcPid, otherPid), Math.Max(srcPid, otherPid) };
                            var tieFacts = BuildLightweightRegionFacts(
                                YC.Domain.Scoring.ScoringModifierProtocol.Tie,
                                region.RegionId,
                                region.ScoreValue,
                                physCounts,
                                cityCounts,
                                effCounts,
                                probePositive,
                                -1,
                                string.Empty,
                                Array.Empty<(string SourceKey, string RuleId, int PlayerId)>());

                            string claimedRuleId = string.Empty;
                            string claimedSourceKey = string.Empty;
                            try
                            {
                                var qCtx = new AbilityQueryContext
                                {
                                    QueryKind = YC.Domain.Scoring.ScoringModifierProtocol.QueryKind,
                                    Purpose = YC.Domain.Scoring.ScoringModifierProtocol.Tie,
                                    QueryId = "ai-scoring-tie-" + region.RegionId + "-" + src.SourceKey,
                                    FactsDigest = "ai-preview",
                                    MapId = previewState.MapId,
                                    ContentVersion = ContentPackHash,
                                    StateRevision = runtime.StateRevision,
                                    SubjectPlayerId = srcPid,
                                    SourceRef = src,
                                    Facts = tieFacts
                                };
                                foreach (var row in QueryRules(previewState, qCtx))
                                {
                                    if (row?.Items?.Items == null) continue;
                                    foreach (var item in row.Items.Items)
                                    {
                                        if (ItemTransferEffectExecutor.Text(item, "kind") != YC.Domain.Scoring.ScoringModifierProtocol.Tie)
                                            continue;
                                        int claimPid = ItemTransferEffectExecutor.Number(item, "playerId", -1);
                                        if (claimPid > 0)
                                        {
                                            if (!itemPreview.TieClaimPlayerIds.Contains(claimPid))
                                                itemPreview.TieClaimPlayerIds.Add(claimPid);
                                            if (claimPid == srcPid && string.IsNullOrEmpty(claimedRuleId))
                                            {
                                                claimedRuleId = ItemTransferEffectExecutor.Text(item, "ruleId");
                                                claimedSourceKey = row.SourceRef?.SourceKey ?? src.SourceKey;
                                            }
                                        }
                                    }
                                }
                            }
                            catch { }

                            if (!string.IsNullOrEmpty(claimedRuleId) && valueSources.Count > 0)
                            {
                                var tieValFacts = BuildLightweightRegionFacts(
                                    YC.Domain.Scoring.ScoringModifierProtocol.Value,
                                    region.RegionId,
                                    region.ScoreValue,
                                    physCounts,
                                    cityCounts,
                                    effCounts,
                                    probePositive,
                                    srcPid,
                                    "tie_claim",
                                    new[] { (claimedSourceKey, claimedRuleId, srcPid) });

                                int tieDeltaSum = 0;
                                foreach (var vSrc in valueSources)
                                {
                                    try
                                    {
                                        var vCtx = new AbilityQueryContext
                                        {
                                            QueryKind = YC.Domain.Scoring.ScoringModifierProtocol.QueryKind,
                                            Purpose = YC.Domain.Scoring.ScoringModifierProtocol.Value,
                                            QueryId = "ai-scoring-tie-val-" + region.RegionId + "-" + vSrc.SourceKey,
                                            FactsDigest = "ai-preview",
                                            MapId = previewState.MapId,
                                            ContentVersion = ContentPackHash,
                                            StateRevision = runtime.StateRevision,
                                            SubjectPlayerId = -1,
                                            SourceRef = vSrc,
                                            Facts = tieValFacts
                                        };
                                        foreach (var row in QueryRules(previewState, vCtx))
                                        {
                                            if (row?.Items?.Items == null) continue;
                                            foreach (var item in row.Items.Items)
                                            {
                                                if (ItemTransferEffectExecutor.Text(item, "kind") == YC.Domain.Scoring.ScoringModifierProtocol.Value)
                                                    tieDeltaSum += ItemTransferEffectExecutor.Number(item, "delta", 0);
                                            }
                                        }
                                    }
                                    catch { }
                                }
                                if (tieDeltaSum != 0)
                                    itemPreview.TieWinValueDeltaByPlayer[srcPid] = tieDeltaSum;
                            }
                        }
                    }

                    if (valueSources.Count > 0)
                    {
                        var uncondValFacts = BuildLightweightRegionFacts(
                            YC.Domain.Scoring.ScoringModifierProtocol.Value,
                            region.RegionId,
                            region.ScoreValue,
                            physCounts,
                            cityCounts,
                            effCounts,
                            Array.Empty<int>(),
                            -1,
                            string.Empty,
                            Array.Empty<(string SourceKey, string RuleId, int PlayerId)>());

                        foreach (var vSrc in valueSources)
                        {
                            try
                            {
                                var vCtx = new AbilityQueryContext
                                {
                                    QueryKind = YC.Domain.Scoring.ScoringModifierProtocol.QueryKind,
                                    Purpose = YC.Domain.Scoring.ScoringModifierProtocol.Value,
                                    QueryId = "ai-scoring-val-" + region.RegionId + "-" + vSrc.SourceKey,
                                    FactsDigest = "ai-preview",
                                    MapId = previewState.MapId,
                                    ContentVersion = ContentPackHash,
                                    StateRevision = runtime.StateRevision,
                                    SubjectPlayerId = -1,
                                    SourceRef = vSrc,
                                    Facts = uncondValFacts
                                };
                                foreach (var row in QueryRules(previewState, vCtx))
                                {
                                    if (row?.Items?.Items == null) continue;
                                    foreach (var item in row.Items.Items)
                                    {
                                        if (ItemTransferEffectExecutor.Text(item, "kind") == YC.Domain.Scoring.ScoringModifierProtocol.Value)
                                            itemPreview.ScoreValue += ItemTransferEffectExecutor.Number(item, "delta", 0);
                                    }
                                }
                            }
                            catch { }
                        }
                    }

                    resultDict[region.RegionId] = itemPreview;
                }

                regionsById = resultDict;
                return resultDict.Count > 0;
            }
            catch
            {
                regionsById = null;
                return false;
            }
            finally
            {
                runtime.LuaMemoryProtocolVersion = prevVersion;
                if (hadMemories)
                {
                    runtime.LuaMemories = prevMemories;
                }
                else if (runtime.LuaMemories != null && runtime.LuaMemories.Count > 0)
                {
                    runtime.LuaMemories.Clear();
                }
            }
        }

        private static NormalizedValue BuildLightweightRegionFacts(
            string pass,
            string regionId,
            int baseValue,
            Dictionary<int, int> physicalCounts,
            Dictionary<int, int> cityCounts,
            Dictionary<int, int> effectiveCounts,
            IEnumerable<int> positiveHighest,
            int controllerPlayerId,
            string controlReason,
            IEnumerable<(string SourceKey, string RuleId, int PlayerId)> controlClaims)
        {
            NormalizedValue EncodeCounts(Dictionary<int, int> counts) =>
                NormalizedValue.CreateArray(counts.OrderBy(p => p.Key).Select(p =>
                    ItemTransferEffectExecutor.Object(
                        "playerId", NormalizedValue.CreateInteger(p.Key),
                        "count", NormalizedValue.CreateInteger(p.Value))).ToList());

            return ItemTransferEffectExecutor.Object(
                "pass", NormalizedValue.CreateString(pass ?? string.Empty),
                "regionId", NormalizedValue.CreateString(regionId ?? string.Empty),
                "playerId", NormalizedValue.CreateInteger(-1),
                "baseValue", NormalizedValue.CreateInteger(baseValue),
                "physicalCounts", EncodeCounts(physicalCounts),
                "cityCounts", EncodeCounts(cityCounts),
                "effectiveCounts", EncodeCounts(effectiveCounts),
                "positiveHighest", NormalizedValue.CreateArray(positiveHighest.Select(v => NormalizedValue.CreateInteger(v)).ToList()),
                "controllerPlayerId", NormalizedValue.CreateInteger(controllerPlayerId),
                "controlReason", NormalizedValue.CreateString(controlReason ?? string.Empty),
                "controlClaims", NormalizedValue.CreateArray(controlClaims.Select(c =>
                    ItemTransferEffectExecutor.Object(
                        "sourceKey", NormalizedValue.CreateString(c.SourceKey ?? string.Empty),
                        "ruleId", NormalizedValue.CreateString(c.RuleId ?? string.Empty),
                        "playerId", NormalizedValue.CreateInteger(c.PlayerId))).ToList()));
        }

        public bool TryPreviewContinuationSpecs(
            GameState previewState,
            int playerId,
            EffectSpec completedSpec,
            out IList<EffectSpec> specs)
        {
            specs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || completedSpec == null || string.IsNullOrEmpty(completedSpec.CompletionHandlerId))
                return false;

            string argsDigest = completedSpec.NormalizedArguments != null
                ? completedSpec.NormalizedArguments.ToDeterministicString()
                : string.Empty;
            string ctxDigest = completedSpec.ContinuationContext != null
                ? completedSpec.ContinuationContext.ToDeterministicString()
                : string.Empty;
            string cacheKey = $"cont|{previewState.GameId}|{previewState.EffectRuntime.StateRevision}|{playerId}|{completedSpec.CompletionHandlerId}|{completedSpec.EffectTypeId}|{argsDigest.GetHashCode()}|{ctxDigest.GetHashCode()}";
            if (TryGetCachedPreview(cacheKey, out var cached))
            {
                specs = cached.S1;
                return cached.Ok;
            }

            EffectEventHandlerRegistration reg = null;
            if (!string.IsNullOrEmpty(completedSpec.ContinuationContentId))
            {
                TryGetContinuation(
                    completedSpec.CompletionHandlerId,
                    "EffectCompleted",
                    completedSpec.ContinuationContentId,
                    completedSpec.ContinuationContentInstanceId,
                    completedSpec.ContinuationAbilityId,
                    completedSpec.ContinuationDefinitionVersion,
                    completedSpec.ContinuationContentHash,
                    out reg);
            }
            if (reg == null)
            {
                TryGetContinuation(completedSpec.CompletionHandlerId, "EffectCompleted", out reg);
            }
            if (reg == null)
            {
                StoreCachedPreview(cacheKey, false, Array.Empty<EffectSpec>());
                return false;
            }

            NormalizedValue GetArgProp(NormalizedValue obj, string key)
            {
                if (obj?.Kind != NormalizedValueKind.Object || obj.Properties == null) return null;
                for (int i = 0; i < obj.Properties.Count; i++)
                {
                    if (string.Equals(obj.Properties[i].Name, key, StringComparison.Ordinal))
                        return obj.Properties[i].Value;
                }
                return null;
            }

            string ReadArgText(NormalizedValue obj, string key, string fallback = "")
            {
                var v = GetArgProp(obj, key);
                if (v == null) return fallback;
                if (v.Kind == NormalizedValueKind.String) return v.StringValue ?? fallback;
                if (v.Kind == NormalizedValueKind.StableReference) return v.ReferenceId ?? fallback;
                return fallback;
            }

            int ReadArgInt(NormalizedValue obj, string key, int fallback = 0)
            {
                var v = GetArgProp(obj, key);
                if (v?.Kind == NormalizedValueKind.Integer)
                    return unchecked((int)Math.Max(int.MinValue, Math.Min(int.MaxValue, v.IntegerValue)));
                return fallback;
            }

            var args = completedSpec.NormalizedArguments;
            var normResultEntries = new List<NormalizedValueEntry>();
            NormalizedValue directNormResult = null;

            if (completedSpec.EffectTypeId == "effect.city.move")
            {
                string slotId = "route:r1:0";
                try
                {
                    if (!string.IsNullOrEmpty(previewState.MapId))
                    {
                        var mapQuery = new YC.Domain.Maps.MapQueryService(YC.Domain.Maps.StaticMapDefinitions.Resolve(previewState.MapId));
                        var self = previewState.FindPlayer(playerId);
                        string curLoc = self?.CityLocationId ?? string.Empty;
                        if (!string.IsNullOrEmpty(curLoc) && mapQuery.Map?.Routes != null)
                        {
                            var adjRoute = mapQuery.Map.Routes.FirstOrDefault(r =>
                                r != null &&
                                (string.Equals(r.FromLocationId, curLoc, StringComparison.Ordinal) ||
                                 string.Equals(r.ToLocationId, curLoc, StringComparison.Ordinal)) &&
                                (previewState.Map?.RoadRouteIds == null || !previewState.Map.RoadRouteIds.Contains(r.RouteId)));
                            adjRoute = adjRoute ?? mapQuery.Map.Routes.FirstOrDefault(r => r != null &&
                                (string.Equals(r.FromLocationId, curLoc, StringComparison.Ordinal) ||
                                 string.Equals(r.ToLocationId, curLoc, StringComparison.Ordinal)));
                            if (adjRoute != null && !string.IsNullOrEmpty(adjRoute.RouteId))
                                slotId = "route:" + adjRoute.RouteId + ":0";
                        }
                    }
                }
                catch { }
                normResultEntries.Add(new NormalizedValueEntry
                {
                    Name = "traversedRouteSlots",
                    Value = NormalizedValue.CreateArray(new List<NormalizedValue> { NormalizedValue.CreateString(slotId) })
                });
            }
            else if (completedSpec.EffectTypeId == LuaDomainEffectTypeIds.Choice)
            {
                var resCtx = GetArgProp(args, "resultContext");
                NormalizedValue chosenVal;

                var rangeVal = GetArgProp(args, "amountRange");
                if (rangeVal?.Kind == NormalizedValueKind.Object)
                {
                    int minAmt = ReadArgInt(rangeVal, "minAmount", 0);
                    int maxAmt = ReadArgInt(rangeVal, "maxAmount", minAmt);
                    int estAmt = maxAmt;
                    string srcPlStr = ReadArgText(rangeVal, "sourcePlayer", string.Empty);
                    if (srcPlStr.StartsWith("p", StringComparison.OrdinalIgnoreCase)) srcPlStr = srcPlStr.Substring(1);
                    string rTypeStr = ReadArgText(rangeVal, "resourceType", string.Empty);
                    if (int.TryParse(srcPlStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int srcPid) &&
                        !string.IsNullOrEmpty(rTypeStr))
                    {
                        var srcPl = previewState.FindPlayer(srcPid);
                        if (srcPl?.Resources != null)
                        {
                            string key = rTypeStr.Trim().Replace("-", string.Empty).Replace("_", string.Empty).ToLowerInvariant();
                            int stock = key == "originium" || key == "orirock" ? srcPl.Resources.Originium
                                : key == "originiumshard" ? srcPl.Resources.OriginiumShard
                                : key == "iron" ? srcPl.Resources.Iron
                                : key == "pureoriginium" ? srcPl.Resources.PureOriginium
                                : key == "gold" || key == "goldvoucher" ? srcPl.Resources.GoldVoucher
                                : maxAmt;
                            estAmt = Math.Max(minAmt, Math.Min(maxAmt, stock));
                        }
                    }
                    chosenVal = NormalizedValue.CreateInteger(estAmt);
                }
                else
                {
                    var opts = GetArgProp(args, "options");
                    int maxSel = Math.Max(1, ReadArgInt(args, "maxSelections", 1));
                    var validOpts = opts?.Kind == NormalizedValueKind.Array && opts.Items != null
                        ? opts.Items.Select(x => x?.StringValue).Where(x => !string.IsNullOrEmpty(x)).ToList()
                        : new List<string>();
                    if (validOpts.Count == 0)
                    {
                        chosenVal = NormalizedValue.CreateNull();
                    }
                    else if (maxSel > 1)
                    {
                        chosenVal = NormalizedValue.CreateArray(validOpts.Take(maxSel).Select(NormalizedValue.CreateString).ToList());
                    }
                    else
                    {
                        chosenVal = NormalizedValue.CreateString(validOpts[0]);
                    }
                }

                // 严格对齐 GenericLuaEffectExecutor.ChoiceResult：仅当存在 resultContext 时包成 { value, context }，否则返回原始标量/数组
                if (resCtx != null && resCtx.Kind != NormalizedValueKind.Null)
                {
                    normResultEntries.Add(new NormalizedValueEntry { Name = "context", Value = resCtx.Clone() });
                    normResultEntries.Add(new NormalizedValueEntry { Name = "value", Value = chosenVal });
                }
                else
                {
                    directNormResult = chosenVal;
                }
            }
            else if (completedSpec.EffectTypeId == ResourceLossEffectExecutor.TypeId)
            {
                string tpStr = ReadArgText(args, "targetPlayer", ReadArgText(args, "player", string.Empty));
                if (tpStr.StartsWith("p", StringComparison.OrdinalIgnoreCase)) tpStr = tpStr.Substring(1);
                if (!int.TryParse(tpStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tpInt) || tpInt <= 0)
                {
                    tpInt = previewState.Players?.FirstOrDefault(p => p != null && p.PlayerId != playerId)?.PlayerId ?? (playerId == 1 ? 2 : 1);
                }
                string resType = ReadArgText(args, "resourceType", "originium");
                int amt = ReadArgInt(args, "amount", 1);
                normResultEntries.Add(new NormalizedValueEntry { Name = "targetPlayer", Value = NormalizedValue.CreateInteger(tpInt) });
                normResultEntries.Add(new NormalizedValueEntry { Name = "resourceType", Value = NormalizedValue.CreateString(resType) });
                normResultEntries.Add(new NormalizedValueEntry { Name = "amount", Value = NormalizedValue.CreateInteger(amt) });
            }
            else if (completedSpec.EffectTypeId == LuaDomainEffectTypeIds.ResourceSell)
            {
                normResultEntries.Add(new NormalizedValueEntry { Name = "finished", Value = NormalizedValue.CreateBoolean(true) });
                normResultEntries.Add(new NormalizedValueEntry { Name = "soldCount", Value = NormalizedValue.CreateInteger(0) });
                normResultEntries.Add(new NormalizedValueEntry { Name = "revenue", Value = NormalizedValue.CreateInteger(0) });
            }
            else if (completedSpec.EffectTypeId == EffectTypeIds.Condition)
            {
                normResultEntries.Add(new NormalizedValueEntry { Name = "outcome", Value = NormalizedValue.CreateString("condition_met") });
                normResultEntries.Add(new NormalizedValueEntry { Name = "conditionMet", Value = NormalizedValue.CreateBoolean(true) });
            }
            else if (completedSpec.EffectTypeId == LuaDomainEffectTypeIds.ExecuteMainAction)
            {
                normResultEntries.Add(new NormalizedValueEntry { Name = "outcome", Value = NormalizedValue.CreateString("completed") });
            }
            else if (completedSpec.EffectTypeId == ItemTransferEffectExecutor.TypeId ||
                     completedSpec.EffectTypeId == LuaDomainEffectTypeIds.MoveCharacterCard ||
                     completedSpec.EffectTypeId == LuaDomainEffectTypeIds.MoveFacilityCard)
            {
                var movedIds = new List<NormalizedValue>();
                var itemIdsProp = GetArgProp(args, "itemIds") ?? GetArgProp(GetArgProp(args, "selector"), "itemIds");
                if (itemIdsProp?.Kind == NormalizedValueKind.Array && itemIdsProp.Items != null)
                {
                    foreach (var it in itemIdsProp.Items)
                    {
                        if (!string.IsNullOrEmpty(it?.StringValue)) movedIds.Add(NormalizedValue.CreateString(it.StringValue));
                    }
                }
                var itemRefsProp = GetArgProp(args, "itemRefs");
                if (movedIds.Count == 0 && itemRefsProp?.Kind == NormalizedValueKind.Array && itemRefsProp.Items != null)
                {
                    foreach (var it in itemRefsProp.Items)
                    {
                        string iid = ReadArgText(it, "itemId", string.Empty);
                        if (!string.IsNullOrEmpty(iid)) movedIds.Add(NormalizedValue.CreateString(iid));
                    }
                }
                normResultEntries.Add(new NormalizedValueEntry { Name = "outcome", Value = NormalizedValue.CreateString("completed") });
                normResultEntries.Add(new NormalizedValueEntry { Name = "changed", Value = NormalizedValue.CreateBoolean(true) });
                normResultEntries.Add(new NormalizedValueEntry { Name = "movedCount", Value = NormalizedValue.CreateInteger(Math.Max(1, movedIds.Count)) });
                normResultEntries.Add(new NormalizedValueEntry { Name = "movedItemIds", Value = NormalizedValue.CreateArray(movedIds) });
            }
            else if (completedSpec.EffectTypeId == CarrierTokenPairReturnChoice.TypeId ||
                     completedSpec.EffectTypeId == CarrierTokenPairReturnChoice.SecondTypeId)
            {
                normResultEntries.Add(new NormalizedValueEntry { Name = "outcome", Value = NormalizedValue.CreateString("completed") });
                normResultEntries.Add(new NormalizedValueEntry { Name = "changed", Value = NormalizedValue.CreateBoolean(true) });
            }
            else if (completedSpec.EffectTypeId == FacilityEntryEffectTypeIds.Build)
            {
                normResultEntries.Add(new NormalizedValueEntry { Name = "outcome", Value = NormalizedValue.CreateString("built") });
                normResultEntries.Add(new NormalizedValueEntry { Name = "builtItemId", Value = NormalizedValue.CreateString(ReadArgText(args, "facilityId", "preview_built_facility")) });
            }
            else
            {
                normResultEntries.Add(new NormalizedValueEntry { Name = "outcome", Value = NormalizedValue.CreateString("completed") });
                normResultEntries.Add(new NormalizedValueEntry { Name = "changed", Value = NormalizedValue.CreateBoolean(true) });
                normResultEntries.Add(new NormalizedValueEntry { Name = "value", Value = NormalizedValue.CreateString(string.Empty) });
            }

            var normResult = directNormResult ?? NormalizedValue.CreateObject(normResultEntries);
            string ownerEffId = "ai-preview-cont-" + completedSpec.CompletionHandlerId;
            var payloadEntries = new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry { Name = "effectId", Value = NormalizedValue.CreateString(ownerEffId) },
                new NormalizedValueEntry { Name = "effectTypeId", Value = NormalizedValue.CreateString(completedSpec.EffectTypeId ?? string.Empty) },
                new NormalizedValueEntry { Name = "failureReason", Value = NormalizedValue.CreateString(string.Empty) },
                new NormalizedValueEntry { Name = "outcome", Value = NormalizedValue.CreateString("completed") },
                new NormalizedValueEntry { Name = "normalizedResult", Value = normResult }
            };
            var hostEntries = new List<NormalizedValueEntry>(payloadEntries);
            if (completedSpec.ContinuationContext != null && completedSpec.ContinuationContext.Kind != NormalizedValueKind.Null)
            {
                var ctxClone = completedSpec.ContinuationContext.Clone();
                payloadEntries.Add(new NormalizedValueEntry { Name = "continuationContext", Value = ctxClone.Clone() });
                hostEntries.Add(new NormalizedValueEntry { Name = "continuationContext", Value = ctxClone });
            }

            var ownerNode = new EffectNodeRuntimeState
            {
                EffectId = ownerEffId,
                PlayerId = playerId,
                EffectTypeId = completedSpec.EffectTypeId ?? string.Empty,
                ContinuationHandlerId = completedSpec.CompletionHandlerId,
                ContinuationContext = completedSpec.ContinuationContext?.Clone(),
                NormalizedArguments = completedSpec.NormalizedArguments?.Clone() ?? NormalizedValue.CreateNull(),
                NormalizedResult = normResult.Clone()
            };
            var ev = new RuleEvent
            {
                EventId = "ai-preview-ev-cont-" + completedSpec.CompletionHandlerId,
                EventType = "EffectCompleted",
                PlayerId = playerId,
                OwnerNodeId = ownerEffId,
                SourceEffectId = ownerEffId,
                Payload = NormalizedValue.CreateObject(payloadEntries),
                HostOnlyPayload = NormalizedValue.CreateObject(hostEntries)
            };

            bool ok = InvokeWithLuaMemoryGuard(previewState,
                () => reg.Handler(new EffectEventHandlerContext(previewState, ev, ownerNode, reg)),
                out specs);
            StoreCachedPreview(cacheKey, ok, specs);
            return ok;
        }

        private static bool InvokeWithLuaMemoryGuard(
            GameState previewState,
            Func<IList<EffectSpec>> invoke,
            out IList<EffectSpec> specs)
        {
            specs = Array.Empty<EffectSpec>();
            if (previewState?.EffectRuntime == null || invoke == null) return false;

            var runtime = previewState.EffectRuntime;
            int prevVersion = runtime.LuaMemoryProtocolVersion;
            bool hadMemories = runtime.LuaMemories != null && runtime.LuaMemories.Count > 0;
            List<LuaEntryMemoryState> prevMemories = hadMemories
                ? runtime.LuaMemories.Select(m => m == null ? null : new LuaEntryMemoryState
                {
                    EntryId = m.EntryId,
                    EntryPoint = m.EntryPoint,
                    ContentHash = m.ContentHash,
                    Value = m.Value?.Clone()
                }).ToList()
                : null;

            try
            {
                ExecutionWorkRetentionScope.NoteExternalStateCallback(previewState);
                var raw = invoke();
                specs = raw ?? Array.Empty<EffectSpec>();
                return true;
            }
            catch
            {
                specs = Array.Empty<EffectSpec>();
                return false;
            }
            finally
            {
                runtime.LuaMemoryProtocolVersion = prevVersion;
                if (hadMemories)
                {
                    runtime.LuaMemories = prevMemories;
                }
                else if (runtime.LuaMemories != null && runtime.LuaMemories.Count > 0)
                {
                    runtime.LuaMemories.Clear();
                }
            }
        }

        public bool TryReadLiveNodeSpec(GameState previewState, string effectId, out EffectSpec liveSpec)
        {
            liveSpec = null;
            if (previewState?.EffectRuntime?.EffectNodes == null || string.IsNullOrEmpty(effectId))
                return false;

            var node = previewState.EffectRuntime.EffectNodes.FirstOrDefault(n =>
                n != null && string.Equals(n.EffectId, effectId, StringComparison.Ordinal));
            if (node == null)
                return false;

            try
            {
                liveSpec = new EffectSpec(
                    node.EffectTypeId ?? string.Empty,
                    node.NormalizedArguments == null ? NormalizedValue.CreateNull() : node.NormalizedArguments.Clone())
                {
                    ItemMoveInput = GameStateCloneService.DeepClone(node.ItemMoveInput),
                    BuildPaymentEffects = GameStateCloneService.DeepClone(node.BuildPaymentEffects),
                    AllocationOptions = AllocationEffects.CloneOptions(node.AllocationOptions),
                    Presentation = YC.Domain.Presentation.GameplayPresentationNormalizer.Clone(node.Presentation),
                    Settlement = GameStateCloneService.DeepClone(node.Settlement),
                    Visibility = node.Visibility ?? string.Empty,
                    DefinitionVersion = node.DefinitionVersion ?? string.Empty,
                    SourceId = node.SourceId ?? string.Empty,
                    PlayerId = node.PlayerId,
                    AllowDecline = node.AllowDecline,
                    DecisionPlayerId = node.DecisionPlayerId,
                    DeclinePromptKey = node.DeclinePromptKey ?? string.Empty,
                    UnavailablePolicy = node.UnavailablePolicy ?? string.Empty,
                    CompletionHandlerId = node.ContinuationHandlerId ?? string.Empty,
                    RequiredOutcome = GameStateCloneService.DeepClone(node.RequiredOutcome),
                    ExecutionBinding = GameStateCloneService.DeepClone(node.ExecutionBinding),
                    PersistentSourceFacts = GameStateCloneService.DeepClone(node.PersistentSourceFacts),
                    ContinuationContext = node.ContinuationContext?.Clone(),
                    ContinuationContentId = node.ContinuationContentId ?? string.Empty,
                    ContinuationContentInstanceId = node.ContinuationContentInstanceId ?? string.Empty,
                    ContinuationAbilityId = node.ContinuationAbilityId ?? string.Empty,
                    ContinuationDefinitionVersion = node.ContinuationDefinitionVersion ?? string.Empty,
                    ContinuationContentHash = node.ContinuationContentHash ?? string.Empty
                };

                if (node.NestedGroupSizes != null && node.NestedEffects != null)
                {
                    int offset = 0;
                    for (int i = 0; i < node.NestedGroupSizes.Count; i++)
                    {
                        int count = node.NestedGroupSizes[i];
                        if (count < 0 || offset + count > node.NestedEffects.Count)
                        {
                            liveSpec = null;
                            return false;
                        }
                        var group = new List<EffectSpec>(count);
                        for (int j = 0; j < count; j++)
                        {
                            group.Add(FromRuntimeSpec(node.NestedEffects[offset + j]));
                        }
                        liveSpec.NestedEffectGroups.Add(group);
                        offset += count;
                    }
                }
                return true;
            }
            catch
            {
                liveSpec = null;
                return false;
            }
        }
    }
}
