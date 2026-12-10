using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using YC.Domain.State;

namespace YC.Infrastructure.Lua
{
    public enum LuaInvocationStatus
    {
        Success,
        Faulted,
    }

    public enum LuaFailureCode
    {
        None,
        InvalidDefinition,
        ScriptTooLarge,
        ContentHashMismatch,
        VersionMismatch,
        ScriptError,
        ForbiddenApi,
        ReadOnlySnapshot,
        ForbiddenStateAccess,
        InstructionBudgetExceeded,
        TimeBudgetExceeded,
        InvalidHandler,
        InvalidReturnShape,
        ReturnLimitExceeded,
        TableDepthExceeded,
        TableEntryLimitExceeded,
        InvalidEffectSpec,
        UnexpectedField,
        MissingField,
        InvalidFieldType,
        UnknownEffectType,
        OutOfBounds,
        InvalidTarget,
    }

    public sealed class LuaExecutionBudget
    {
        public LuaExecutionBudget(
            long maxInstructions,
            int maxMilliseconds,
            int maxTableDepth,
            int maxTableEntries,
            int maxEffectSpecs,
            int maxScriptLength)
        {
            if (maxInstructions <= 0) throw new ArgumentOutOfRangeException(nameof(maxInstructions));
            if (maxMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(maxMilliseconds));
            if (maxTableDepth <= 0) throw new ArgumentOutOfRangeException(nameof(maxTableDepth));
            if (maxTableEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maxTableEntries));
            if (maxEffectSpecs <= 0) throw new ArgumentOutOfRangeException(nameof(maxEffectSpecs));
            if (maxScriptLength <= 0) throw new ArgumentOutOfRangeException(nameof(maxScriptLength));

            MaxInstructions = maxInstructions;
            MaxMilliseconds = maxMilliseconds;
            MaxTableDepth = maxTableDepth;
            MaxTableEntries = maxTableEntries;
            MaxEffectSpecs = maxEffectSpecs;
            MaxScriptLength = maxScriptLength;
        }

        public long MaxInstructions { get; }
        public int MaxMilliseconds { get; }
        public int MaxTableDepth { get; }
        public int MaxTableEntries { get; }
        public int MaxEffectSpecs { get; }
        public int MaxScriptLength { get; }

        public static LuaExecutionBudget Default { get; } = new LuaExecutionBudget(
            maxInstructions: 10000,
            maxMilliseconds: 100,
            maxTableDepth: 8,
            maxTableEntries: 128,
            maxEffectSpecs: 16,
            maxScriptLength: 32 * 1024);
    }

    public sealed class LuaScriptDefinition
    {
        public LuaScriptDefinition(
            string contentId,
            string abilityId,
            string handlerId,
            string definitionVersion,
            string source,
            string contentHash,
            string entryId = null)
        {
            ContentId = contentId;
            AbilityId = abilityId;
            HandlerId = handlerId;
            DefinitionVersion = definitionVersion;
            Source = source;
            ContentHash = contentHash;
            EntryId = entryId ?? StableIdFactory.Create("lua-entry", contentId, handlerId);
        }

        public string ContentId { get; }
        public string AbilityId { get; }
        public string HandlerId { get; }
        public string DefinitionVersion { get; }
        public string Source { get; }
        public string ContentHash { get; }
        // 外部内容使用包内脚本路径；同入口的不同能力及完成回调共享此身份。
        public string EntryId { get; }
    }

    public enum LuaSnapshotValueKind
    {
        Null,
        Boolean,
        Integer,
        String,
        Array,
        Object
    }

    [Serializable]
    public sealed class LuaSnapshotEntry
    {
        public LuaSnapshotEntry(string name, LuaSnapshotValue value)
        {
            Name = name ?? string.Empty;
            Value = value ?? LuaSnapshotValue.Null;
        }

        public string Name { get; }
        public LuaSnapshotValue Value { get; }
    }

    /// <summary>
    /// Host 输入 Lua 的封闭快照值。它只包含标量、数组和有序对象，不携带领域引用、委托或运行时对象。
    /// </summary>
    [Serializable]
    public sealed class LuaSnapshotValue
    {
        private LuaSnapshotValue(LuaSnapshotValueKind kind)
        {
            Kind = kind;
        }

        public static LuaSnapshotValue Null { get; } = new LuaSnapshotValue(LuaSnapshotValueKind.Null);
        public LuaSnapshotValueKind Kind { get; }
        public bool BooleanValue { get; private set; }
        public long IntegerValue { get; private set; }
        public string StringValue { get; private set; }
        private List<LuaSnapshotValue> items;
        private List<LuaSnapshotEntry> properties;
        // 标量占输入快照的大多数；只有实际访问集合时才分配独立可变列表。
        // 公共API仍始终返回非null且保持同一实例，数组/对象及附加字段语义不变。
        public List<LuaSnapshotValue> Items => System.Threading.LazyInitializer.EnsureInitialized(ref items);
        public List<LuaSnapshotEntry> Properties => System.Threading.LazyInitializer.EnsureInitialized(ref properties);

        public static LuaSnapshotValue Boolean(bool value)
        {
            return new LuaSnapshotValue(LuaSnapshotValueKind.Boolean) { BooleanValue = value };
        }

        public static LuaSnapshotValue Integer(long value)
        {
            return new LuaSnapshotValue(LuaSnapshotValueKind.Integer) { IntegerValue = value };
        }

        public static LuaSnapshotValue String(string value)
        {
            return new LuaSnapshotValue(LuaSnapshotValueKind.String) { StringValue = value ?? string.Empty };
        }

        public static LuaSnapshotValue Array(IList<LuaSnapshotValue> values)
        {
            var result = new LuaSnapshotValue(LuaSnapshotValueKind.Array);
            if (values != null)
            {
                for (int i = 0; i < values.Count; i++) result.Items.Add(values[i] ?? Null);
            }

            return result;
        }

        public static LuaSnapshotValue Object(IList<LuaSnapshotEntry> entries)
        {
            var result = new LuaSnapshotValue(LuaSnapshotValueKind.Object);
            if (entries != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    if (entries[i] != null) result.Properties.Add(entries[i]);
                }
            }

            result.Properties.Sort((left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
            return result;
        }

        public LuaSnapshotValue Get(string name)
        {
            if (properties == null) return Null;
            for (int i = 0; i < properties.Count; i++)
            {
                if (string.Equals(properties[i].Name, name, StringComparison.Ordinal)) return properties[i].Value;
            }

            return Null;
        }
    }

    [Serializable]
    public sealed class LuaPlayerSnapshot
    {
        public LuaPlayerSnapshot(string playerId, int score, int goldVoucherCount, string cityLocationId = "",
            int originium = 0, int originiumShard = 0, int iron = 0, int pureOriginium = 0)
            : this(playerId, score, goldVoucherCount, goldVoucherCount, 0, cityLocationId,
                originium, originiumShard, iron, pureOriginium)
        {
        }

        public LuaPlayerSnapshot(string playerId, int score, int goldVoucherCount,
            int availableGoldVoucherCount, int reservedGoldVoucherCount, string cityLocationId = "",
            int originium = 0, int originiumShard = 0, int iron = 0, int pureOriginium = 0)
        {
            if ((long)availableGoldVoucherCount + reservedGoldVoucherCount != goldVoucherCount)
                throw new ArgumentException("金券拥有量必须等于可用与预留之和。");
            PlayerId = playerId ?? string.Empty;
            Score = score;
            GoldVoucherCount = goldVoucherCount;
            AvailableGoldVoucherCount = availableGoldVoucherCount;
            ReservedGoldVoucherCount = reservedGoldVoucherCount;
            CityLocationId = cityLocationId ?? string.Empty;
            Originium = originium;
            OriginiumShard = originiumShard;
            Iron = iron;
            PureOriginium = pureOriginium;
            HandCardIds = new List<string>();
            DiscardCardIds = new List<string>();
            BuiltFacilities = new List<LuaSnapshotValue>();
        }

        public LuaSnapshotValue Facts { get; set; } = LuaSnapshotValue.Object(null);
        public string PlayerId { get; }
        public int Score { get; }
        public int GoldVoucherCount { get; }
        public int AvailableGoldVoucherCount { get; }
        public int ReservedGoldVoucherCount { get; }
        public string CityLocationId { get; }
        public int Originium { get; }
        public int OriginiumShard { get; }
        public int Iron { get; }
        public int PureOriginium { get; }
        public List<string> HandCardIds { get; }
        public List<string> DiscardCardIds { get; }
        public List<LuaSnapshotValue> BuiltFacilities { get; }
    }

    /// <summary>
    /// 五类 Host façade 共用的只读输入快照。没有传入扩展快照时，宿主仍提供最小标量合同。
    /// </summary>
    [Serializable]
    public sealed class LuaFacadeSnapshot
    {
        // null保留手工最小上下文的兼容；正式Dispatcher总是填入本次事件的准确版本。
        public int? StateRevision { get; set; }
        public bool EnabledDlcIdsAvailable { get; set; }
        public string GameId { get; set; } = string.Empty;
        public string PhaseId { get; set; } = string.Empty;
        public int Round { get; set; }
        public int MaxRounds { get; set; }
        public int ActionRound { get; set; }
        public string StartPlayerId { get; set; } = string.Empty;
        public string CurrentPlayerId { get; set; } = string.Empty;
        public string ContentVersion { get; set; } = string.Empty;
        public List<string> TurnOrder { get; } = new List<string>();
        public List<string> EnabledDlcIds { get; } = new List<string>();
        public List<LuaPlayerSnapshot> Players { get; } = new List<LuaPlayerSnapshot>();
        private LuaSnapshotValue globalFacilities=LuaSnapshotValue.Object(null);
        [NonSerialized] private Func<LuaSnapshotValue> globalFacilitiesFactory;
        public LuaSnapshotValue GlobalFacilities
        {
            get { if(globalFacilitiesFactory!=null) {var build=globalFacilitiesFactory;globalFacilitiesFactory=null;globalFacilities=build();}return globalFacilities; }
            set { globalFacilitiesFactory=null;globalFacilities=value; }
        }
        internal void DeferGlobalFacilities(Func<LuaSnapshotValue> build) => globalFacilitiesFactory=build??throw new ArgumentNullException(nameof(build));
        public LuaSnapshotValue GlobalScoring { get; set; } = LuaSnapshotValue.Null;
        private LuaSnapshotValue mainlineOrigin = LuaSnapshotValue.Null;
        [NonSerialized] private Func<LuaSnapshotValue> mainlineOriginFactory;
        public LuaSnapshotValue MainlineOrigin
        {
            get
            {
                if (mainlineOriginFactory != null)
                {
                    mainlineOrigin = mainlineOriginFactory();
                    mainlineOriginFactory = null;
                }
                return mainlineOrigin;
            }
            internal set { mainlineOrigin = value; mainlineOriginFactory = null; }
        }
        internal void DeferMainlineOrigin(Func<LuaSnapshotValue> build) => mainlineOriginFactory = build;
        private LuaSnapshotValue globalMap=LuaSnapshotValue.Object(null);
        [NonSerialized] private Func<LuaSnapshotValue> globalMapFactory;
        public LuaSnapshotValue GlobalMap
        {
            get { if(globalMapFactory!=null) {var build=globalMapFactory;globalMapFactory=null;globalMap=build();}return globalMap; }
            set { globalMapFactory=null;globalMap=value; }
        }
        internal void DeferGlobalMap(Func<LuaSnapshotValue> build) => globalMapFactory=build??throw new ArgumentNullException(nameof(build));
        private LuaSnapshotValue globalContent=LuaSnapshotValue.Object(null);
        [NonSerialized] private Func<LuaSnapshotValue> globalContentFactory;
        public LuaSnapshotValue GlobalContent
        {
            get { if(globalContentFactory!=null) {var build=globalContentFactory;globalContentFactory=null;globalContent=build();}return globalContent; }
            set { globalContentFactory=null;globalContent=value; }
        }
        internal void DeferGlobalContent(Func<LuaSnapshotValue> build) => globalContentFactory=build??throw new ArgumentNullException(nameof(build));
        public LuaSnapshotValue EventPayload { get; set; } = LuaSnapshotValue.Null;

        // 构造器只在Dispatcher的本次同步Invoke内有效；不把GameState引用留给后续调用或缓存。
        internal int DeferredQueryMask => (globalFacilitiesFactory!=null?1:0) | (globalMapFactory!=null?2:0) | (globalContentFactory!=null?4:0);
        internal void MaterializeDeferredQueries()
        {var facilities=GlobalFacilities;var map=GlobalMap;var content=GlobalContent;var origin=MainlineOrigin;}
        internal void ReleaseDeferredQueries()
        {globalFacilitiesFactory=null;globalMapFactory=null;globalContentFactory=null;mainlineOriginFactory=null;}

        public static LuaFacadeSnapshot FromInvocation(
            string playerId,
            int playerScore,
            int goldVoucherCount,
            int playerCount,
            string definitionVersion)
            => FromInvocation(playerId, playerScore, goldVoucherCount, playerCount,
                definitionVersion, goldVoucherCount, 0);

        public static LuaFacadeSnapshot FromInvocation(
            string playerId, int playerScore, int goldVoucherCount, int playerCount,
            string definitionVersion, int availableGoldVoucherCount, int reservedGoldVoucherCount)
        {
            var snapshot = new LuaFacadeSnapshot
            {
                PhaseId = string.Empty,
                MaxRounds = 0,
                StartPlayerId = "p1",
                CurrentPlayerId = playerId ?? string.Empty,
                ContentVersion = definitionVersion ?? string.Empty
            };
            int count = playerCount < 1 ? 1 : playerCount;
            for (int i = 0; i < count; i++)
            {
                string currentId = "p" + (i + 1).ToString(CultureInfo.InvariantCulture);
                snapshot.TurnOrder.Add(currentId);
                snapshot.Players.Add(new LuaPlayerSnapshot(
                    currentId,
                    currentId == playerId ? playerScore : 0,
                    currentId == playerId ? goldVoucherCount : 0,
                    currentId == playerId ? availableGoldVoucherCount : 0,
                    currentId == playerId ? reservedGoldVoucherCount : 0));
            }

            return snapshot;
        }
    }

    public static class LuaQueryLimits
    {
        public const string ContractVersion = "lua.public-query.v1";
        public const int MaximumResults = 1024;
        public const int MaximumFilterValues = 128;
        public const int MaximumStringLength = 1024;
    }

    public sealed class LuaInvocationContext
    {
        public string EntryPoint { get; set; } = string.Empty;
        public NormalizedValue Memory { get; set; } = NormalizedValue.CreateObject(new List<NormalizedValueEntry>());
        public YC.Domain.Effects.SettlementWindowContext SettlementContext { get; set; }
        public LuaSnapshotValue SourceFacts { get; set; } = LuaSnapshotValue.Null;
        internal LuaSnapshotValue TransferReceipts { get; set; } = LuaSnapshotValue.Null;
        public NormalizedValue SettlementFacts { get; set; } = NormalizedValue.CreateObject(new List<NormalizedValueEntry>());
        public LuaInvocationContext(
            string eventId,
            string eventType,
            string playerId,
            int stateRevision,
            string definitionVersion,
            int playerCount,
            int playerScore,
            int goldVoucherCount,
            LuaFacadeSnapshot facadeSnapshot = null)
            : this(eventId, eventType, playerId, stateRevision, definitionVersion, playerCount,
                playerScore, goldVoucherCount, goldVoucherCount, 0, facadeSnapshot)
        {
        }

        public LuaInvocationContext(
            string eventId, string eventType, string playerId, int stateRevision,
            string definitionVersion, int playerCount, int playerScore, int goldVoucherCount,
            int availableGoldVoucherCount, int reservedGoldVoucherCount,
            LuaFacadeSnapshot facadeSnapshot = null)
        {
            if ((long)availableGoldVoucherCount + reservedGoldVoucherCount != goldVoucherCount)
                throw new ArgumentException("金券拥有量必须等于可用与预留之和。");
            EventId = eventId;
            EventType = eventType;
            PlayerId = playerId;
            StateRevision = stateRevision;
            DefinitionVersion = definitionVersion;
            PlayerCount = playerCount;
            PlayerScore = playerScore;
            GoldVoucherCount = goldVoucherCount;
            AvailableGoldVoucherCount = availableGoldVoucherCount;
            ReservedGoldVoucherCount = reservedGoldVoucherCount;
            FacadeSnapshot = facadeSnapshot ?? LuaFacadeSnapshot.FromInvocation(
                playerId,
                playerScore,
                goldVoucherCount,
                playerCount,
                definitionVersion,
                availableGoldVoucherCount,
                reservedGoldVoucherCount);
        }

        public string EventId { get; }
        public string EventType { get; }
        public string PlayerId { get; private set; }
        internal LuaInvocationContext ForEffectNormalization(string player)
        {
            var copy = (LuaInvocationContext)MemberwiseClone(); copy.PlayerId = player; return copy;
        }
        public int StateRevision { get; }
        public string DefinitionVersion { get; }
        public int PlayerCount { get; }
        public int PlayerScore { get; }
        public int GoldVoucherCount { get; }
        public int AvailableGoldVoucherCount { get; }
        public int ReservedGoldVoucherCount { get; }
        public LuaFacadeSnapshot FacadeSnapshot { get; }
        public bool AllowOtherPlayerReads { get; set; }
        // Event 分发器在调用前设置响应合同。Lua 不能自行切换返回形状。
        public string ResponseKind { get; set; } = "effects";
    }

    public sealed class LuaEffectSpec
    {
        public List<YC.Domain.Effects.AllocationOptionV1> AllocationOptions { get; set; }
        public YC.Domain.Effects.RequiredEffectOutcome RequiredOutcome { get; set; }
        public NormalizedValue ExecutionBindingRequest { get; set; }
        public string CompletionHandlerId { get; set; } = string.Empty;
        public NormalizedValue ContinuationContext { get; set; }
        public YC.Domain.Presentation.SettlementEffectDefinition Settlement { get; set; }
        public YC.Domain.Presentation.EffectPresentationDefinition Presentation { get; set; }
        public LuaEffectSpec(
            string effectTypeId,
            string recipientPlayerId,
            string resourceTypeId,
            int amount,
            string reasonId)
        {
            EffectTypeId = effectTypeId;
            RecipientPlayerId = recipientPlayerId;
            ResourceTypeId = resourceTypeId;
            Amount = amount;
            ReasonId = reasonId;
            LocationIds = new List<string>();
            HasIsOpen = false;
        }

        private LuaEffectSpec(string effectTypeId, NormalizedValue arguments, IReadOnlyList<LuaEffectSpec>[] nestedGroups)
        {
            EffectTypeId = effectTypeId ?? string.Empty;
            RecipientPlayerId = string.Empty;
            ResourceTypeId = string.Empty;
            Amount = 0;
            ReasonId = string.Empty;
            LocationIds = new List<string>();
            HasIsOpen = false;
            RawArguments = arguments == null ? NormalizedValue.CreateNull() : arguments.Clone();
            NestedEffectGroups = nestedGroups;
        }

        public static LuaEffectSpec FromArguments(string effectTypeId, NormalizedValue arguments)
        {
            return new LuaEffectSpec(effectTypeId, arguments, null);
        }

        public static LuaEffectSpec FromEffectGroups(string effectTypeId, NormalizedValue arguments, IReadOnlyList<LuaEffectSpec>[] groups)
        {
            return new LuaEffectSpec(effectTypeId, arguments, groups);
        }

        public static LuaEffectSpec FromNestedArguments(
            string effectTypeId,
            NormalizedValue arguments,
            IReadOnlyList<LuaEffectSpec> leftEffects,
            IReadOnlyList<LuaEffectSpec> rightEffects)
        {
            return new LuaEffectSpec(effectTypeId, arguments, new[] { leftEffects, rightEffects });
        }

        public LuaEffectSpec(
            string effectTypeId,
            IReadOnlyList<string> locationIds,
            bool isOpen,
            string reasonId)
        {
            EffectTypeId = effectTypeId;
            RecipientPlayerId = string.Empty;
            ResourceTypeId = string.Empty;
            Amount = 0;
            ReasonId = reasonId;
            LocationIds = locationIds == null ? new List<string>() : new List<string>(locationIds);
            IsOpen = isOpen;
            HasIsOpen = true;
        }

        public LuaEffectSpec(
            string effectTypeId,
            string abilityId,
            string cardInstanceId,
            string mode)
            : this(effectTypeId, abilityId, cardInstanceId, mode, string.Empty)
        {
        }

        public LuaEffectSpec(
            string effectTypeId,
            string abilityId,
            string cardInstanceId,
            string mode,
            string effectOrder)
        {
            EffectTypeId = effectTypeId;
            RecipientPlayerId = string.Empty;
            ResourceTypeId = string.Empty;
            Amount = 0;
            ReasonId = string.Empty;
            LocationIds = new List<string>();
            AbilityId = abilityId ?? string.Empty;
            CardInstanceId = cardInstanceId ?? string.Empty;
            Mode = mode ?? string.Empty;
            EffectOrder = effectOrder ?? string.Empty;
            HasIsOpen = false;
        }

        public LuaEffectSpec(
            string effectTypeId,
            string executingPlayerId,
            string targetInfluenceId,
            string targetSlotId,
            string sourceId,
            string ownerSubjectId,
            string replacementSourceId,
            string replacementOwnerId,
            string causeKind,
            string placementFailurePolicy,
            string destination,
            string reasonId)
        {
            EffectTypeId = effectTypeId;
            RecipientPlayerId = string.Empty;
            ResourceTypeId = string.Empty;
            Amount = 0;
            ReasonId = reasonId ?? string.Empty;
            LocationIds = new List<string>();
            ExecutingPlayerId = executingPlayerId ?? string.Empty;
            TargetInfluenceId = targetInfluenceId ?? string.Empty;
            TargetSlotId = targetSlotId ?? string.Empty;
            CandidateIds = new List<string>();
            InfluenceSourceId = sourceId ?? string.Empty;
            OwnerSubjectId = ownerSubjectId ?? string.Empty;
            ReplacementSourceId = replacementSourceId ?? string.Empty;
            ReplacementOwnerId = replacementOwnerId ?? string.Empty;
            CauseKind = causeKind ?? string.Empty;
            PlacementFailurePolicy = placementFailurePolicy ?? string.Empty;
            Destination = destination ?? string.Empty;
            HasIsOpen = false;
        }

        public LuaEffectSpec(
            string effectTypeId,
            string executingPlayerId,
            string targetInfluenceId,
            string targetSlotId,
            string sourceId,
            string ownerSubjectId,
            string replacementSourceId,
            string replacementOwnerId,
            string causeKind,
            string placementFailurePolicy,
            string destination,
            string reasonId,
            IReadOnlyList<string> candidateIds)
            : this(effectTypeId, executingPlayerId, targetInfluenceId, targetSlotId, sourceId,
                ownerSubjectId, replacementSourceId, replacementOwnerId, causeKind,
                placementFailurePolicy, destination, reasonId)
        {
            HasCandidateScope = candidateIds != null;
            CandidateIds = candidateIds == null
                ? new List<string>()
                : new List<string>(candidateIds);
        }

        public LuaEffectSpec(
            string effectTypeId,
            string operation,
            string executingPlayerId,
            IReadOnlyList<string> candidateIds,
            string candidateSetId,
            int candidateSetVersion,
            int minSelections,
            int maxSelections,
            string promptKey,
            int amount,
            string resourceTypeId,
            string markerId)
        {
            EffectTypeId = effectTypeId;
            RecipientPlayerId = string.Empty;
            ResourceTypeId = resourceTypeId ?? string.Empty;
            Amount = amount;
            ReasonId = string.Empty;
            LocationIds = new List<string>();
            Operation = operation ?? string.Empty;
            ExecutingPlayerId = executingPlayerId ?? string.Empty;
            CandidateIds = candidateIds == null ? new List<string>() : new List<string>(candidateIds);
            CandidateSetId = candidateSetId ?? string.Empty;
            CandidateSetVersion = candidateSetVersion;
            MinSelections = minSelections;
            MaxSelections = maxSelections;
            PromptKey = promptKey ?? string.Empty;
            MarkerId = markerId ?? string.Empty;
            HasIsOpen = false;
        }

        public LuaEffectSpec(
            string effectTypeId,
            string operation,
            string executingPlayerId,
            IReadOnlyList<string> candidateIds,
            string candidateSetId,
            int candidateSetVersion,
            int minSelections,
            int maxSelections,
            string promptKey,
            int amount,
            string resourceTypeId,
            string markerId,
            string facilityId,
            string facilityInstanceId,
            int sourceSlotIndex)
            : this(effectTypeId, operation, executingPlayerId, candidateIds, candidateSetId,
                candidateSetVersion, minSelections, maxSelections, promptKey, amount,
                resourceTypeId, markerId)
        {
            FacilityId = facilityId ?? string.Empty;
            FacilityInstanceId = facilityInstanceId ?? string.Empty;
            SourceSlotIndex = sourceSlotIndex;
        }

        public string EffectTypeId { get; }
        public string RecipientPlayerId { get; }
        public string ResourceTypeId { get; }
        public int Amount { get; }
        public string ReasonId { get; }
        public IReadOnlyList<string> LocationIds { get; }
        public bool IsOpen { get; }
        public bool HasIsOpen { get; }
        public string AbilityId { get; }
        public string CardInstanceId { get; }
        public string Mode { get; }
        public string EffectOrder { get; }
        public string ExecutingPlayerId { get; }
        public string TargetInfluenceId { get; }
        public string TargetSlotId { get; }
        public string InfluenceSourceId { get; }
        public string InfluenceItemTypeId { get; set; } = "";
        public NormalizedValue InfluenceSupplement { get; set; }
        public string OwnerSubjectId { get; }
        public string ReplacementSourceId { get; }
        public string ReplacementOwnerId { get; }
        public string CauseKind { get; }
        public string PlacementFailurePolicy { get; }
        public string Destination { get; }
        public string Operation { get; }
        public string CandidateSetId { get; }
        public int CandidateSetVersion { get; }
        public bool HasCandidateScope { get; }
        public IReadOnlyList<string> CandidateIds { get; }
        public int MinSelections { get; }
        public int MaxSelections { get; }
        public string PromptKey { get; }
        public string MarkerId { get; }
        public string FacilityId { get; }
        public string FacilityInstanceId { get; }
        public int SourceSlotIndex { get; }
        public NormalizedValue RawArguments { get; }
        public string SubjectFilter { get; internal set; } = string.Empty;
        public IReadOnlyList<string> ExcludedSubjectKeys { get; internal set; } = new List<string>();
        public IReadOnlyList<LuaEffectSpec>[] NestedEffectGroups { get; }
    }

    public sealed class LuaCandidatePatch
    {
        public LuaCandidatePatch(string operation, IReadOnlyList<string> ids, string reasonCode)
        {
            Operation = operation ?? string.Empty;
            Ids = ids == null ? new List<string>().AsReadOnly() : new List<string>(ids).AsReadOnly();
            ReasonCode = reasonCode ?? string.Empty;
        }

        public string Operation { get; }
        public IReadOnlyList<string> Ids { get; }
        public string ReasonCode { get; }
    }

    public sealed class LuaValuationPreviewNode
    {
        public int ProtocolVersion = YC.Domain.Effects.ValuationPreviewNode.CurrentProtocolVersion;
        public string Id = string.Empty;
        public string Mode = YC.Domain.Effects.ValuationPreviewModes.Sequence;
        public double Weight = 1.0;
        public int Rolls = 1;
        public bool Optional;
        public List<LuaEffectSpec> Effects = new List<LuaEffectSpec>();
        public YC.Domain.Effects.ValuationPreviewSummary Summary;
        public List<LuaValuationPreviewNode> Branches = new List<LuaValuationPreviewNode>();
    }

    public sealed class LuaInvocationResult
    {
        private LuaInvocationResult(
            LuaInvocationStatus status,
            LuaFailureCode failureCode,
            string diagnostic,
            string contentId,
            string handlerId,
            string definitionVersion,
            string contentHash,
            IReadOnlyList<LuaEffectSpec> effects,
            IReadOnlyList<LuaCandidatePatch> candidatePatches)
        {
            Status = status;
            FailureCode = failureCode;
            Diagnostic = diagnostic;
            ContentId = contentId;
            HandlerId = handlerId;
            DefinitionVersion = definitionVersion;
            ContentHash = contentHash;
            Effects = effects;
            CandidatePatches = candidatePatches;
        }

        public LuaInvocationStatus Status { get; }
        public LuaFailureCode FailureCode { get; }
        public string Diagnostic { get; }
        public string ContentId { get; }
        public string HandlerId { get; }
        public string DefinitionVersion { get; }
        public string ContentHash { get; }
        public IReadOnlyList<LuaEffectSpec> Effects { get; }
        public NormalizedValue Memory { get; private set; }
        internal LuaInvocationResult WithMemory(NormalizedValue memory)
        {
            Memory = memory?.Clone();
            return this;
        }
        public IReadOnlyList<YC.Domain.Effects.SettlementOfferDefinition> SettlementOffers { get; private set; } = Array.Empty<YC.Domain.Effects.SettlementOfferDefinition>();
        public YC.Domain.Effects.SettlementAvailabilityResult SettlementAvailability { get; private set; }
        public NormalizedValue AbilityQueryResult { get; private set; }
        public LuaValuationPreviewNode ValuationPreview { get; private set; }
        public int OperatorDispatchCountDelta { get; private set; }
        internal static LuaInvocationResult ValuationPreviewSuccess(LuaScriptDefinition definition, LuaValuationPreviewNode preview)
        { var result = Success(definition, Array.Empty<LuaEffectSpec>()); result.ValuationPreview = preview; return result; }
        internal static LuaInvocationResult DispatchPatchSuccess(LuaScriptDefinition definition, int delta)
        { var result = Success(definition, Array.Empty<LuaEffectSpec>()); result.OperatorDispatchCountDelta = delta; return result; }
        public string RewriteOperation { get; private set; } = "";
        internal static LuaInvocationResult RewriteSuccess(LuaScriptDefinition definition, string operation, IReadOnlyList<LuaEffectSpec> effects)
        { var result = Success(definition, effects); result.RewriteOperation = operation; return result; }
        internal static LuaInvocationResult QuerySuccess(LuaScriptDefinition definition, NormalizedValue value)
        { var result = Success(definition, Array.Empty<LuaEffectSpec>()); result.AbilityQueryResult = value; return result; }
        internal static LuaInvocationResult SettlementSuccess(LuaScriptDefinition definition, IReadOnlyList<YC.Domain.Effects.SettlementOfferDefinition> offers, YC.Domain.Effects.SettlementAvailabilityResult availability)
        { var result = Success(definition, Array.Empty<LuaEffectSpec>()); result.SettlementOffers = offers ?? Array.Empty<YC.Domain.Effects.SettlementOfferDefinition>(); result.SettlementAvailability = availability; return result; }
        public IReadOnlyList<LuaCandidatePatch> CandidatePatches { get; }

        public bool IsSuccess => Status == LuaInvocationStatus.Success;

        internal static LuaInvocationResult Success(
            LuaScriptDefinition definition,
            IReadOnlyList<LuaEffectSpec> effects)
        {
            return Success(definition, effects, Array.Empty<LuaCandidatePatch>());
        }

        internal static LuaInvocationResult Success(
            LuaScriptDefinition definition,
            IReadOnlyList<LuaEffectSpec> effects,
            IReadOnlyList<LuaCandidatePatch> candidatePatches)
        {
            return new LuaInvocationResult(
                LuaInvocationStatus.Success,
                LuaFailureCode.None,
                string.Empty,
                definition.ContentId,
                definition.HandlerId,
                definition.DefinitionVersion,
                definition.ContentHash,
                effects,
                candidatePatches);
        }

        internal static LuaInvocationResult Failure(
            LuaScriptDefinition definition,
            LuaFailureCode failureCode,
            string diagnostic)
        {
            return new LuaInvocationResult(
                LuaInvocationStatus.Faulted,
                failureCode,
                diagnostic,
                definition == null ? string.Empty : definition.ContentId,
                definition == null ? string.Empty : definition.HandlerId,
                definition == null ? string.Empty : definition.DefinitionVersion,
                definition == null ? string.Empty : definition.ContentHash,
                Array.Empty<LuaEffectSpec>(),
                Array.Empty<LuaCandidatePatch>());
        }
    }

    public static class LuaContentHasher
    {
        private const int MaxCacheEntries = 1024;
        private const int MaxCachedSourceLength = 32 * 1024;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> HashCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        public static string ComputeSha256(string source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (source.Length <= MaxCachedSourceLength && HashCache.TryGetValue(source, out string cached))
                return cached;

            string computed;
            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(source));
                StringBuilder builder = new StringBuilder(bytes.Length * 2);
                for (int i = 0; i < bytes.Length; i++)
                {
                    builder.Append(bytes[i].ToString("x2"));
                }

                computed = builder.ToString();
            }

            if (source.Length <= MaxCachedSourceLength)
            {
                if (HashCache.Count >= MaxCacheEntries) HashCache.Clear();
                HashCache.TryAdd(source, computed);
            }
            return computed;
        }
    }
}
