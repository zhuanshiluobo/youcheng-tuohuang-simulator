using System;
using System.Collections.Generic;
using System.Linq;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Facilities;
using YC.Domain.Rules;
using YC.Domain.State;

namespace YC.Infrastructure.Lua
{
    public sealed class LuaEffectCompilationContext
    {
        public GameState State { get; set; }
        public EffectRegistry Registry { get; set; }
        public AbilitySourceRef AuthorizedSource { get; set; }
        public AbilityVersionRef AuthorizedVersion { get; set; }
        public string SourceId { get; set; } = string.Empty;
        public string ContentInstanceId { get; set; } = string.Empty;
        public string AbilityId { get; set; } = string.Empty;
        public string CompletionHandlerId { get; set; } = string.Empty;
        internal LuaScriptDefinition ContinuationTarget { get; set; }
        public string StableKeyPrefix { get; set; } = string.Empty;
        public int PlayerId { get; set; } = -1;
    }

    public sealed class LuaEffectCompilationFault
    {
        public LuaEffectCompilationFault(
            LuaFailureCode code,
            string diagnostic,
            int effectIndex = -1)
        {
            Code = code;
            Diagnostic = diagnostic ?? string.Empty;
            EffectIndex = effectIndex;
        }

        public LuaFailureCode Code { get; }
        public string Diagnostic { get; }
        public int EffectIndex { get; }
    }

    public sealed class LuaEffectTypeRegistration
    {
        public LuaEffectTypeRegistration(
            string effectTypeId,
            Func<LuaEffectSpec, string> validator,
            Func<LuaEffectSpec, NormalizedValue> argumentBuilder)
        {
            if (string.IsNullOrEmpty(effectTypeId)) throw new ArgumentException("Effect 类型 ID 不能为空。", nameof(effectTypeId));
            if (argumentBuilder == null) throw new ArgumentNullException(nameof(argumentBuilder));
            EffectTypeId = effectTypeId;
            Validator = validator;
            ArgumentBuilder = argumentBuilder;
        }

        public string EffectTypeId { get; }
        public Func<LuaEffectSpec, string> Validator { get; }
        public Func<LuaEffectSpec, NormalizedValue> ArgumentBuilder { get; }
    }

    /// <summary>
    /// 运行时白名单。它是宿主适配层的索引，不会进入 GameState 或快照。
    /// </summary>
    public sealed class LuaEffectTypeCatalog
    {
        private readonly Dictionary<string, LuaEffectTypeRegistration> registrations =
            new Dictionary<string, LuaEffectTypeRegistration>(StringComparer.Ordinal);

        public LuaEffectTypeCatalog()
        {
            Register(new LuaEffectTypeRegistration(AbilityActionExecutor.DirectTypeId,
                spec => ItemTransferEffectExecutor.Number(spec.RawArguments, "apiVersion") != 1 ||
                    new[] { "itemId", "actionId" }.Any(field => string.IsNullOrEmpty(ItemTransferEffectExecutor.Text(spec.RawArguments, field))) ||
                    new[] { "omitEntryCost", "omitEntryAfterEffects", "omitMainAction" }.Any(field => ItemTransferEffectExecutor.Value(spec.RawArguments, field) is NormalizedValue value && value.Kind != NormalizedValueKind.Boolean) ? "action_direct_arguments_invalid" : "",
                CreateRawArguments));
            Register(new LuaEffectTypeRegistration(ResourceCollectionEffectExecutor.TypeId, spec => ResourceCollectionEffectExecutor.ValidateArguments(spec.RawArguments), CreateRawArguments));
            Register(new LuaEffectTypeRegistration(ResourcePaymentInsertionService.PickItemTypeId, spec => ResourcePaymentInsertionService.ValidatePickArguments(spec.RawArguments), CreateRawArguments));
            Register(new LuaEffectTypeRegistration(OrdinarySpecialActionChoice.TypeId, spec => OrdinarySpecialActionChoice.ValidateArguments(spec.RawArguments), CreateRawArguments));
            Register(new LuaEffectTypeRegistration(CarrierTokenPairReturnChoice.TypeId, spec => CarrierTokenPairReturnChoice.ValidateArguments(CarrierTokenPairReturnChoice.TypeId, spec.RawArguments), CreateRawArguments));
            Register(new LuaEffectTypeRegistration(CarrierTokenPairReturnChoice.SecondTypeId, spec => CarrierTokenPairReturnChoice.ValidateArguments(CarrierTokenPairReturnChoice.SecondTypeId, spec.RawArguments), CreateRawArguments));
            Register(new LuaEffectTypeRegistration(TransferCountChoiceFlow.TypeId, spec => TransferCountChoiceFlow.ValidateArguments(TransferCountChoiceFlow.TypeId, spec.RawArguments), CreateRawArguments));
            Register(new LuaEffectTypeRegistration(TransferCountChoiceFlow.SequenceTypeId, spec => TransferCountChoiceFlow.ValidateArguments(TransferCountChoiceFlow.SequenceTypeId, spec.RawArguments), CreateRawArguments));
            Register(new LuaEffectTypeRegistration(ResourceExchangeFlow.TypeId, spec => ResourceExchangeFlow.ValidateArguments(spec.RawArguments), CreateRawArguments));
            Register(new LuaEffectTypeRegistration(AllocationEffects.TypeId, spec => AllocationEffects.ValidateArguments(spec.RawArguments, spec.AllocationOptions, spec.NestedEffectGroups?.Length ?? 0), spec => spec.RawArguments.Clone()));
            Register(new LuaEffectTypeRegistration(
                EffectTypeIds.Condition,
                spec => spec == null || spec.NestedEffectGroups == null || spec.NestedEffectGroups.Length < 2
                    ? "Condition 必须提供 leftEffects 和 rightEffects。"
                    : ItemTransferEffectExecutor.Value(spec.RawArguments, "ruleCondition") is NormalizedValue role && role.Kind != NormalizedValueKind.Boolean
                        ? "规则条件标记必须为布尔值。" : EffectRegistry.ValidateConditionArguments(spec.RawArguments),
                spec => spec.RawArguments == null
                    ? NormalizedValue.CreateObject(new List<NormalizedValueEntry>())
                    : spec.RawArguments.Clone()));
            Register(new LuaEffectTypeRegistration(
                "effect.resource.gain",
                spec => spec.RawArguments != null ? ResourceEffectExecutor.ValidateGainArguments(spec.RawArguments) :
                    IsResourceType(spec.ResourceTypeId) ? string.Empty : "资源类型未登记。",
                spec => spec.RawArguments != null ? CreateRawArguments(spec) : CreateArguments(spec, true)));
            Register(new LuaEffectTypeRegistration(
                "effect.resource.pay",
                spec => spec.RawArguments != null ? (ResourcePaymentDemandParser.IsTotal(spec.RawArguments)
                    ? ResourcePaymentDemandParser.TryParse(spec.RawArguments, out _, out _)
                    : ResourceEffectExecutor.ValidateCompositePayment(spec.RawArguments)) :
                    IsResourceType(spec.ResourceTypeId) ? string.Empty : "资源类型未登记。",
                spec => spec.RawArguments != null ? CreateRawArguments(spec) : CreateArguments(spec, true)));
            Register(new LuaEffectTypeRegistration(
                "effect.score.gain",
                null,
                spec => CreateArguments(spec, false)));
            Register(new LuaEffectTypeRegistration(
                SetLocationsOpenEffectExecutor.EffectTypeId,
                ValidateLocationsOpen,
                CreateLocationsOpenArguments));
            Register(new LuaEffectTypeRegistration(
                CityMoveEffectTypeIds.Move,
                ValidateRawObject,
                CreateRawArguments));
            Register(new LuaEffectTypeRegistration(
                InfluenceEffectTypeIds.PlaceInfluence,
                ValidateInfluence,
                CreateInfluenceArguments));
            Register(new LuaEffectTypeRegistration(
                InfluenceEffectTypeIds.RemoveInfluence,
                ValidateInfluence,
                CreateInfluenceArguments));
            Register(new LuaEffectTypeRegistration(
                InfluenceEffectTypeIds.MoveInfluence,
                ValidateInfluence,
                CreateInfluenceArguments));
            Register(new LuaEffectTypeRegistration(
                InfluenceEffectTypeIds.ReplaceInfluence,
                ValidateInfluence,
                CreateInfluenceArguments));
            Register(new LuaEffectTypeRegistration(
                CityStyleSpecialActionEffectTypeIds.OperatePlayerMarker,
                spec => YC.Domain.Items.PlayerMarkerOperation.ValidateArguments(spec.RawArguments),
                spec => spec.RawArguments.Clone()));
            Register(new LuaEffectTypeRegistration(
                EventCardEffectTypeIds.Resolve,
                ValidateRawObject,
                CreateRawArguments));
            Register(new LuaEffectTypeRegistration(
                CharacterAbilityEffectExecutor.AbilityEffectTypeId,
                ValidateCharacterAbility,
                CreateCharacterAbilityArguments));
            Register(new LuaEffectTypeRegistration(
                CharacterCoverEffectExecutor.EffectTypeId,
                spec => ItemTransferEffectExecutor.Value(spec.RawArguments, "apiVersion") == null ? CharacterCoverEffectExecutor.PublicNormalCoverReason : CharacterCoverEffectExecutor.ValidateArguments(spec.RawArguments),
                CreateRawArguments));

            string[] genericTypes =
            {
                CleanupObligation.ScheduleType,
                ExpansionSetupFlow.ProtectFromDiscardTypeId,
                ExpansionSetupFlow.ReleaseUnselectedEnterprisesTypeId,
                ExpansionSetupFlow.ActivateExtraEnterpriseTypeId,
                EventCardEffectTypeIds.SkipChoice,
                ContentPrimitiveEffectExecutor.IncompleteEffect,
                CityStyleMarkerReturnChoice.TypeId,
                ContentLifecycleEffectExecutor.RetireFacilityTypeId, ContentLifecycleEffectExecutor.ReturnMarkerTypeId, RewardGrantEffectExecutor.TypeId,
                YC.Domain.Influence.RewardAcquisitionFlow.TypeId,
                ResourceLossEffectExecutor.TypeId,
                ContentPrimitiveEffectExecutor.StoreRemoved, ContentPrimitiveEffectExecutor.ClearRouteRoad,
                ItemTransferEffectExecutor.RefillTypeId, ItemTransferEffectExecutor.RefreshTypeId,
                CharacterLifecycleService.ConsumeSourceTypeId,
                ResourcePaymentSubstitutionEffectExecutor.TypeId,
                OperatorDispatchFlow.ReplaceTypeId,
                CityStyleSpecialActionEffectTypeIds.GrantMainActions,
                FacilitySelectionEffectExecutor.PanelTypeId,
                ContentPrimitiveEffectExecutor.OverrideNextStartPlayer,
                ContentPrimitiveEffectExecutor.ActivateFacilityEntry,
                ContentPrimitiveEffectExecutor.ChooseResources,
                ItemTransferEffectExecutor.TypeId,
                DeckShuffleEffectExecutor.TypeId,
                LuaDomainEffectTypeIds.Choice,
                LuaDomainEffectTypeIds.RollDice,
                LuaDomainEffectTypeIds.ResourceDiscount,
                LuaDomainEffectTypeIds.ResourceSell,
                LuaDomainEffectTypeIds.LoseScore,
                LuaDomainEffectTypeIds.PlaceRoad,
                LuaDomainEffectTypeIds.OperateToken,
                LuaDomainEffectTypeIds.ShuffleFacilityDeck,
                LuaDomainEffectTypeIds.MoveFacilityCard,
                LuaDomainEffectTypeIds.RotateFacilityCard,
                LuaDomainEffectTypeIds.RevealCharacterCard,
                LuaDomainEffectTypeIds.SetCharacterDoubleUseRule,
                LuaDomainEffectTypeIds.MoveCharacterCard,
                LuaDomainEffectTypeIds.ActivateCharacterEffect,
                LuaDomainEffectTypeIds.DispatchOperator,
                LuaDomainEffectTypeIds.UpgradeEnterprise,
                LuaDomainEffectTypeIds.ActivateEnterpriseSpecial,
                LuaDomainEffectTypeIds.SwitchDepartment,
                YC.Domain.Enterprises.EnterpriseDistinctUpgradeFlow.TypeId,
                YC.Domain.Enterprises.EnterpriseEffectExecutor.ChangeLevelTypeId,
                YC.Domain.Enterprises.EnterpriseEffectExecutor.UpgradeAllPlayersTypeId,
                YC.Domain.Enterprises.EnterpriseSpecialSelectionExecutor.UpgradeThenActivateTypeId,
                YC.Domain.Enterprises.EnterpriseSpecialSelectionExecutor.ActivateAllTypeId,
                LuaDomainEffectTypeIds.ExecuteMainAction,
                LuaDomainEffectTypeIds.OpenPlayerTaskGroup,
                LuaDomainEffectTypeIds.MainActionDeploy,
                LuaDomainEffectTypeIds.MainActionDispatch,
                LuaDomainEffectTypeIds.MainActionBuild,
                LuaDomainEffectTypeIds.MainActionMoveCity,
                LuaDomainEffectTypeIds.MainActionSpecial,
                LuaDomainEffectTypeIds.DeclareCityStyle,
                FacilityEntryEffectTypeIds.Build,
                ExplorationEffectTypeIds.Explore
            };
            genericTypes = genericTypes.Concat(CharacterContentEffectExecutor.Constructors.Values.Select(suffix => CharacterContentEffectExecutor.Prefix + suffix)).Concat(ContentTransactionEffectExecutor.Constructors.Values.Select(suffix => ContentTransactionEffectExecutor.Prefix + suffix)).ToArray();
            for (int i = 0; i < genericTypes.Length; i++)
            {
                string typeId = genericTypes[i];
                Register(new LuaEffectTypeRegistration(typeId, spec => ValidateGenericArguments(typeId, spec), CreateRawArguments));
            }
        }

        private static string ValidateGenericArguments(string typeId, LuaEffectSpec spec)
        {
            string retired = ContentPrimitiveEffectExecutor.RetiredMarkerContractReason(typeId, spec?.RawArguments);
            if (retired.Length > 0) return retired;
            if (typeId == LuaDomainEffectTypeIds.ExecuteMainAction) return GenericLuaEffectExecutor.ValidateMainActionArguments(spec?.RawArguments);
            if (typeId == CityStyleSpecialActionEffectTypeIds.GrantMainActions) return CityStyleSpecialActionEffectExecutor.ValidateGrantArguments(spec?.RawArguments);
            if(typeId==CleanupObligation.ScheduleType) return CleanupObligation.ValidateArguments(spec?.RawArguments);
            if (typeId == FacilitySelectionEffectExecutor.PanelTypeId) return FacilitySelectionEffectExecutor.ValidatePanelArguments(spec?.RawArguments);
            if (typeId == CharacterLifecycleService.ConsumeSourceTypeId) return SettlementHostProtocol.ValidateConsumeSourceArguments(spec?.RawArguments);
            if (typeId == ResourcePaymentSubstitutionEffectExecutor.TypeId) return ResourcePaymentSubstitutionEffectExecutor.ValidateArguments(spec?.RawArguments);
            if (typeId == ResourceLossEffectExecutor.TypeId) return ResourceLossEffectExecutor.ValidateArguments(spec?.RawArguments);
            if (typeId == LuaDomainEffectTypeIds.Choice) return GenericLuaEffectExecutor.ValidateChoiceArguments(spec?.RawArguments);
            if (typeId == ExplorationEffectTypeIds.Explore) return ExplorationContract.ValidateArguments(spec?.RawArguments);
            if (typeId == FacilityEntryEffectTypeIds.Build && FacilityBuildContract.IsV3(spec?.RawArguments)) return FacilityBuildContract.ValidateArguments(spec.RawArguments);
            if (typeId == FacilityEntryEffectTypeIds.Build && new[] { "allowDecline", "effectId", "includeStoredFacilities", "excludeRainbow", "maxGoldVoucherCost", "resourceDiscount", "paymentOptions", "alternativePayment" }.Any(k => ItemTransferEffectExecutor.Value(spec?.RawArguments, k) != null))
                return "build_contract_version_required";
            string error = ValidateRawObject(spec);
            if (error.Length > 0) return error;
            if (CharacterContentEffectExecutor.IsPublic(typeId)) return CharacterContentEffectExecutor.ValidateArguments(typeId, spec.RawArguments);
            if (ContentTransactionEffectExecutor.IsType(typeId)) return ContentTransactionEffectExecutor.ValidateArguments(typeId, spec.RawArguments);
            if (typeId == LuaDomainEffectTypeIds.RollDice) return DiceRollEffectExecutor.ValidateArguments(spec.RawArguments);
            if (typeId == EventCardEffectTypeIds.SkipChoice) return EventCardEffectExecutor.ValidateSkipChoiceArguments(spec.RawArguments);
            if (typeId == ExpansionSetupFlow.ReleaseUnselectedEnterprisesTypeId) return ExpansionSetupFlow.ValidateReleaseUnselectedArguments(spec.RawArguments);
            if (typeId == ExpansionSetupFlow.ActivateExtraEnterpriseTypeId) return ExpansionSetupFlow.ValidateActivateExtraEnterpriseArguments(spec.RawArguments);
            if (typeId == RewardGrantEffectExecutor.TypeId) return RewardGrantEffectExecutor.ValidateArguments(spec.RawArguments);
            if (ContentLifecycleEffectExecutor.PublicTypeIds.Contains(typeId)) return ContentLifecycleEffectExecutor.ValidateArguments(typeId, spec.RawArguments);
            if(typeId==CityStyleMarkerReturnChoice.TypeId)return CityStyleMarkerReturnChoice.ValidateArguments(spec.RawArguments);
            if (ContentPrimitiveEffectExecutor.ContentFlowTypeIds.Contains(typeId)) return ContentPrimitiveEffectExecutor.ValidateContentFlow(typeId, spec.RawArguments);
            if (typeId == ItemTransferEffectExecutor.RefillTypeId || typeId == ItemTransferEffectExecutor.RefreshTypeId) return ItemTransferEffectExecutor.Value(spec.RawArguments, "apiVersion") == null ? "supply_arguments_incomplete" : ItemTransferEffectExecutor.ValidateSupplyArguments(typeId, spec.RawArguments);
            if (typeId == LuaDomainEffectTypeIds.ResourceSell && ItemTransferEffectExecutor.Value(spec.RawArguments, "apiVersion") != null) return ContentPrimitiveEffectExecutor.ValidateSaleArguments(spec.RawArguments);
            if (typeId == OperatorDispatchFlow.TypeId || typeId == OperatorDispatchFlow.ReplaceTypeId) return OperatorDispatchFlow.ValidateArguments(typeId, spec.RawArguments);
            if (typeId == LuaDomainEffectTypeIds.SetCharacterDoubleUseRule) return CharacterLifecycleService.ValidateArguments(typeId, spec.RawArguments);
            if (typeId == LuaDomainEffectTypeIds.ActivateCharacterEffect) return CharacterAbilityEffectExecutor.ValidateStandaloneArguments(spec.RawArguments);
            if (typeId == LuaDomainEffectTypeIds.PlaceRoad || typeId == LuaDomainEffectTypeIds.OperateToken)
                return YC.Domain.Movement.MapOperationEffectExecutor.ValidateArguments(typeId, spec.RawArguments);
            if (YC.Domain.Enterprises.EnterpriseEffectExecutor.IsEnterpriseType(typeId))
                return YC.Domain.Enterprises.EnterpriseEffectExecutor.MissingFields(typeId, spec.RawArguments).Count > 0 ? "" : YC.Domain.Enterprises.EnterpriseEffectExecutor.ValidateArguments(typeId, spec.RawArguments);
            if (typeId == ItemTransferEffectExecutor.TypeId || typeId == LuaDomainEffectTypeIds.MoveFacilityCard || typeId == LuaDomainEffectTypeIds.MoveCharacterCard)
                return ItemTransferEffectExecutor.MissingTransferFields(typeId, spec.RawArguments).Count > 0 ? "" : ItemTransferEffectExecutor.ValidateArguments(typeId, spec.RawArguments);
            if (typeId == DeckShuffleEffectExecutor.TypeId || typeId == LuaDomainEffectTypeIds.ShuffleFacilityDeck)
                return DeckShuffleEffectExecutor.MissingFields(typeId, spec.RawArguments).Count > 0 ? "" : DeckShuffleEffectExecutor.ValidateArguments(typeId, spec.RawArguments);
            return "";
        }

        public void Register(LuaEffectTypeRegistration registration)
        {
            if (registration == null) throw new ArgumentNullException(nameof(registration));
            if (registrations.ContainsKey(registration.EffectTypeId))
            {
                throw new InvalidOperationException("Lua Effect 类型重复注册：" + registration.EffectTypeId);
            }

            registrations.Add(registration.EffectTypeId, registration);
        }

        public bool TryGet(string effectTypeId, out LuaEffectTypeRegistration registration)
        {
            return registrations.TryGetValue(effectTypeId ?? string.Empty, out registration);
        }

        private static string ValidateRawObject(LuaEffectSpec spec)
        {
            return spec == null || spec.RawArguments == null || spec.RawArguments.Kind != NormalizedValueKind.Object
                ? "Lua Effect 参数必须是对象。" : string.Empty;
        }

        private static NormalizedValue CreateRawArguments(LuaEffectSpec spec)
        {
            return spec.RawArguments == null
                ? NormalizedValue.CreateObject(new List<NormalizedValueEntry>())
                : spec.RawArguments.Clone();
        }

        private static NormalizedValue CreateArguments(LuaEffectSpec spec, bool includeResource)
        {
            var entries = new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry
                {
                    Name = "amount",
                    Value = NormalizedValue.CreateInteger(spec.Amount)
                },
                new NormalizedValueEntry
                {
                    Name = "executingPlayer",
                    Value = NormalizedValue.CreateStableReference("player", spec.RecipientPlayerId)
                }
            };

            if (includeResource)
            {
                entries.Add(new NormalizedValueEntry
                {
                    Name = "resourceType",
                    Value = NormalizedValue.CreateString(NormalizeResourceType(spec.ResourceTypeId))
                });
            }

            if (!string.IsNullOrEmpty(spec.ReasonId))
            {
                entries.Add(new NormalizedValueEntry
                {
                    Name = "reasonId",
                    Value = NormalizedValue.CreateString(spec.ReasonId)
                });
            }

            return NormalizedValue.CreateObject(entries);
        }

        private static bool IsResourceType(string resourceType)
        {
            return resourceType == ResourceType.Originium.ToString() ||
                   resourceType == ResourceType.OriginiumShard.ToString() ||
                   resourceType == ResourceType.Iron.ToString() ||
                   resourceType == ResourceType.PureOriginium.ToString() ||
                   resourceType == ResourceType.GoldVoucher.ToString() ||
                   resourceType == "originium" || resourceType == "originium_shard" || resourceType == "iron" ||
                   resourceType == "pure_originium" || resourceType == "gold_voucher";
        }

        private static string NormalizeResourceType(string resourceType)
        {
            string value = (resourceType ?? string.Empty).Replace("_", string.Empty).ToLowerInvariant();
            if (value == "originium") return ResourceType.Originium.ToString();
            if (value == "originiumshard") return ResourceType.OriginiumShard.ToString();
            if (value == "iron") return ResourceType.Iron.ToString();
            if (value == "pureoriginium") return ResourceType.PureOriginium.ToString();
            if (value == "goldvoucher") return ResourceType.GoldVoucher.ToString();
            return resourceType ?? string.Empty;
        }

        private static string ValidateFacilityEntry(LuaEffectSpec spec)
        {
            return spec == null || string.IsNullOrWhiteSpace(spec.Operation)
                ? "FacilityEntry 必须提供 operation。"
                : string.Empty;
        }

        private static NormalizedValue CreateFacilityEntryArguments(LuaEffectSpec spec)
        {
            var entries = new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry { Name = "operation", Value = NormalizedValue.CreateString(spec.Operation) },
                new NormalizedValueEntry { Name = "candidateSetId", Value = NormalizedValue.CreateString(spec.CandidateSetId) },
                new NormalizedValueEntry { Name = "candidateResolutionId", Value = NormalizedValue.CreateString(spec.CandidateSetId) },
                new NormalizedValueEntry { Name = "candidateSetVersion", Value = NormalizedValue.CreateInteger(spec.CandidateSetVersion) },
                new NormalizedValueEntry { Name = "candidateIds", Value = CreateCandidateArray(spec.CandidateIds) },
                new NormalizedValueEntry { Name = "minSelections", Value = NormalizedValue.CreateInteger(spec.MinSelections) },
                new NormalizedValueEntry { Name = "maxSelections", Value = NormalizedValue.CreateInteger(spec.MaxSelections) },
                new NormalizedValueEntry { Name = "promptKey", Value = NormalizedValue.CreateString(spec.PromptKey) },
                new NormalizedValueEntry { Name = "amount", Value = NormalizedValue.CreateInteger(spec.Amount) },
                new NormalizedValueEntry { Name = "resourceType", Value = NormalizedValue.CreateString(spec.ResourceTypeId) },
                new NormalizedValueEntry { Name = "markerId", Value = NormalizedValue.CreateString(spec.MarkerId) },
                new NormalizedValueEntry { Name = "sourceSlotIndex", Value = NormalizedValue.CreateInteger(spec.SourceSlotIndex) }
            };
            if (!string.IsNullOrEmpty(spec.ExecutingPlayerId))
            {
                entries.Add(new NormalizedValueEntry
                {
                    Name = "executingPlayer",
                    Value = NormalizedValue.CreateStableReference("player", spec.ExecutingPlayerId)
                });
            }
            if (!string.IsNullOrEmpty(spec.FacilityId))
            {
                entries.Add(new NormalizedValueEntry { Name = "facilityId", Value = NormalizedValue.CreateString(spec.FacilityId) });
            }
            if (!string.IsNullOrEmpty(spec.FacilityInstanceId))
            {
                entries.Add(new NormalizedValueEntry { Name = "facilityInstanceId", Value = NormalizedValue.CreateStableReference("facility", spec.FacilityInstanceId) });
            }
            return NormalizedValue.CreateObject(entries);
        }

        private static string ValidateLocationsOpen(LuaEffectSpec spec)
        {
            if (spec == null || !spec.HasIsOpen || spec.LocationIds == null)
            {
                return "SetLocationsOpen 必须同时提供 locations 和 isOpen。";
            }

            if (spec.LocationIds.Count > SetLocationsOpenEffectExecutor.MaxLocationCount)
            {
                return "SetLocationsOpen 一次最多只能设置 " +
                       SetLocationsOpenEffectExecutor.MaxLocationCount + " 个地块。";
            }

            for (int i = 0; i < spec.LocationIds.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(spec.LocationIds[i]))
                {
                    return "SetLocationsOpen 的地块 ID 不能为空。";
                }
            }

            return string.Empty;
        }

        private static NormalizedValue CreateLocationsOpenArguments(LuaEffectSpec spec)
        {
            var locationValues = new List<NormalizedValue>();
            var locationIds = new List<string>(spec.LocationIds ?? Array.Empty<string>());
            locationIds.Sort(StringComparer.Ordinal);
            for (int i = locationIds.Count - 1; i > 0; i--)
            {
                if (string.Equals(locationIds[i], locationIds[i - 1], StringComparison.Ordinal))
                {
                    locationIds.RemoveAt(i);
                }
            }

            for (int i = 0; i < locationIds.Count; i++)
            {
                locationValues.Add(NormalizedValue.CreateStableReference("location", locationIds[i]));
            }

            return NormalizedValue.CreateObject(new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry
                {
                    Name = "isOpen",
                    Value = NormalizedValue.CreateBoolean(spec.IsOpen)
                },
                new NormalizedValueEntry
                {
                    Name = "locations",
                    Value = NormalizedValue.CreateArray(locationValues)
                },
                new NormalizedValueEntry
                {
                    Name = "reasonId",
                    Value = NormalizedValue.CreateString(
                        string.IsNullOrWhiteSpace(spec.ReasonId) ? "rule.unspecified" : spec.ReasonId)
                }
            });
        }

        private static string ValidateCharacterAbility(LuaEffectSpec spec)
        {
            if (spec == null || string.IsNullOrEmpty(spec.AbilityId) ||
                string.IsNullOrEmpty(spec.CardInstanceId) || string.IsNullOrEmpty(spec.Mode))
            {
                return "CharacterAbility 必须同时提供 abilityId、cardInstanceId 和 mode。";
            }

            return CharacterAbilityCatalog.IsRegistered(spec.AbilityId)
                ? string.Empty
                : "CharacterAbility 未登记：" + spec.AbilityId;
        }

        private static NormalizedValue CreateCharacterAbilityArguments(LuaEffectSpec spec)
        {
            return NormalizedValue.CreateObject(new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry
                {
                    Name = "abilityId",
                    Value = NormalizedValue.CreateString(spec.AbilityId)
                },
                new NormalizedValueEntry
                {
                    Name = "cardInstanceId",
                    Value = NormalizedValue.CreateStableReference("character_card", spec.CardInstanceId)
                },
                new NormalizedValueEntry
                {
                    Name = "mode",
                    Value = NormalizedValue.CreateString(spec.Mode)
                },
                new NormalizedValueEntry
                {
                    Name = "effectOrder",
                    Value = NormalizedValue.CreateString(spec.EffectOrder)
                }
            });
        }

        private static string ValidateInfluence(LuaEffectSpec spec)
        {
            if (spec != null && InfluenceSelectionFlow.IsSelection(spec.EffectTypeId, spec.RawArguments))
                return spec.NestedEffectGroups != null && spec.NestedEffectGroups.Any(g => g != null && g.Count > 0)
                    ? "influence_selection_body_rejected" : InfluenceSelectionFlow.ValidateArguments(spec.EffectTypeId, spec.RawArguments);
            // 严格移除使用完整规范化 RawArguments，不能先按旧单目标 DTO 的空字段拒绝。
            if (spec != null && spec.EffectTypeId == InfluenceEffectTypeIds.RemoveInfluence && spec.RawArguments != null)
                return InfluenceEffectExecutor.ValidateRemoveSpec(EffectSpec.Create(spec.EffectTypeId, spec.RawArguments));
            if (spec == null || string.IsNullOrWhiteSpace(spec.ExecutingPlayerId)) return "影响力 Effect 必须提供 executingPlayer。";
            if (string.IsNullOrWhiteSpace(spec.CauseKind)) return "影响力 Effect 必须提供 causeKind。";
            if (spec.EffectTypeId == InfluenceEffectTypeIds.PlaceInfluence)
            {
                return string.IsNullOrWhiteSpace(spec.InfluenceSourceId)
                    ? "PlaceInfluence 必须提供 influenceSource。"
                    : string.Empty;
            }

            if (spec.EffectTypeId == InfluenceEffectTypeIds.RemoveInfluence ||
                spec.EffectTypeId == InfluenceEffectTypeIds.MoveInfluence)
            {
                if (spec.EffectTypeId == InfluenceEffectTypeIds.RemoveInfluence &&
                    string.IsNullOrWhiteSpace(spec.TargetInfluenceId) &&
                    (spec.CandidateIds == null || spec.CandidateIds.Count == 0))
                {
                    return "RemoveInfluence 必须提供 targetInfluence 或 candidateScope。";
                }
                if (spec.EffectTypeId == InfluenceEffectTypeIds.MoveInfluence &&
                    string.IsNullOrWhiteSpace(spec.TargetInfluenceId)) return "影响力 Effect 必须提供 targetInfluence。";
                // 缺少目标槽时由同一基础移动事务产生正式合法地图目标。
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(spec.TargetInfluenceId) ||
                string.IsNullOrWhiteSpace(spec.ReplacementSourceId) ||
                string.IsNullOrWhiteSpace(spec.ReplacementOwnerId))
            {
                return "ReplaceInfluence 必须提供 targetInfluence、replacementSource 和 replacementOwner。";
            }

            return spec.PlacementFailurePolicy == "keep_removal"
                ? string.Empty
                : "ReplaceInfluence 只允许 placementFailurePolicy=keep_removal。";
        }

        private static NormalizedValue CreateInfluenceArguments(LuaEffectSpec spec)
        {
            if (spec.RawArguments != null) return spec.RawArguments.Clone();
            var entries = new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry
                {
                    Name = "causeKind",
                    Value = NormalizedValue.CreateString(spec.CauseKind)
                },
                new NormalizedValueEntry
                {
                    Name = "executingPlayer",
                    Value = NormalizedValue.CreateStableReference("player", spec.ExecutingPlayerId)
                }
            };

            if (spec.InfluenceSupplement != null) entries.AddRange(spec.InfluenceSupplement.Properties.Select(p => new NormalizedValueEntry { Name = p.Name, Value = p.Value.Clone() }));
            if (!string.IsNullOrEmpty(spec.InfluenceItemTypeId)) entries.Add(new NormalizedValueEntry { Name = "itemTypeId", Value = NormalizedValue.CreateString(spec.InfluenceItemTypeId) });
            if (spec.EffectTypeId == InfluenceEffectTypeIds.PlaceInfluence)
            {
                entries.Add(new NormalizedValueEntry { Name = "influenceSource", Value = CreateSource(spec.InfluenceSourceId, string.IsNullOrEmpty(spec.OwnerSubjectId) ? spec.ExecutingPlayerId : spec.OwnerSubjectId) });
                if (spec.HasCandidateScope)
                    entries.Add(new NormalizedValueEntry { Name = "candidateScope", Value = CreateCandidateArray(spec.CandidateIds) });
                entries.Add(new NormalizedValueEntry { Name = "ownerSubject", Value = CreateSubject(string.IsNullOrEmpty(spec.OwnerSubjectId) ? spec.ExecutingPlayerId : spec.OwnerSubjectId) });
                if (!string.IsNullOrWhiteSpace(spec.TargetSlotId))
                {
                    if (!string.IsNullOrEmpty(spec.TargetSlotId)) entries.Add(new NormalizedValueEntry { Name = "targetSlotId", Value = NormalizedValue.CreateStableReference("slot", spec.TargetSlotId) });
                }
            }
            else if (spec.EffectTypeId == InfluenceEffectTypeIds.RemoveInfluence)
            {
                entries.Add(new NormalizedValueEntry { Name = "destination", Value = NormalizedValue.CreateString(string.IsNullOrEmpty(spec.Destination) ? "player_supply" : spec.Destination) });
                entries.Add(new NormalizedValueEntry { Name = "reasonId", Value = NormalizedValue.CreateString(string.IsNullOrEmpty(spec.ReasonId) ? "rule.unspecified" : spec.ReasonId) });
                if (!string.IsNullOrWhiteSpace(spec.TargetInfluenceId))
                {
                    entries.Add(new NormalizedValueEntry { Name = "targetInfluence", Value = NormalizedValue.CreateStableReference("influence", spec.TargetInfluenceId) });
                }
                else
                {
                    var candidateValues = new List<NormalizedValue>();
                    for (int i = 0; spec.CandidateIds != null && i < spec.CandidateIds.Count; i++)
                    {
                        candidateValues.Add(NormalizedValue.CreateStableReference("influence", spec.CandidateIds[i]));
                    }
                    entries.Add(new NormalizedValueEntry { Name = "candidateScope", Value = NormalizedValue.CreateArray(candidateValues) });
                }
            }
            else if (spec.EffectTypeId == InfluenceEffectTypeIds.MoveInfluence)
            {
                entries.Add(new NormalizedValueEntry { Name = "targetInfluence", Value = NormalizedValue.CreateStableReference("influence", spec.TargetInfluenceId) });
                if (!string.IsNullOrEmpty(spec.TargetSlotId)) entries.Add(new NormalizedValueEntry { Name = "targetSlotId", Value = NormalizedValue.CreateStableReference("slot", spec.TargetSlotId) });
            }
            else
            {
                entries.Add(new NormalizedValueEntry { Name = "placementFailurePolicy", Value = NormalizedValue.CreateString("keep_removal") });
                entries.Add(new NormalizedValueEntry { Name = "replacementOwner", Value = CreateSubject(spec.ReplacementOwnerId) });
                entries.Add(new NormalizedValueEntry { Name = "replacementSource", Value = CreateSource(spec.ReplacementSourceId, spec.ReplacementOwnerId) });
                entries.Add(new NormalizedValueEntry { Name = "targetInfluence", Value = NormalizedValue.CreateStableReference("influence", spec.TargetInfluenceId) });
            }

            if (spec.SubjectFilter.Length > 0) entries.Add(new NormalizedValueEntry { Name = "subjectFilter", Value = NormalizedValue.CreateString(spec.SubjectFilter) });
            if (spec.ExcludedSubjectKeys.Count > 0) entries.Add(new NormalizedValueEntry { Name = "excludedSubjectKeys", Value = ItemTransferEffectExecutor.Strings(spec.ExcludedSubjectKeys) });
            return NormalizedValue.CreateObject(entries);
        }

        private static NormalizedValue CreateSubject(string playerId)
        {
            if (playerId != null && playerId.StartsWith("company:", StringComparison.Ordinal))
                return ItemTransferEffectExecutor.Object("subjectType", NormalizedValue.CreateString("company"), "instanceId", NormalizedValue.CreateString(playerId.Substring("company:".Length)), "definitionId", NormalizedValue.CreateString(playerId.Substring("company:".Length)), "playerId", NormalizedValue.CreateInteger(-1));
            return NormalizedValue.CreateObject(new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry { Name = "instanceId", Value = NormalizedValue.CreateString(playerId ?? string.Empty) },
                new NormalizedValueEntry { Name = "playerId", Value = NormalizedValue.CreateInteger(ParsePlayerId(playerId)) },
                new NormalizedValueEntry { Name = "subjectType", Value = NormalizedValue.CreateString("player") }
            });
        }

        private static NormalizedValue CreateSource(string sourceId, string playerId)
        {
            return NormalizedValue.CreateObject(new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry { Name = "kind", Value = NormalizedValue.CreateString(playerId != null && playerId.StartsWith("company:", StringComparison.Ordinal) ? "company_supply" : "player_supply") },
                new NormalizedValueEntry { Name = "sourceId", Value = NormalizedValue.CreateString(sourceId ?? string.Empty) },
                new NormalizedValueEntry { Name = "subject", Value = CreateSubject(playerId) }
            });
        }

        private static int ParsePlayerId(string playerId)
        {
            if (string.IsNullOrEmpty(playerId)) return -1;
            var value = playerId.StartsWith("p", StringComparison.OrdinalIgnoreCase) ? playerId.Substring(1) : playerId;
            int parsed;
            return int.TryParse(value, out parsed) ? parsed : -1;
        }

        private static string ValidateCityStyleStep(LuaEffectSpec spec)
        {
            if (spec == null || string.IsNullOrWhiteSpace(spec.Operation) ||
                string.IsNullOrWhiteSpace(spec.ExecutingPlayerId)) return "特殊行动 ScriptStep 必须提供 operation 和 executingPlayer。";
            if (spec.MinSelections < 0 || spec.MaxSelections < spec.MinSelections) return "特殊行动选择数量约束无效。";
            return string.Empty;
        }

        private static string ValidateCityStyleGrant(LuaEffectSpec spec)
        {
            return spec == null || spec.Amount <= 0 ? "GrantMainActions 必须提供正 amount。" : string.Empty;
        }

        private static NormalizedValue CreateCityStyleArguments(LuaEffectSpec spec)
        {
            var entries = new List<NormalizedValueEntry>
            {
                new NormalizedValueEntry { Name = "operation", Value = NormalizedValue.CreateString(spec.Operation) },
                new NormalizedValueEntry { Name = "executingPlayer", Value = NormalizedValue.CreateStableReference("player", spec.ExecutingPlayerId) },
                new NormalizedValueEntry { Name = "candidateSetId", Value = NormalizedValue.CreateString(spec.CandidateSetId) },
                new NormalizedValueEntry { Name = "candidateResolutionId", Value = NormalizedValue.CreateString(spec.CandidateSetId) },
                new NormalizedValueEntry { Name = "candidateSetVersion", Value = NormalizedValue.CreateInteger(spec.CandidateSetVersion) },
                new NormalizedValueEntry { Name = "candidateIds", Value = CreateCandidateArray(spec.CandidateIds) },
                new NormalizedValueEntry { Name = "minSelections", Value = NormalizedValue.CreateInteger(spec.MinSelections) },
                new NormalizedValueEntry { Name = "maxSelections", Value = NormalizedValue.CreateInteger(spec.MaxSelections) },
                new NormalizedValueEntry { Name = "promptKey", Value = NormalizedValue.CreateString(spec.PromptKey) },
                new NormalizedValueEntry { Name = "amount", Value = NormalizedValue.CreateInteger(spec.Amount) },
                new NormalizedValueEntry { Name = "resourceType", Value = NormalizedValue.CreateString(spec.ResourceTypeId) },
                new NormalizedValueEntry { Name = "markerId", Value = NormalizedValue.CreateString(spec.MarkerId) }
            };
            return NormalizedValue.CreateObject(entries);
        }

        private static NormalizedValue CreateCandidateArray(IReadOnlyList<string> candidateIds)
        {
            var values = new List<NormalizedValue>();
            if (candidateIds != null)
            {
                for (int i = 0; i < candidateIds.Count; i++)
                    values.Add(NormalizedValue.CreateStableReference("candidate", candidateIds[i] ?? string.Empty));
            }
            return NormalizedValue.CreateArray(values);
        }
    }

    public sealed class LuaEffectSpecCompiler
    {
        private readonly LuaEffectTypeCatalog catalog;
        private readonly GameplayPresentationCatalog presentationCatalog;
        private readonly Dictionary<string, YC.Domain.Presentation.AbilityPresentationDefinition> abilityPresentations = new Dictionary<string, YC.Domain.Presentation.AbilityPresentationDefinition>(StringComparer.Ordinal);
        private readonly Dictionary<string, LuaScriptDefinition> abilityCompletionScripts = new Dictionary<string, LuaScriptDefinition>(StringComparer.Ordinal);

        public LuaEffectSpecCompiler(LuaEffectTypeCatalog catalog = null, ExternalContentPack presentationPack = null)
        {
            this.catalog = catalog ?? new LuaEffectTypeCatalog();
            presentationCatalog = presentationPack?.Presentation;
            if (presentationPack != null)
                foreach (var definition in presentationPack.ActiveDefinitions)
                foreach (var handler in definition.AbilityHandlers.Where(h => h.CompletionHandlerId.Length > 0))
                {
                    var ability = definition.AbilitySources.Single(s => s.HandlerRef == handler.HandlerId || s.Actions.Any(a => a.BodyHandlerRef == handler.HandlerId));
                    string source = presentationPack.GetScript(handler.Script);
                    abilityCompletionScripts.Add(ability.AbilityId, new LuaScriptDefinition(definition.ContentType == "city_style" ? "content." + handler.HandlerId : definition.DefinitionId,
                        ability.AbilityId, handler.CompletionHandlerId, handler.Version, source, LuaContentHasher.ComputeSha256(source)));
                }
            if (presentationPack != null)
                foreach (var definition in presentationPack.ActiveDefinitions.Where(d => d.ContentType == "event" && (int?)d.Data["eventChoiceSchemaVersion"] == 1))
                foreach (string handlerId in (definition.Data["choices"] as Newtonsoft.Json.Linq.JArray ?? new Newtonsoft.Json.Linq.JArray())
                    .Select(choice => (string)choice["completionHandlerId"]).Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal))
                {
                    var target = EventCardLuaCatalog.CreateCompletionDefinition(presentationPack, definition, handlerId);
                    abilityCompletionScripts.Add(target.AbilityId, target);
                }
            if (presentationPack?.DiyComposition != null)
                foreach (var item in (presentationPack.Manifest["diyRuleBindings"] as Newtonsoft.Json.Linq.JArray ?? new Newtonsoft.Json.Linq.JArray()).OfType<Newtonsoft.Json.Linq.JObject>())
                {
                    if (item["completion"] == null) continue;
                    var target = DiyRuleBindingCatalog.CreateCompletionDefinition(presentationPack, item);
                    if (abilityCompletionScripts.ContainsKey(target.AbilityId)) throw new InvalidOperationException("diy_rule_binding_completion_conflict:" + target.AbilityId);
                    abilityCompletionScripts.Add(target.AbilityId, target);
                }
            if (presentationPack != null)
                foreach (var definition in presentationPack.ActiveDefinitions)
                foreach (var ability in definition.Abilities)
                {
                    if (ability.Presentation != null) abilityPresentations.Add(ability.AbilityId, ability.Presentation);
                    if (!string.IsNullOrEmpty(ability.CompletionHandlerId))
                    {
                        string source = presentationPack.GetScript(ability.Script);
                        string contentId = definition.ContentType == "character" ? "content." + ability.SubscriptionId : definition.DefinitionId;
                        if (abilityCompletionScripts.TryGetValue(ability.AbilityId, out var unified))
                        {
                            if (unified.HandlerId != ability.CompletionHandlerId || unified.ContentHash != LuaContentHasher.ComputeSha256(source) || unified.DefinitionVersion != ability.Version)
                                throw new InvalidOperationException("ability_continuation_definition_conflict");
                        }
                        else abilityCompletionScripts.Add(ability.AbilityId, new LuaScriptDefinition(contentId, ability.AbilityId,
                            ability.CompletionHandlerId, ability.Version, source, LuaContentHasher.ComputeSha256(source)));
                    }
                }
            if (presentationPack != null)
                foreach (var definition in presentationPack.ActiveDefinitions.Where(d => d.ContentType == "facility"))
                {
                    string handler = (string)definition.Data["completionHandlerId"] ?? "";
                    if (handler.Length == 0) continue;
                    string effectId = (string)definition.Data["effectId"];
                    string id = "facility.entry." + effectId, source = presentationPack.GetFacilityScript(effectId);
                    var script = new LuaScriptDefinition("content.facility." + effectId, id, handler,
                        FacilityLuaCatalog.DefinitionVersion, source, LuaContentHasher.ComputeSha256(source));
                    if (abilityCompletionScripts.TryGetValue(id, out var prior))
                    {
                        if (prior.HandlerId != handler || prior.ContentHash != script.ContentHash)
                            throw new InvalidOperationException("facility_continuation_definition_conflict");
                    }
                    else abilityCompletionScripts.Add(id, script);
                }
        }

        public LuaEffectTypeCatalog Catalog { get { return catalog; } }

        // 仅宿主冻结的准备步骤可登记完成目标；Lua 不能修改该索引。
        internal void RegisterPreparationCompletion(string abilityId, LuaScriptDefinition target)
        {
            if (string.IsNullOrEmpty(abilityId) || target == null || target.AbilityId != abilityId ||
                abilityCompletionScripts.ContainsKey(abilityId))
                throw new InvalidOperationException("preparation_completion_conflict:" + abilityId);
            abilityCompletionScripts.Add(abilityId, target);
        }

        public bool TryCompile(
            LuaInvocationResult invocation,
            LuaEffectCompilationContext context,
            out List<EffectSpec> specs,
            out LuaEffectCompilationFault fault)
        {
            specs = new List<EffectSpec>();
            fault = null;
            if (invocation == null || !invocation.IsSuccess)
            {
                fault = new LuaEffectCompilationFault(
                    invocation == null ? LuaFailureCode.InvalidDefinition : invocation.FailureCode,
                    invocation == null ? "Lua invocation 为空。" : invocation.Diagnostic);
                return false;
            }

            if (context == null)
            {
                fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidDefinition, "EffectSpec 编译上下文为空。");
                return false;
            }

            IReadOnlyList<LuaEffectSpec> source = invocation.Effects ?? Array.Empty<LuaEffectSpec>();
            var compiled = new List<EffectSpec>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                LuaEffectSpec sourceSpec = source[i];
                LuaEffectTypeRegistration registration;
                string retiredContract = ContentPrimitiveEffectExecutor.RetiredMarkerContractReason(sourceSpec?.EffectTypeId, sourceSpec?.RawArguments);
                if(sourceSpec?.EffectTypeId==CityStyleSpecialActionEffectTypeIds.RoundCleanup||sourceSpec?.EffectTypeId==YC.Domain.Items.PlayerMarkerOperation.TypeId&&YC.Domain.Items.PlayerMarkerOperation.IsLegacy(sourceSpec.RawArguments))retiredContract=YC.Domain.Items.PlayerMarkerOperation.CleanupHostOnlyReason;
                if (retiredContract.Length == 0 && sourceSpec?.EffectTypeId == CharacterCoverEffectExecutor.EffectTypeId &&
                    ItemTransferEffectExecutor.Value(sourceSpec.RawArguments, "apiVersion") == null) retiredContract = CharacterCoverEffectExecutor.PublicNormalCoverReason;
                if (retiredContract.Length > 0)
                {
                    fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, retiredContract, i);
                    return false;
                }
                if (sourceSpec?.EffectTypeId == ContentPrimitiveEffectExecutor.PayMarkers)
                {
                    fault = new LuaEffectCompilationFault(LuaFailureCode.UnknownEffectType,
                        ContentPrimitiveEffectExecutor.RetiredMarkerPaymentReason + "：标记付款接口已退役，请由Lua通过Effect.MoveItem表达转移。", i);
                    return false;
                }
                if (sourceSpec == null || !catalog.TryGet(sourceSpec.EffectTypeId, out registration))
                {
                    fault = new LuaEffectCompilationFault(
                        LuaFailureCode.UnknownEffectType,
                        "Lua EffectSpec 类型未登记。",
                        i);
                    return false;
                }

                string validation = registration.Validator == null ? string.Empty : registration.Validator(sourceSpec);
                if (!string.IsNullOrEmpty(validation))
                {
                    fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, validation, i);
                    return false;
                }

                NormalizedValue arguments;
                try
                {
                    arguments = registration.ArgumentBuilder(sourceSpec);
                }
                catch (Exception exception)
                {
                    fault = new LuaEffectCompilationFault(
                        LuaFailureCode.InvalidEffectSpec,
                        Sanitize(exception.Message),
                        i);
                    return false;
                }

                string reason = string.Empty;
                if (arguments == null || !arguments.TryValidate(out reason))
                {
                    fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, reason, i);
                    return false;
                }

                var spec = EffectSpec.Create(
                    sourceSpec.EffectTypeId,
                    arguments,
                    context.PlayerId);
                if (spec.EffectTypeId == ExpansionSetupFlow.ProtectFromDiscardTypeId) spec.Visibility = GameStateVisibilityPolicy.Owner;
                // 脚本版本属于内容/handler 收据；节点执行版本由正式 Registry 的
                // EffectRegistration 决定，避免同一通用 Effect 因内容版本不同而失配。
                spec.AllocationOptions = AllocationEffects.CloneOptions(sourceSpec.AllocationOptions);
                spec.Presentation = YC.Domain.Presentation.GameplayPresentationNormalizer.Clone(sourceSpec.Presentation);
                spec.Settlement = GameStateCloneService.DeepClone(sourceSpec.Settlement);
                spec.ContinuationContext = sourceSpec.ContinuationContext?.Clone();
                spec.RequiredOutcome = GameStateCloneService.DeepClone(sourceSpec.RequiredOutcome);
                if (presentationCatalog != null)
                {
                    abilityPresentations.TryGetValue(context.AbilityId ?? string.Empty, out var abilityPresentation);
                    spec.Presentation = presentationCatalog.ResolveEffect(BuildPresentationType(spec), spec.Presentation, abilityPresentation);
                }
                spec.DefinitionVersion = string.Empty;
                spec.SourceId = string.IsNullOrEmpty(context.SourceId) ? invocation.ContentId : context.SourceId;
                spec.StableKey = BuildStableKey(context.StableKeyPrefix, i);
                spec.CompletionHandlerId = context.CompletionHandlerId ?? string.Empty;
                var continuationTarget = context.ContinuationTarget;
                if (continuationTarget != null &&
                    (!abilityCompletionScripts.TryGetValue(context.AbilityId ?? string.Empty, out var targetDeclaration) ||
                     targetDeclaration.HandlerId != continuationTarget.HandlerId || targetDeclaration.ContentId != continuationTarget.ContentId ||
                     targetDeclaration.DefinitionVersion != continuationTarget.DefinitionVersion || targetDeclaration.ContentHash != continuationTarget.ContentHash ||
                     context.CompletionHandlerId != continuationTarget.HandlerId))
                {
                    fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, "完成处理器与正式登记不一致。", i);
                    return false;
                }
                if (!string.IsNullOrEmpty(sourceSpec.CompletionHandlerId))
                {
                    if (!abilityCompletionScripts.TryGetValue(context.AbilityId ?? string.Empty, out var declared) ||
                        sourceSpec.CompletionHandlerId != declared.HandlerId ||
                        (continuationTarget == null && (invocation.ContentId != declared.ContentId || invocation.DefinitionVersion != declared.DefinitionVersion ||
                        invocation.ContentHash != declared.ContentHash)) ||
                        (context.CompletionHandlerId != declared.HandlerId && invocation.HandlerId != declared.HandlerId))
                    {
                        fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, "显式完成绑定必须匹配本能力声明及当前同内容续接。", i);
                        return false;
                    }
                    spec.CompletionHandlerId = sourceSpec.CompletionHandlerId;
                }
                spec.ContinuationContentId = continuationTarget?.ContentId ?? invocation.ContentId ?? string.Empty;
                spec.ContinuationContentInstanceId = context.ContentInstanceId ?? string.Empty;
                spec.ContinuationAbilityId = string.IsNullOrEmpty(context.AbilityId)
                    ? invocation.HandlerId
                    : context.AbilityId;
                spec.ContinuationDefinitionVersion = continuationTarget?.DefinitionVersion ?? invocation.DefinitionVersion ?? string.Empty;
                spec.ContinuationContentHash = continuationTarget?.ContentHash ?? invocation.ContentHash ?? string.Empty;
                if (!BindContextContinuation(spec, out string contextError))
                { fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, contextError, i); return false; }

                AssignPaymentExecutor(spec);
                ApplyExecutionOptions(spec);
                try
                {
                    if (sourceSpec.ExecutionBindingRequest != null)
                    {
                        if (context.State == null || context.Registry == null || context.AuthorizedSource == null || context.AuthorizedVersion == null)
                            throw new InvalidOperationException("effect_execution_binding_context_missing");
                        var binding = EffectExecutionBinding.FromCommittedChoice(context.State, context.Registry, sourceSpec.ExecutionBindingRequest,
                            context.AuthorizedSource, context.AuthorizedVersion);
                        EffectExecutionBinding.ApplyToSpec(context.State, context.Registry, spec, binding);
                    }
                }
                catch (Exception error) when (error is InvalidOperationException || error is ArgumentException)
                { fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, Sanitize(error.Message), i); return false; }
                if (!YC.Domain.Items.ItemMoveInputNormalization.TryNormalize(spec, out string normalizationReason))
                { fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, normalizationReason, i); return false; }
                if (!TryCompileGroups(sourceSpec, spec, spec.PlayerId, 0, out fault)) return false;
                try { ValidateAllocationDeclaration(spec); } catch (ArgumentException error) { fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, error.Message, i); return false; }
                compiled.Add(spec);
            }

            specs = compiled;
            return true;
        }

        // 嵌套结构递归编译；continuation 仅属于显式绑定的顶层节点，不能复制到每个支付子节点。
        private void ValidateAllocationDeclaration(EffectSpec spec)
        {
            AllocationEffects.ValidateSpec(spec);
            if (spec.AllocationOptions != null && presentationCatalog != null)
                foreach (var option in spec.AllocationOptions) presentationCatalog.ValidateReferences(option.Text);
        }

        private bool TryCompileGroups(LuaEffectSpec source, EffectSpec target, int playerId, int depth,
            out LuaEffectCompilationFault fault)
        {
            fault = null;
            if (depth > 16)
            {
                fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, "Effect 嵌套层数超过 16。");
                return false;
            }
            if (source.NestedEffectGroups == null) return true;
            for (int group = 0; group < source.NestedEffectGroups.Length; group++)
            {
                var children = new List<EffectSpec>();
                var sources = source.NestedEffectGroups[group];
                for (int i = 0; sources != null && i < sources.Count; i++)
                {
                    var child = sources[i];
                    LuaEffectTypeRegistration registration;
                    string retiredContract = ContentPrimitiveEffectExecutor.RetiredMarkerContractReason(child?.EffectTypeId, child?.RawArguments);
                    if(child?.EffectTypeId==CityStyleSpecialActionEffectTypeIds.RoundCleanup||child?.EffectTypeId==YC.Domain.Items.PlayerMarkerOperation.TypeId&&YC.Domain.Items.PlayerMarkerOperation.IsLegacy(child.RawArguments))retiredContract=YC.Domain.Items.PlayerMarkerOperation.CleanupHostOnlyReason;
                    if (retiredContract.Length == 0 && child?.EffectTypeId == CharacterCoverEffectExecutor.EffectTypeId &&
                        ItemTransferEffectExecutor.Value(child.RawArguments, "apiVersion") == null) retiredContract = CharacterCoverEffectExecutor.PublicNormalCoverReason;
                    if (retiredContract.Length > 0)
                    {
                        fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, retiredContract);
                        return false;
                    }
                    if (child?.EffectTypeId == ContentPrimitiveEffectExecutor.PayMarkers)
                    {
                        fault = new LuaEffectCompilationFault(LuaFailureCode.UnknownEffectType,
                            ContentPrimitiveEffectExecutor.RetiredMarkerPaymentReason + "：嵌套标记付款接口已退役，请由Lua通过Effect.MoveItem表达转移。");
                        return false;
                    }
                    if (child == null || !catalog.TryGet(child.EffectTypeId, out registration))
                    {
                        fault = new LuaEffectCompilationFault(LuaFailureCode.UnknownEffectType, "嵌套 Effect 类型未登记。");
                        return false;
                    }
                    try
                    {
                        string error = registration.Validator == null ? string.Empty : registration.Validator(child);
                        if (!string.IsNullOrEmpty(error)) throw new ArgumentException(error);
                        var args = registration.ArgumentBuilder(child);
                        if (args == null || !args.TryValidate(out error)) throw new ArgumentException(error);
                        var compiled = EffectSpec.Create(child.EffectTypeId, args, playerId);
                        if (compiled.EffectTypeId == ExpansionSetupFlow.ProtectFromDiscardTypeId) compiled.Visibility = GameStateVisibilityPolicy.Owner;
                        compiled.AllocationOptions = AllocationEffects.CloneOptions(child.AllocationOptions);
                        compiled.Presentation = YC.Domain.Presentation.GameplayPresentationNormalizer.Clone(child.Presentation);
                        compiled.Settlement = GameStateCloneService.DeepClone(child.Settlement);
                        if (child.ExecutionBindingRequest != null) throw new ArgumentException("effect_execution_binding_nested_override_forbidden");
                        compiled.ContinuationContext = child.ContinuationContext?.Clone();
                        compiled.RequiredOutcome = GameStateCloneService.DeepClone(child.RequiredOutcome);
                        compiled.ExecutionBinding = GameStateCloneService.DeepClone(target.ExecutionBinding);
                        compiled.CompletionHandlerId = child.CompletionHandlerId ?? string.Empty;
                        compiled.ContinuationContentId = target.ContinuationContentId;
                        compiled.ContinuationContentInstanceId = target.ContinuationContentInstanceId;
                        compiled.ContinuationAbilityId = target.ContinuationAbilityId;
                        compiled.ContinuationDefinitionVersion = target.ContinuationDefinitionVersion;
                        compiled.ContinuationContentHash = target.ContinuationContentHash;
                        if (!BindContextContinuation(compiled, out string continuationError, true)) throw new ArgumentException(continuationError);
                        if (presentationCatalog != null) compiled.Presentation = presentationCatalog.ResolveEffect(BuildPresentationType(compiled), compiled.Presentation);
                        compiled.DefinitionVersion = string.Empty;
                        compiled.SourceId = target.SourceId;
                        compiled.StableKey = BuildStableKey(target.StableKey + ":group:" + group, i);
                        AssignPaymentExecutor(compiled);
                        ApplyExecutionOptions(compiled);
                        if (compiled.ExecutionBinding != null)
                        {
                            EffectExecutionBinding.ValidateOperationArguments(compiled.NormalizedArguments, compiled.ExecutionBinding.PlayerId);
                            compiled.PlayerId = compiled.ExecutionBinding.PlayerId; compiled.DecisionPlayerId = compiled.ExecutionBinding.PlayerId;
                        }
                        if (!YC.Domain.Items.ItemMoveInputNormalization.TryNormalize(compiled, out string normalizationReason)) throw new ArgumentException(normalizationReason);
                        if (!TryCompileGroups(child, compiled, playerId, depth + 1, out fault)) return false;
                        ValidateAllocationDeclaration(compiled);
                        children.Add(compiled);
                    }
                    catch (Exception exception)
                    {
                        fault = new LuaEffectCompilationFault(LuaFailureCode.InvalidEffectSpec, Sanitize(exception.Message));
                        return false;
                    }
                }
                if (target.EffectTypeId == FacilityEntryEffectTypeIds.Build && ItemTransferEffectExecutor.Value(target.NormalizedArguments, "alternativePayment") != null)
                    target.BuildPaymentEffects = children.Select(child => child.ToPersistentDefinition()).ToList();
                else target.NestedEffectGroups.Add(children);
            }
            return true;
        }

        private bool BindContextContinuation(EffectSpec spec, out string reason, bool explicitNested = false)
        {
            reason = "effect_continuation_binding_invalid";
            if (!EffectContinuationContext.IsValid(spec.ContinuationContext)) return false;
            if (spec.ContinuationContext == null && string.IsNullOrEmpty(spec.CompletionHandlerId)) { reason = ""; return true; }
            // 旧隐式顶层绑定仍由原路径验证；独立context/显式嵌套只能绑定本能力声明。
            if (spec.ContinuationContext == null && !explicitNested) { reason = ""; return true; }
            if (!abilityCompletionScripts.TryGetValue(spec.ContinuationAbilityId ?? "", out var declared) ||
                declared.ContentId != spec.ContinuationContentId || declared.DefinitionVersion != spec.ContinuationDefinitionVersion ||
                declared.ContentHash != spec.ContinuationContentHash ||
                !string.IsNullOrEmpty(spec.CompletionHandlerId) && spec.CompletionHandlerId != declared.HandlerId) return false;
            spec.CompletionHandlerId = declared.HandlerId;
            reason = ""; return true;
        }

        private static void AssignPaymentExecutor(EffectSpec spec)
        {
            // 受信任内容显式指定 payer；支付执行器仍拒绝目标与执行人不一致的节点。
            if (spec.EffectTypeId != ResourceEffectTypeIds.Pay) return;
            spec.DefinitionVersion = ResourceEffectExecutor.PaymentDefinitionVersion;
            var payer = spec.NormalizedArguments.Properties.Find(entry => entry.Name == "executingPlayer")?.Value;
            if (payer == null)
            {
                var compositePayer = ItemTransferEffectExecutor.Value(spec.NormalizedArguments, "player");
                if (compositePayer?.Kind == NormalizedValueKind.String && int.TryParse(compositePayer.StringValue, out int compositePlayerId) && compositePlayerId > 0)
                    spec.PlayerId = compositePlayerId;
            }
            if (payer?.Kind == NormalizedValueKind.StableReference && payer.ReferenceType == "player")
            {
                string id = payer.ReferenceId;
                if (id.StartsWith("p", StringComparison.Ordinal)) id = id.Substring(1);
                if (int.TryParse(id, out int playerId) && playerId > 0) spec.PlayerId = playerId;
            }
        }

        // API-12：统一选择根复用原建设候选表现；未受影响的直接Build不套用选牌脚本。
        private static string BuildPresentationType(EffectSpec spec) => spec.EffectTypeId == FacilityEntryEffectTypeIds.Build &&
            !FacilityBuildContract.IsSelection(spec.EffectTypeId, spec.NormalizedArguments) ? "" : spec.EffectTypeId;

        private static void ApplyExecutionOptions(EffectSpec spec)
        {
            var args = spec.NormalizedArguments;
            if (args == null || args.Properties == null) return;
            foreach (var entry in args.Properties)
            {
                if (entry == null || entry.Value == null) continue;
                if (entry.Name == "allowDecline" && entry.Value.Kind == NormalizedValueKind.Boolean)
                    spec.AllowDecline = !FacilityBuildContract.IsSelection(spec.EffectTypeId, args) &&
                        spec.EffectTypeId != FacilitySelectionEffectExecutor.PanelTypeId &&
                        spec.EffectTypeId != TransferCountChoiceFlow.TypeId && entry.Value.BooleanValue;
                if (entry.Name == "decisionPlayer")
                {
                    int id;
                    string value = entry.Value.Kind == NormalizedValueKind.StableReference
                        ? entry.Value.ReferenceId : entry.Value.StringValue;
                    if (int.TryParse(value, out id)) spec.DecisionPlayerId = id;
                }
                if (entry.Name == "declinePromptKey" && entry.Value.Kind == NormalizedValueKind.String)
                    spec.DeclinePromptKey = entry.Value.StringValue;
            }
        }

        private static string BuildStableKey(string prefix, int index)
        {
            string normalized = prefix ?? string.Empty;
            return normalized + (normalized.Length == 0 ? string.Empty : ":") + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string Sanitize(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return "EffectSpec 编译失败。";
            string oneLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return oneLine.Length <= 512 ? oneLine : oneLine.Substring(0, 512);
        }
    }
}
