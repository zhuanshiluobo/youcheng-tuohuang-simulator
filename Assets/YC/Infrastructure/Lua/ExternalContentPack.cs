using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using MoonSharp.Interpreter;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Facilities;
using YC.Domain.SpecialActions;
using YC.Domain.Items;
using YC.Domain.Effects;

namespace YC.Infrastructure.Lua
{
    [Serializable] public sealed class ExternalAbilityHandler
    {
        public string HandlerId = "", Script = "", Version = "", CompletionHandlerId = "";
    }
    [Serializable] public sealed class ExternalValuationPreviewBranchDefinition
    {
        public string Id = "";
        public string Mode = ValuationPreviewModes.Sequence;
        public double Weight = 1.0;
        public int Rolls = 1;
        public bool Optional;
        public ValuationPreviewSummary Summary;
        public List<ExternalValuationPreviewBranchDefinition> Branches = new List<ExternalValuationPreviewBranchDefinition>();

        public ValuationPreviewNode ToNode(int protocolVersion = ValuationPreviewNode.CurrentProtocolVersion)
        {
            var node = new ValuationPreviewNode
            {
                ProtocolVersion = protocolVersion,
                Id = Id ?? string.Empty,
                Mode = string.IsNullOrWhiteSpace(Mode) ? ValuationPreviewModes.Sequence : Mode.Trim().ToLowerInvariant(),
                Weight = Weight,
                Rolls = Rolls,
                Optional = Optional,
                Summary = Summary?.Clone(),
                Branches = new List<ValuationPreviewNode>()
            };
            if (Branches != null)
            {
                for (int i = 0; i < Branches.Count; i++)
                {
                    node.Branches.Add(Branches[i]?.ToNode(protocolVersion));
                }
            }
            return node;
        }
    }
    [Serializable] public sealed class ExternalValuationPreviewDefinition
    {
        public int ProtocolVersion = ValuationPreviewNode.CurrentProtocolVersion;
        public string TargetId = "";
        public string Script = "";
        public string EntryPoint = "PreviewValuation";
        public string Mode = ValuationPreviewModes.Sequence;
        public double Weight = 1.0;
        public int Rolls = 1;
        public bool Optional;
        public ValuationPreviewSummary Summary;
        public List<ExternalValuationPreviewBranchDefinition> Branches = new List<ExternalValuationPreviewBranchDefinition>();

        public bool HasLuaBinding => !string.IsNullOrWhiteSpace(Script);

        public ValuationPreviewNode ToStaticNode()
        {
            var node = new ValuationPreviewNode
            {
                ProtocolVersion = ProtocolVersion,
                Id = TargetId ?? string.Empty,
                Mode = string.IsNullOrWhiteSpace(Mode) ? ValuationPreviewModes.Sequence : Mode.Trim().ToLowerInvariant(),
                Weight = Weight,
                Rolls = Rolls,
                Optional = Optional,
                Summary = Summary?.Clone(),
                Branches = new List<ValuationPreviewNode>()
            };
            if (Branches != null)
            {
                for (int i = 0; i < Branches.Count; i++)
                {
                    node.Branches.Add(Branches[i]?.ToNode(ProtocolVersion));
                }
            }
            return node;
        }
    }
    [Serializable] public sealed class ExternalSettlementHandlerDefinition
    {
        public string HandlerId = string.Empty, Script = string.Empty, EntryPoint = string.Empty, Version = string.Empty;
    }
    [Serializable] public sealed class ExternalSettlementDefinition
    {
        public string EntryKind = string.Empty, LocalId = string.Empty, OfferHandlerId = string.Empty, AvailabilityHandlerId = string.Empty, WholeEffectPolicy = string.Empty;
        public YC.Domain.Presentation.SettlementPresentationDefinition Presentation;
    }
    public sealed class ExternalAbilityDefinition
    {
        public ExternalSettlementDefinition Settlement;
        public YC.Domain.Presentation.AbilityPresentationDefinition Presentation;
        public string AbilityId = "";
        public string Mode = "";
        public string SkillType = "";
        public bool? HasSpecialZone;
        public string SpecialZoneId = "";
        public string SubscriptionId = "";
        public string Script = "";
        public string Version = "";
        public string CompletionHandlerId = "";
        public string CleanupScript = "";
        public string SettlementActionId = "", TitleKey = "", DescriptionKey = "";
        public string[] ObservedEvents = Array.Empty<string>();
        public Dictionary<string, EventResponseAttachmentKind> EventResponseAttachments = new Dictionary<string, EventResponseAttachmentKind>(StringComparer.Ordinal);
        public string ObserverSubjectPolicy = "";
        public string CandidateKindFilter = "";
    }

    public sealed class ExternalReplacementReference
    {
        public string ExpansionId = "";
        public string ContentType = "";
        public string DefinitionId = "";
    }

    /// <summary>内容包内的卡牌裁切矩形；以 Unity 纹理左下角为原点，单位为源像素。</summary>
    public sealed class ExternalArtworkSlice
    {
        public string Id = "";
        public string Artwork = "";
        public int SourceWidth;
        public int SourceHeight;
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

    public sealed class ExternalContentDefinition
    {
        public YC.Domain.Presentation.ContentPresentationDefinition Presentation;
        public bool Enabled = true;
        public string ExpansionId = "";
        public ExternalReplacementReference Replaces;
        public string DefinitionId = "";
        public string ContentType = "";
        public string Version = "";
        public string DisplayName = "";
        public string Artwork = "";
        public string ArtworkSpriteId = "";
        [JsonIgnore] public ExternalArtworkSlice ArtworkSlice;
        public string[] Tags = Array.Empty<string>();
        public List<string> ApplicableModes = new List<string>(), RequiredCapabilities = new List<string>(), RequiredMechanisms = new List<string>();
        public JArray PlayerMarkerZones = new JArray();
        public string ItemTypeId = string.Empty;
        [JsonIgnore] internal string SetupItemType => !string.IsNullOrEmpty(ItemTypeId) ? ItemTypeId :
            ContentType == "character" ? "core.basic_character_card" : ContentType == "facility" ? "core.facility_card" :
            ContentType == "event" ? "core.event_card" : "core.board_card";
        public CubeAppearanceDeclaration CubeAppearance;
        public List<UsageTrackDeclaration> UsageTracks = new List<UsageTrackDeclaration>();
        public List<CardZoneDefinition> CardZones = new List<CardZoneDefinition>();
        public List<ExternalAbilityDefinition> Abilities = new List<ExternalAbilityDefinition>();
        public List<AbilitySourceDeclaration> AbilitySources = new List<AbilitySourceDeclaration>();
        public List<ExternalAbilityHandler> AbilityHandlers = new List<ExternalAbilityHandler>();
        public List<ExternalValuationPreviewDefinition> ValuationPreviews = new List<ExternalValuationPreviewDefinition>();
        public string DataTemplate = "";
        [JsonIgnore] public string RuntimeId = "";
        [JsonIgnore] internal CanonicalJsonBox InternalCanonicalCache;
        public JObject Data = new JObject();
    }

    internal sealed class CanonicalJsonBox
    {
        public string Value;
    }

    /// <summary>只读取外部内容与脚本；不依赖 Unity，不执行对局规则，不持有 GameState。</summary>
    public sealed partial class ExternalContentPack
    {
        private static ExternalContentPack current;
        private IReadOnlyDictionary<string, byte[]> snapshotInput;
        private IReadOnlyDictionary<string, byte[]> snapshotInputHashes;
        private readonly Dictionary<string, byte[]> fileSha256Cache = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private int manifestDefinitionCount;
        private readonly List<ExternalContentDefinition> definitions = new List<ExternalContentDefinition>();
        private readonly List<ExternalContentDefinition> activeDefinitions = new List<ExternalContentDefinition>();
        internal IReadOnlyList<ExternalContentDefinition> InternalDefinitions => definitions;
        internal IReadOnlyList<ExternalContentDefinition> InternalActiveDefinitions => activeDefinitions;
        private readonly Dictionary<string, string> runtimeIds = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        // 虚拟路径仅供组合快照内部寻址；身份始终还原为所属包与包内原始路径。
        private readonly Dictionary<string, (string PackId, string Relative)> mountedScriptOrigins = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> definitionOrigins = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly List<YC.Domain.Rules.SetupRecipeEntry> diyAppendEntries = new List<YC.Domain.Rules.SetupRecipeEntry>();
        internal DiyResolvedContent DiyComposition { get; private set; }
        internal IReadOnlyList<YC.Domain.Rules.SetupRecipeEntry> DiyAppendEntries => diyAppendEntries.Select(YC.Domain.State.GameStateCloneService.DeepClone).ToList().AsReadOnly();
        private readonly HashSet<string> presentationFiles = new HashSet<string>(StringComparer.Ordinal);
        public GameplayPresentationCatalog Presentation { get; private set; } = new GameplayPresentationCatalog();
        public string PresentationContentHash { get; private set; } = string.Empty;
        private readonly List<ExternalSettlementHandlerDefinition> settlementHandlers = new List<ExternalSettlementHandlerDefinition>();
        public IReadOnlyList<ExternalSettlementHandlerDefinition> SettlementHandlers => settlementHandlers.Select(YC.Domain.State.GameStateCloneService.DeepClone).ToList().AsReadOnly();
        private readonly Dictionary<string, string> sharedArtwork = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, ExternalArtworkSlice> artworkSlices = new Dictionary<string, ExternalArtworkSlice>(StringComparer.Ordinal);
        public IReadOnlyList<ExternalArtworkSlice> ArtworkSlices => artworkSlices.Values.Select(CloneSlice).ToList().AsReadOnly();
        public string RootPath { get; private set; }
        private string contentHash;
        private Func<string> deferredContentHash;
        public string ContentHash
        {
            get
            {
                if (deferredContentHash != null)
                {
                    contentHash = deferredContentHash();
                    deferredContentHash = null;
                }
                return contentHash;
            }
            private set
            {
                deferredContentHash = null;
                contentHash = value;
            }
        }
        public string ContentPackHash => ContentHash;
        public int SchemaVersion { get; private set; }
        private JObject manifestSnapshot;
        public JObject Manifest { get => (JObject)manifestSnapshot.DeepClone(); private set => manifestSnapshot = (JObject)value.DeepClone(); }
        public IReadOnlyDictionary<string, string> Scripts => new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(scripts);
        public IReadOnlyList<YC.Domain.Rules.GameSetupRecipe> SetupRecipes => setupRecipes.Select(YC.Domain.State.GameStateCloneService.DeepClone).ToList().AsReadOnly();
        private readonly List<YC.Domain.Rules.GameSetupRecipe> setupRecipes = new List<YC.Domain.Rules.GameSetupRecipe>();
        internal bool UseDefinitionIds;
        public string PackId { get; private set; }
        public static ExternalContentPack Current => current ?? (current = Load(Path.Combine(Environment.CurrentDirectory, "Assets/StreamingAssets/Content/core")));
        public static void Configure(string root) { current = Load(root); }
        public static void ConfigureRegistered(string root, string registryRoot, Action<ExternalContentPack> validate = null)
        {
            var candidate = LoadRegistered(root, registryRoot);
            validate?.Invoke(candidate); current = candidate;
        }
        public IReadOnlyList<ExternalContentDefinition> Definitions => definitions.Select(Clone).ToList().AsReadOnly();
        public IReadOnlyList<ExternalContentDefinition> ActiveDefinitions => activeDefinitions.Select(Clone).ToList().AsReadOnly();
        // 定点查询仍返回完整独立定义；不为了一个来源复制整份目录，也不向调用方暴露私有定义。
        public ExternalContentDefinition FindDefinition(string definitionId,string contentType=null,bool enabledOnly=false)
        {
            var selected=definitions.Find(d=>d.DefinitionId==definitionId && (contentType==null || d.ContentType==contentType) && (!enabledOnly || d.Enabled));
            return selected==null?null:Clone(selected);
        }

        // 图片查找只消费不可变路径及独立切片，面选择和启用条件沿原目录的首匹配语义。
        public bool TryGetDeclaredArtwork(string definitionId,string faceId,out string artwork,out ExternalArtworkSlice slice)
        {
            artwork=null;slice=null;
            if(string.IsNullOrEmpty(definitionId))return false;
            var definition=definitions.Find(d=>d.Enabled && d.DefinitionId==definitionId)
                ?? activeDefinitions.Find(d=>d.Enabled && d.RuntimeId==definitionId)
                ?? definitions.Find(d=>d.Enabled && d.RuntimeId==definitionId);
            if(definition==null)return false;
            if(string.IsNullOrEmpty(faceId))
            {
                artwork=definition.Artwork;slice=CloneSlice(definition.ArtworkSlice);return !string.IsNullOrEmpty(artwork);
            }
            var face=definition.Data["faces"]?.FirstOrDefault(f=>(string)f["faceId"]==faceId);
            artwork=(string)face?["artwork"];
            return !string.IsNullOrEmpty(artwork);
        }

        private static ExternalAbilityHandler CloneHandler(ExternalAbilityHandler value) => value == null ? null :
            new ExternalAbilityHandler { HandlerId = value.HandlerId, Script = value.Script, Version = value.Version, CompletionHandlerId = value.CompletionHandlerId };

        private static ExternalValuationPreviewBranchDefinition ClonePreviewBranch(ExternalValuationPreviewBranchDefinition value) => value == null ? null :
            new ExternalValuationPreviewBranchDefinition
            {
                Id = value.Id, Mode = value.Mode, Weight = value.Weight, Rolls = value.Rolls, Optional = value.Optional,
                Summary = value.Summary?.Clone(), Branches = value.Branches?.Select(ClonePreviewBranch).ToList()
            };

        private static ExternalValuationPreviewDefinition CloneValuationPreview(ExternalValuationPreviewDefinition value) => value == null ? null :
            new ExternalValuationPreviewDefinition
            {
                ProtocolVersion = value.ProtocolVersion, TargetId = value.TargetId, Script = value.Script, EntryPoint = value.EntryPoint,
                Mode = value.Mode, Weight = value.Weight, Rolls = value.Rolls, Optional = value.Optional,
                Summary = value.Summary?.Clone(), Branches = value.Branches?.Select(ClonePreviewBranch).ToList()
            };

        private static ExternalSettlementDefinition CloneSettlement(ExternalSettlementDefinition value) => value == null ? null :
            new ExternalSettlementDefinition
            {
                EntryKind = value.EntryKind, LocalId = value.LocalId, OfferHandlerId = value.OfferHandlerId,
                AvailabilityHandlerId = value.AvailabilityHandlerId, WholeEffectPolicy = value.WholeEffectPolicy,
                Presentation = value.Presentation == null ? null : YC.Domain.Presentation.GameplayPresentationNormalizer.Clone(value.Presentation)
            };

        private static ExternalAbilityDefinition CloneAbility(ExternalAbilityDefinition value) => value == null ? null :
            new ExternalAbilityDefinition
            {
                Settlement = CloneSettlement(value.Settlement),
                Presentation = value.Presentation == null ? null : YC.Domain.Presentation.GameplayPresentationNormalizer.Clone(value.Presentation),
                AbilityId = value.AbilityId, Mode = value.Mode, SkillType = value.SkillType, HasSpecialZone = value.HasSpecialZone,
                SpecialZoneId = value.SpecialZoneId, SubscriptionId = value.SubscriptionId, Script = value.Script, Version = value.Version,
                CompletionHandlerId = value.CompletionHandlerId, CleanupScript = value.CleanupScript, SettlementActionId = value.SettlementActionId,
                TitleKey = value.TitleKey, DescriptionKey = value.DescriptionKey,
                ObservedEvents = (string[])value.ObservedEvents?.Clone(),
                EventResponseAttachments = value.EventResponseAttachments == null ? null : new Dictionary<string, EventResponseAttachmentKind>(value.EventResponseAttachments, StringComparer.Ordinal),
                ObserverSubjectPolicy = value.ObserverSubjectPolicy, CandidateKindFilter = value.CandidateKindFilter
            };

        private static ExternalReplacementReference CloneReplacement(ExternalReplacementReference value) => value == null ? null :
            new ExternalReplacementReference { ExpansionId = value.ExpansionId, ContentType = value.ContentType, DefinitionId = value.DefinitionId };

        private static ExternalContentDefinition Clone(ExternalContentDefinition value) => CloneInternal(value, shareCanonicalCache: false);

        private static ExternalContentDefinition CloneForInternalSnapshot(ExternalContentDefinition value) => CloneInternal(value, shareCanonicalCache: true);

        private static ExternalContentDefinition CloneInternal(ExternalContentDefinition value, bool shareCanonicalCache)
        {
            if (value == null) return null;
            return new ExternalContentDefinition
            {
                Presentation = value.Presentation == null ? null : YC.Domain.Presentation.GameplayPresentationNormalizer.Clone(value.Presentation),
                Enabled = value.Enabled, ExpansionId = value.ExpansionId, Replaces = CloneReplacement(value.Replaces),
                DefinitionId = value.DefinitionId, ContentType = value.ContentType, Version = value.Version,
                DisplayName = value.DisplayName, Artwork = value.Artwork, ArtworkSpriteId = value.ArtworkSpriteId,
                ArtworkSlice = CloneSlice(value.ArtworkSlice), Tags = (string[])value.Tags?.Clone(),
                ApplicableModes = value.ApplicableModes == null ? null : new List<string>(value.ApplicableModes),
                RequiredCapabilities = value.RequiredCapabilities == null ? null : new List<string>(value.RequiredCapabilities),
                RequiredMechanisms = value.RequiredMechanisms == null ? null : new List<string>(value.RequiredMechanisms),
                PlayerMarkerZones = (JArray)value.PlayerMarkerZones?.DeepClone(), ItemTypeId = value.ItemTypeId,
                CubeAppearance = value.CubeAppearance == null ? null : YC.Domain.State.GameStateCloneService.DeepClone(value.CubeAppearance),
                UsageTracks = value.UsageTracks?.Select(YC.Domain.State.GameStateCloneService.DeepClone).ToList(),
                CardZones = value.CardZones?.Select(YC.Domain.State.GameStateCloneService.DeepClone).ToList(),
                Abilities = value.Abilities?.Select(CloneAbility).ToList(),
                AbilitySources = value.AbilitySources?.Select(YC.Domain.State.GameStateCloneService.DeepClone).ToList(),
                AbilityHandlers = value.AbilityHandlers?.Select(CloneHandler).ToList(),
                ValuationPreviews = value.ValuationPreviews?.Select(CloneValuationPreview).ToList(),
                DataTemplate = value.DataTemplate, RuntimeId = value.RuntimeId,
                InternalCanonicalCache = shareCanonicalCache ? (value.InternalCanonicalCache ?? (value.InternalCanonicalCache = new CanonicalJsonBox())) : null,
                Data = (JObject)value.Data?.DeepClone()
            };
        }

        public static ExternalContentPack Load(string root) => Load(root, Array.Empty<string>());
        public static ExternalContentPack Load(string root, IEnumerable<string> presentationRoots)
            => LoadCombined(root, presentationRoots, "");
        /// <summary>从已加载的不可变内容建立小文件覆盖快照；重新执行全部装载校验，不回读磁盘。</summary>
        public ExternalContentPack CreateWithOverrides(IReadOnlyDictionary<string, string> overrides)
        {
            if (overrides == null) throw new ArgumentNullException(nameof(overrides));
            var input = new Dictionary<string, byte[]>(files, StringComparer.Ordinal);
            foreach (var pair in overrides)
            {
                ResolvePath(pair.Key);
                if (pair.Value == null) throw new InvalidDataException("内容覆盖不能为空：" + pair.Key);
                var bytes = Encoding.UTF8.GetBytes(pair.Value);
                if (bytes.Length > 16 * 1024 * 1024) throw new InvalidDataException("内容覆盖超过16 MiB：" + pair.Key);
                input[pair.Key] = bytes;
            }
            return LoadCombined(RootPath, Array.Empty<string>(), "", input);
        }

        private void PrepareEventChoiceDefinition(ExternalContentDefinition definition, string relative)
        {
            string source = PackId + "/" + relative;
            if (definition.Data["cardId"] != null && (definition.Data["cardId"].Type != JTokenType.String || (string)definition.Data["cardId"] != definition.DefinitionId))
                throw new InvalidDataException(source + ":data.cardId: 必须与最终定义 ID 一致；替换目标放在 replaces 中。");
            var handlers = (definition.AbilityHandlers ?? new List<ExternalAbilityHandler>())
                .Where(handler => handler != null).Select(handler => handler.HandlerId).ToArray();
            string ReadChoiceScript(string path)
            {
                ValidateEventScriptPath(path);
                try { LoadScript(path); }
                catch (SyntaxErrorException error)
                { throw new InvalidDataException("Lua 编译失败 " + path + "：" + error.Message, error); }
                return GetScript(path);
            }
            var contract = EventChoiceContract.Parse(definition.Data, source, ReadChoiceScript, handlers);
            foreach (string completionId in contract.Choices.Select(choice => choice.CompletionHandlerId).Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal))
            {
                var matching = definition.AbilityHandlers.Where(handler => handler != null && handler.HandlerId == completionId).ToArray();
                if (matching.Length != 1) throw new InvalidDataException(source + ": 完成处理器身份重复或不存在：" + completionId);
                var handler = matching[0];
                handler.Script = EventChoiceContract.ValidateReferencedScript(handler.Script, source,
                    "abilityHandlers[" + completionId + "]", ReadChoiceScript);
            }
            var rawChoices = (JArray)definition.Data["choices"];
            for (int i = 0; i < contract.Choices.Count; i++) rawChoices[i]["script"] = contract.Choices[i].Script;
            if (contract.ImmediateResolve != null) definition.Data["immediateResolve"]["script"] = contract.ImmediateResolve.Script;
        }

        private void ValidateEventScriptPath(string relative)
        {
            string resolved = ResolvePath(relative);
            for (string current = resolved; current != null; current = Path.GetDirectoryName(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("事件脚本路径不能包含重解析点：" + relative);
                if (string.Equals(current, RootPath, StringComparison.OrdinalIgnoreCase)) return;
            }
            throw new InvalidDataException("事件脚本不在所属包内：" + relative);
        }

        private static ExternalContentPack LoadCombined(string root, IEnumerable<string> presentationRoots, string registrationIdentity,
            IReadOnlyDictionary<string, byte[]> snapshotInput = null, ExternalContentPack presentationSeed = null,
            IReadOnlyDictionary<string, byte[]> snapshotInputHashes = null)
        {
            var pack = new ExternalContentPack
            {
                RootPath = Path.GetFullPath(root),
                snapshotInput = snapshotInput,
                snapshotInputHashes = snapshotInputHashes
            };
            JObject manifest = pack.ReadJson("pack.json");
            if (!new[] { 2, 3 }.Contains((int?)manifest["schemaVersion"] ?? 0) || string.IsNullOrWhiteSpace((string)manifest["packId"]) ||
                string.IsNullOrWhiteSpace((string)manifest["version"]) || !(manifest["definitions"] is JArray))
                throw new InvalidDataException("内容包 pack.json 缺少必需字段或 schemaVersion 不支持。");
            pack.PackId = (string)manifest["packId"];
            pack.SchemaVersion = (int)manifest["schemaVersion"];
            pack.Manifest = (JObject)manifest.DeepClone();
            if (manifest["uiIcons"] != null) throw new InvalidDataException("uiIcons 已撤销，请使用 presentation.icons。");
            if (presentationSeed == null)
            {
                pack.Presentation = GameplayPresentationCatalog.Load(manifest["presentation"], pack.PackId, pack.ReadPresentationJson, pack.ReadPresentationArtwork);
                pack.LoadPresentationSources(presentationRoots);
            }
            else
            {
                pack.Presentation = presentationSeed.Presentation.WithContentHash("");
                presentationSeed.CopyPresentationSourcesTo(pack);
                foreach (string path in presentationSeed.presentationFiles) { pack.ReadFile(path); pack.presentationFiles.Add(path); }
            }
            pack.presentationSourceInput += registrationIdentity;
            if (manifest["diyPresentations"] != null)
            {
                if (snapshotInput == null || !(manifest["diyPresentations"] is JArray additions)) throw new InvalidDataException("diy_presentation_snapshot_invalid");
                foreach (var token in additions)
                {
                    if (!(token is JObject item) || item["packId"]?.Type != JTokenType.String || !(item["presentation"] is JObject declaration))
                        throw new InvalidDataException("diy_presentation_declaration_invalid");
                    pack.Presentation.AddDiyPresentation((string)item["packId"], declaration, pack.ReadPresentationJson, pack.ReadPresentationArtwork);
                }
                pack.Presentation.ValidateAllReferences();
            }
            foreach (string path in pack.Presentation.DefaultScriptPaths) pack.LoadPresentationScript(path);
            if (manifest["settlementHandlers"] is JArray handlers)
                foreach (var token in handlers)
                {
                    var handler = token.ToObject<ExternalSettlementHandlerDefinition>();
                    if (handler == null || string.IsNullOrWhiteSpace(handler.HandlerId) || string.IsNullOrWhiteSpace(handler.Script) || string.IsNullOrWhiteSpace(handler.EntryPoint) || string.IsNullOrWhiteSpace(handler.Version) || pack.settlementHandlers.Any(h => h.HandlerId == handler.HandlerId)) throw new InvalidDataException("settlement_handler_invalid");
                    pack.LoadPresentationScript(handler.Script); pack.settlementHandlers.Add(handler);
                }
            else if (manifest["settlementHandlers"] != null) throw new InvalidDataException("settlement_handlers_schema_invalid");
            if (pack.SchemaVersion == 3 && (!(manifest["requiredCapabilities"] is JArray capabilities) || capabilities.Any(c => c.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)c)) ||
                !(manifest["expansionDependencies"] is JArray dependencies) || dependencies.OfType<JObject>().Count() != dependencies.Count || dependencies.Any(d => d["expansionId"]?.Type != JTokenType.String || !(d["requires"] is JArray needs) || needs.Any(n => n.Type != JTokenType.String)) ||
                !(manifest["setupRecipes"] is JArray declaredRecipes) || declaredRecipes.Any(r => r.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)r))))
                throw new InvalidDataException("schema3_manifest_invalid");
            if (manifest["setupRecipes"] is JArray recipes)
                foreach (string path in recipes.Values<string>()) pack.setupRecipes.Add(pack.ReadJson(path).ToObject<YC.Domain.Rules.GameSetupRecipe>());
            if (manifest["artworkSlices"] != null) pack.ReadArtworkSlices((string)manifest["artworkSlices"]);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var abilityIds = new HashSet<string>(StringComparer.Ordinal);
            var subscriptionIds = new HashSet<string>(StringComparer.Ordinal);
            // schema 3 的玩法身份来自清单；schema 2 没有模式目录，只保留旧包兼容。
            var knownModes = new HashSet<string>(pack.SchemaVersion == 2 ? new[] { "standard", "entrepreneur" } : Array.Empty<string>(), StringComparer.Ordinal);
            var knownMechanisms = GameplayMechanismCatalog.Read(manifest);
            if (manifest["ruleModes"] is JArray declaredModes)
                foreach (var item in declaredModes.OfType<JObject>())
                    if (item["modeId"]?.Type == JTokenType.String && !knownModes.Add((string)item["modeId"]) && pack.SchemaVersion == 3)
                        throw new InvalidDataException("rule_mode_duplicate:" + (string)item["modeId"]);
            var rawManifestDefinitions = ((JArray)manifest["definitions"]).Values<string>().ToArray();
            pack.manifestDefinitionCount = rawManifestDefinitions.Length;
            IEnumerable<KeyValuePair<string, JObject>> documentsToLoad;
            int seedPrefixCount = 0;
            if (presentationSeed != null && presentationSeed.DiyComposition == null)
            {
                foreach (var filePair in presentationSeed.files)
                    if (!pack.files.ContainsKey(filePair.Key)) pack.files.Add(filePair.Key, filePair.Value);
                lock (presentationSeed.fileSha256Cache)
                {
                    foreach (var hashPair in presentationSeed.fileSha256Cache)
                        if (pack.files.TryGetValue(hashPair.Key, out var currentBytes) &&
                            presentationSeed.files.TryGetValue(hashPair.Key, out var seedBytes) &&
                            ReferenceEquals(currentBytes, seedBytes))
                            pack.fileSha256Cache[hashPair.Key] = hashPair.Value;
                }
                foreach (var scriptPair in presentationSeed.scripts)
                    if (!pack.scripts.ContainsKey(scriptPair.Key)) pack.scripts.Add(scriptPair.Key, scriptPair.Value);
                pack.assembledModuleTargets.UnionWith(presentationSeed.assembledModuleTargets);
                seedPrefixCount = presentationSeed.manifestDefinitionCount;
                for (int i = 0; i < seedPrefixCount; i++)
                    AddSeededCoreDefinition(pack, presentationSeed.definitions[i], ids, abilityIds, subscriptionIds);
                documentsToLoad = rawManifestDefinitions.Skip(seedPrefixCount)
                    .Select(path => new KeyValuePair<string, JObject>(path, pack.ReadJson(path)));
            }
            else
            {
                documentsToLoad = pack.ReadDefinitionDocuments(manifest);
            }
            foreach (var document in documentsToLoad)
            {
                string relative = document.Key;
                var json = document.Value;
                if (json["expansionId"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)json["expansionId"]) ||
                    json.Property("replaces") == null || (json["replaces"].Type != JTokenType.Null && json["replaces"].Type != JTokenType.Object))
                    throw new InvalidDataException("内容必须填写 expansionId 和 replaces（不替换时为 null）：" + relative);
                var definition = ReadDefinition(json);
                if (definition == null || string.IsNullOrWhiteSpace(definition.DefinitionId) || !ids.Add(definition.DefinitionId) ||
                    string.IsNullOrWhiteSpace(definition.Version) || string.IsNullOrWhiteSpace(definition.DisplayName) || definition.Data == null || definition.Abilities == null)
                    throw new InvalidDataException("内容定义缺字段或 ID 重复：" + relative);
                if (definition.ApplicableModes == null || definition.RequiredCapabilities == null || definition.RequiredMechanisms == null ||
                    definition.ApplicableModes.Distinct().Count() != definition.ApplicableModes.Count || definition.ApplicableModes.Any(m => !knownModes.Contains(m)) ||
                    definition.RequiredMechanisms.Distinct(StringComparer.Ordinal).Count() != definition.RequiredMechanisms.Count ||
                    definition.RequiredMechanisms.Any(m => !knownMechanisms.ContainsKey(m)) ||
                    definition.RequiredCapabilities.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("content_mode_declaration_invalid:" + definition.DefinitionId);
                ValidateItemZoneDeclaration(json, definition);
                UsageTrackContent.Validate(json, definition);
                pack.Presentation.ValidateReferences(definition.Presentation);
                pack.Presentation.ValidateEnterpriseDescriptions(definition);
                if ((definition.ContentType == "enterprise" || definition.ContentType == "department") && definition.Presentation != null)
                    pack.presentationFiles.Add(relative);
                if (!string.IsNullOrEmpty(definition.Presentation?.DetailScript)) pack.LoadPresentationScript(definition.Presentation.DetailScript);
                if (!new[] { "character", "facility", "event", "city_style", "enterprise", "department", "component", "contract", "award", "enterprise_board", "entrepreneur_ability", "entrepreneur_round" }.Contains(definition.ContentType))
                    throw new InvalidDataException("未知内容类型：" + definition.ContentType);
                // 正式内容只接受稳定选择合同；旧数组属于离线迁移输入。
                if (definition.ContentType == "event") pack.PrepareEventChoiceDefinition(definition, relative);
                ValidateReplacement(definition);
                if (!string.IsNullOrEmpty(definition.DataTemplate))
                {
                    var template = pack.ReadJson(definition.DataTemplate);
                    if (definition.ContentType != "facility" || (string)template["contentType"] != "facility" || !(template["data"] is JObject))
                        throw new InvalidDataException("设施数据模板类型或 data 无效：" + definition.DataTemplate);
                    var data = (JObject)template["data"].DeepClone();
                    data.Merge(definition.Data, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace, MergeNullValueHandling = MergeNullValueHandling.Merge });
                    definition.Data = data;
                }
                // 已声明Cube外观的组件由真实Cube物体/获准的通用方格表现，不要求另造位图。
                // 卡牌、Token等其他内容仍必须提供原有正式贴图；此处不选材、不生成或替换资产。
                bool declaredDie = definition.ContentType == "component" && definition.ItemTypeId == "core.die" && (string)definition.Data["physicalPresentation"] == "die" && (int?)definition.Data["sides"] == 6;
                bool declaredCube = definition.ContentType == "component" && definition.CubeAppearance != null && ItemTypeRegistry.CreateBuiltIn().Find(definition.ItemTypeId)?.PhysicalKind == ItemPhysicalKind.Cube;
                if (!(declaredCube || declaredDie) || !string.IsNullOrEmpty(definition.Artwork)) pack.ReadArtwork(definition.Artwork);
                if (!string.IsNullOrEmpty(definition.ArtworkSpriteId))
                {
                    definition.ArtworkSlice = pack.FindRegisteredArtworkSlice(definition.ArtworkSpriteId);
                    if (definition.ArtworkSlice == null || definition.ArtworkSlice.Artwork != definition.Artwork)
                        throw new InvalidDataException("卡牌的 artworkSpriteId 未登记或整图路径不一致：" + definition.DefinitionId);
                }
                if (definition.ContentType == "entrepreneur_ability" && definition.Data["entrepreneur"] != null)
                {
                    var model = definition.Data["entrepreneur"].ToObject<YC.Domain.Rules.EntrepreneurDefinition>();
                    YC.Domain.Rules.EntrepreneurContent.ValidateDefinitions(new[] { model });
                    if (model.DefinitionId != definition.DefinitionId) throw new InvalidDataException("entrepreneur_definition_identity_invalid");
                    foreach (var face in model.RoundGroups.SelectMany(g => g.Candidates))
                    {
                        pack.ReadArtwork(face.Artwork);
                        if (DiyFrozenFiles.Hex(pack.BorrowFileSha256(face.Artwork)) != face.ArtworkSha256)
                            throw new InvalidDataException("entrepreneur_artwork_hash_mismatch:" + face.SourceId);
                    }
                }
                if (definition.Data["effectScript"] != null) pack.LoadScript((string)definition.Data["effectScript"]);
                pack.ValidateValuationPreviews(definition);
                var zones = new HashSet<string>(StringComparer.Ordinal);
                if (definition.PlayerMarkerZones == null) throw new InvalidDataException("playerMarkerZones 不能为空。");
                foreach (var zone in definition.PlayerMarkerZones)
                    if (string.IsNullOrWhiteSpace((string)zone["zoneId"]) || !zones.Add((string)zone["zoneId"]) || (int?)zone["capacity"] < 0 || zone["capacity"] == null)
                        throw new InvalidDataException("玩家标记区 ID 或容量无效：" + definition.DefinitionId);
                foreach (var zone in definition.CardZones)
                    if (!zones.Add(zone.LocalZoneId)) throw new InvalidDataException("localZoneId 与既有玩家标记区重复：" + definition.DefinitionId);
                foreach (var ability in definition.Abilities)
                {
                    pack.Presentation.ValidateReferences(ability?.Presentation);
                    if (ability?.Settlement != null)
                    {
                        pack.Presentation.ValidateReferences(ability.Settlement.Presentation);
                        if (!new[] { "optional_insertion", "cleanup_order" }.Contains(ability.Settlement.EntryKind) || string.IsNullOrWhiteSpace(ability.Settlement.LocalId) || !ability.Settlement.LocalId.StartsWith(ability.AbilityId + ".", StringComparison.Ordinal)) throw new InvalidDataException("settlement_declaration_invalid");
                        foreach (string id in new[] { ability.Settlement.OfferHandlerId, ability.Settlement.AvailabilityHandlerId }.Where(id => !string.IsNullOrEmpty(id)))
                            if (!pack.settlementHandlers.Any(h => h.HandlerId == id)) throw new InvalidDataException("settlement_handler_missing:" + id);
                        if (string.IsNullOrEmpty(ability.Settlement.AvailabilityHandlerId) ||
                            ability.Settlement.EntryKind == "optional_insertion" && string.IsNullOrEmpty(ability.Settlement.OfferHandlerId)) throw new InvalidDataException("settlement_handler_missing");
                        if (ability.Settlement.EntryKind == "cleanup_order" && !new[] { "optional", "required" }.Contains(ability.Settlement.WholeEffectPolicy)) throw new InvalidDataException("settlement_whole_effect_policy_missing");
                    }
                    if (!string.IsNullOrEmpty(ability?.Presentation?.Effect?.PresentationScript)) pack.LoadPresentationScript(ability.Presentation.Effect.PresentationScript);
                    if (ability == null || string.IsNullOrWhiteSpace(ability.AbilityId) || !abilityIds.Add(ability.AbilityId) ||
                        string.IsNullOrWhiteSpace(ability.SubscriptionId) || !subscriptionIds.Add(ability.SubscriptionId) || string.IsNullOrWhiteSpace(ability.Version))
                        throw new InvalidDataException("能力 ID、订阅或版本缺失/重复：" + definition.DefinitionId);
                    if (ability.SkillType != "normal" && ability.SkillType != "persistent" && ability.SkillType != "one_shot")
                        throw new InvalidDataException("技能类型必须为 normal、persistent 或 one_shot：" + ability.AbilityId);
                    if (ability.SkillType == "persistent" && !ability.HasSpecialZone.HasValue)
                        throw new InvalidDataException("永续技能必须明确填写 hasSpecialZone：" + ability.AbilityId);
                    if (ability.HasSpecialZone == true && (ability.SkillType != "persistent" || !zones.Contains(ability.SpecialZoneId)))
                        throw new InvalidDataException("特殊区域只适用于永续技能，且必须引用本卡已定义的 zoneId：" + ability.AbilityId);
                    if (ability.HasSpecialZone != true && !string.IsNullOrEmpty(ability.SpecialZoneId))
                        throw new InvalidDataException("未启用特殊区域时 specialZoneId 必须为空：" + ability.AbilityId);
                    pack.LoadScript(ability.Script);
                    if (!string.IsNullOrEmpty(ability.CleanupScript)) pack.LoadScript(ability.CleanupScript);
                    if (ability.ObservedEvents == null || ability.ObservedEvents.Distinct(StringComparer.Ordinal).Count() != ability.ObservedEvents.Length ||
                        ability.ObservedEvents.Any(eventType => !new[] { "InfluenceRemoved", "InfluenceReplaced", "CharacterCardCovered", "CharacterEffectCompleted", "CharacterUseStarting", "CharacterUseFinished", "CollectionStarted", "OperatorDispatchStarting", EventCardEffectEventTypeIds.Revealed, FacilitySelectionEffectExecutor.StartingEvent, FacilitySelectionEffectExecutor.EndedEvent, "CandidateSetBuilding", YC.Domain.Rules.ExpansionSetupFlow.RetentionStartingEvent }.Contains(eventType)) ||
                        ability.ObservedEvents.Length > 0 && (ability.SkillType != "persistent" || !new[] { "departed_owner", "self" }.Contains(ability.ObserverSubjectPolicy)) ||
                        ability.ObservedEvents.Length == 0 && ability.ObserverSubjectPolicy != "") throw new InvalidDataException("持续事件声明无效：" + ability.AbilityId);
                    if (ability.EventResponseAttachments == null || ability.EventResponseAttachments.Any(pair =>
                        !ability.ObservedEvents.Contains(pair.Key) || !Enum.IsDefined(typeof(EventResponseAttachmentKind), pair.Value) ||
                        pair.Value == EventResponseAttachmentKind.DeferredPlayerResponse &&
                        (ability.ObserverSubjectPolicy != "departed_owner" || !new[] { "InfluenceRemoved", "InfluenceReplaced" }.Contains(pair.Key))))
                        throw new InvalidDataException("事件响应挂载声明无效：" + ability.AbilityId);
                    bool candidateObserver = ability.ObservedEvents.Contains("CandidateSetBuilding");
                    if (ability.ObservedEvents.Contains(OperatorDispatchFlow.StartingEvent) && (ability.ObserverSubjectPolicy != "self" ||
                        ability.EventResponseAttachments.ContainsKey(OperatorDispatchFlow.StartingEvent)))
                        throw new InvalidDataException("特派数量修正必须使用self，且不能声明效果响应挂载：" + ability.AbilityId);
                    if (candidateObserver ? ability.ObserverSubjectPolicy != "self" || (ability.CandidateKindFilter != YC.Domain.Facilities.FacilityBuildCandidateQuery.CandidateKind && !YC.Domain.Effects.OperationCandidateQuery.Supports(ability.CandidateKindFilter)) : ability.CandidateKindFilter != "")
                        throw new InvalidDataException("持续候选声明无效：" + ability.AbilityId);
                    if (ability.SettlementActionId.Length > 0 && (ability.SkillType != "persistent" || !new[] { CharacterSettlementOptionQuery.DoubleUseActionId, CharacterContentEffectExecutor.CleanupActionId }.Contains(ability.SettlementActionId))) throw new InvalidDataException("结算来源声明无效：" + ability.AbilityId);
                    if (ability.SettlementActionId == CharacterContentEffectExecutor.CleanupActionId && string.IsNullOrEmpty(ability.CleanupScript)) throw new InvalidDataException("可选收尾来源缺少收尾脚本：" + ability.AbilityId);
                }
                AbilitySourceLuaCatalog.ValidateAndLoad(pack, definition);
                CleanupSourceLuaCatalog.Validate(definition);
                if (definition.ContentType == "character" && (definition.Abilities.Count != 2 ||
                    definition.Abilities.Count(a => a.Mode == "strategy") != 1 || definition.Abilities.Count(a => a.Mode == "tactic") != 1))
                    throw new InvalidDataException("角色牌必须定义策略和计谋两个能力：" + definition.DefinitionId);
                definition.InternalCanonicalCache = new CanonicalJsonBox();
                pack.definitions.Add(definition);
            }
            if (presentationSeed != null && presentationSeed.DiyComposition == null)
            {
                for (int i = seedPrefixCount; i < presentationSeed.definitions.Count; i++)
                    AddSeededCoreDefinition(pack, presentationSeed.definitions[i], ids, abilityIds, subscriptionIds);
            }
            foreach (var definition in pack.definitions)
            {
                var visited = new HashSet<string>(StringComparer.Ordinal) { definition.DefinitionId };
                var currentDefinition = definition;
                while (currentDefinition.Replaces != null)
                {
                    var target = pack.definitions.FirstOrDefault(d => d.DefinitionId == currentDefinition.Replaces.DefinitionId);
                    if (target == null) break; // 允许声明另一个尚未装载扩展中的目标；此处不执行扩展替换。
                    if (target.ContentType != currentDefinition.Replaces.ContentType || target.ExpansionId != currentDefinition.Replaces.ExpansionId)
                        throw new InvalidDataException("替换目标的类型或扩展包与声明不一致：" + currentDefinition.DefinitionId);
                    if (target.ContentType == "event" && (int?)target.Data["color"] != (int?)currentDefinition.Data["color"])
                        throw new InvalidDataException("替换事件的颜色必须与原牌槽位一致：" + currentDefinition.DefinitionId);
                    if (!visited.Add(target.DefinitionId)) throw new InvalidDataException("内容替换关系存在循环：" + definition.DefinitionId);
                    currentDefinition = target;
                }
            }
            EntrepreneurContentCatalog.ValidateInstalled(pack.definitions);
            AbilitySourceLuaCatalog.ValidateCarrierPermissions(pack.definitions);
            AbilitySourceLuaCatalog.ValidateActionCardBindings(pack, pack.definitions);
            if (manifest["diyRuleBindings"] != null)
            {
                if (snapshotInput == null || !(manifest["diyRuleBindings"] is JArray ruleBindings))
                    throw new InvalidDataException("diy_rule_binding_snapshot_invalid");
                foreach (var token in ruleBindings)
                {
                    if (!(token is JObject binding) || binding["script"]?.Type != JTokenType.String || binding["eventType"]?.Type != JTokenType.String)
                        throw new InvalidDataException("diy_rule_binding_invalid");
                    string bindingEvent = (string)binding["eventType"];
                    if (bindingEvent == "CandidateSetBuilding")
                    {
                        if (!DiyRuleBindingCatalog.SupportsCandidateKind((string)binding["candidateKind"]) || binding["completion"] != null ||
                            binding["completedEffectTypes"] != null || binding["completionPolicy"] != null)
                            throw new InvalidDataException("diy_rule_binding_candidate_invalid");
                    }
                    else if (bindingEvent == "EffectCompleted")
                    {
                        if (binding["candidateKind"] != null || !(binding["completedEffectTypes"] is JArray types) ||
                            types.Any(type => type.Type != JTokenType.String) || !DiyRuleBinding.ValidCompletedTypes(types.Values<string>().ToArray()) ||
                            (string)binding["completionPolicy"] != "succeeded" && (string)binding["completionPolicy"] != "terminal")
                            throw new InvalidDataException("diy_rule_binding_completion_filter_invalid");
                    }
                    else if (DiyRuleBindingCatalog.SupportsPatchEvent(bindingEvent))
                    {
                        if (binding["completion"] != null || binding["candidateKind"] != null || binding["completedEffectTypes"] != null || binding["completionPolicy"] != null)
                            throw new InvalidDataException("diy_rule_binding_dispatch_patch_invalid");
                    }
                    else if (!DiyRuleBindingCatalog.SupportsEffectEvent(bindingEvent) || binding["candidateKind"] != null ||
                        binding["completedEffectTypes"] != null || binding["completionPolicy"] != null)
                        throw new InvalidDataException("diy_rule_binding_invalid");
                    pack.LoadScript((string)binding["script"]);
                    if (binding["completion"] is JObject completion) pack.LoadScript((string)completion["script"]);
                    else if (binding["completion"] != null) throw new InvalidDataException("diy_rule_binding_completion_invalid");
                }
            }
            pack.LoadFrozenModules(manifest);
            pack.ResolveActiveDefinitions(manifest["enabledExpansionIds"]);
            if (pack.activeDefinitions.Count == 0) throw new InvalidDataException("内容包没有启用的定义。");
            if (pack.activeDefinitions.SelectMany(d => d.UsageTracks).GroupBy(d => d.TrackId, StringComparer.Ordinal).Any(g => g.Count() > 1)) throw new InvalidDataException("usage_track_global_id_conflict");
            if (manifest["sharedArtwork"] is JObject shared)
                foreach (var item in shared.Properties()) { pack.ReadArtwork((string)item.Value); pack.sharedArtwork.Add(item.Name, (string)item.Value); }
            string extensionIdentity = pack.PresentationExtensionIdentity();
            pack.PresentationContentHash = pack.Presentation.SchemaVersion == 0
                ? string.Empty
                : ComputeFilesContentHash(pack.files.Where(p => pack.presentationFiles.Contains(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal), extensionIdentity);
            if (presentationSeed == null)
            {
                pack.ContentHash = ComputeFilesContentHash(pack.files.OrderBy(p => p.Key, StringComparer.Ordinal), extensionIdentity);
                pack.Presentation.BindContentHash(pack.ContentHash);
            }
            else
            {
                pack.deferredContentHash = () => ComputeFilesContentHash(pack.files.OrderBy(p => p.Key, StringComparer.Ordinal), extensionIdentity);
                pack.Presentation.BindDeferredContentHash(() => pack.ContentHash);
            }
            return pack;
        }

        private static void AddSeededCoreDefinition(ExternalContentPack pack, ExternalContentDefinition coreDef,
            HashSet<string> ids, HashSet<string> abilityIds, HashSet<string> subscriptionIds)
        {
            if (!ids.Add(coreDef.DefinitionId))
                throw new InvalidDataException("内容定义缺字段或 ID 重复：" + coreDef.DefinitionId);
            foreach (var ability in coreDef.Abilities)
                if (!abilityIds.Add(ability.AbilityId) || !subscriptionIds.Add(ability.SubscriptionId))
                    throw new InvalidDataException("能力 ID、订阅或版本缺失/重复：" + coreDef.DefinitionId);
            var copy = CloneForInternalSnapshot(coreDef);
            if (!string.IsNullOrEmpty(copy.ArtworkSpriteId))
                copy.ArtworkSlice = pack.FindRegisteredArtworkSlice(copy.ArtworkSpriteId);
            pack.definitions.Add(copy);
        }

        private static string ComputeFilesContentHash(IEnumerable<KeyValuePair<string, byte[]>> orderedFiles, string suffix)
        {
            const int ChunkBytes = 48 * 1024;
            var charBuffer = new char[64 * 1024];
            var byteBuffer = new byte[64 * 1024];
            var newline = new[] { (byte)'\n' };
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                foreach (var item in orderedFiles)
                {
                    byte[] header = Encoding.UTF8.GetBytes(item.Key + ":");
                    sha.TransformBlock(header, 0, header.Length, null, 0);
                    byte[] data = item.Value ?? Array.Empty<byte>();
                    int offset = 0;
                    while (data.Length - offset > ChunkBytes)
                    {
                        int chars = Convert.ToBase64CharArray(data, offset, ChunkBytes, charBuffer, 0);
                        for (int i = 0; i < chars; i++) byteBuffer[i] = (byte)charBuffer[i];
                        sha.TransformBlock(byteBuffer, 0, chars, null, 0);
                        offset += ChunkBytes;
                    }
                    int tail = data.Length - offset;
                    if (tail > 0)
                    {
                        int chars = Convert.ToBase64CharArray(data, offset, tail, charBuffer, 0);
                        for (int i = 0; i < chars; i++) byteBuffer[i] = (byte)charBuffer[i];
                        sha.TransformBlock(byteBuffer, 0, chars, null, 0);
                    }
                    sha.TransformBlock(newline, 0, 1, null, 0);
                }
                byte[] suffixBytes = string.IsNullOrEmpty(suffix) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(suffix);
                sha.TransformFinalBlock(suffixBytes, 0, suffixBytes.Length);
                return DiyFrozenFiles.Hex(sha.Hash);
            }
        }

        private IEnumerable<KeyValuePair<string, JObject>> ReadDefinitionDocuments(JObject manifest)
        {
            foreach (string path in manifest["definitions"].Values<string>())
                yield return new KeyValuePair<string, JObject>(path, ReadJson(path));
            if (manifest["facilityInventory"] == null) yield break;
            string inventoryPath = (string)manifest["facilityInventory"];
            var inventory = ReadJson(inventoryPath);
            // 独立设施定义与数量清单共享同一源，避免在 groups 中复制整份规则。
            if (inventory["definitionFiles"] != null)
            {
                if (!(inventory["definitionFiles"] is JArray files) || files.Any(f => f.Type != JTokenType.String))
                    throw new InvalidDataException("设施 definitionFiles 必须为相对路径数组。");
                foreach (string path in files.Values<string>())
                {
                    var definition = ReadJson(path);
                    if ((string)definition["contentType"] != "facility")
                        throw new InvalidDataException("设施清单引用了非设施定义：" + path);
                    yield return new KeyValuePair<string, JObject>(path, definition);
                }
            }
            if (!(inventory["groups"] is JArray groups)) throw new InvalidDataException("设施清单必须包含 groups 数组。");
            var generated = new List<JObject>();
            foreach (var group in groups)
            {
                string prefix = (string)group["idPrefix"];
                if (string.IsNullOrWhiteSpace(prefix) || !(group["definition"] is JObject basis) ||
                    (string)basis["contentType"] != "facility" || !(group["variants"] is JArray variants))
                    throw new InvalidDataException("设施清单组缺少 idPrefix、设施 definition 或 variants。");
                var colors = new HashSet<string>(StringComparer.Ordinal);
                foreach (var variant in variants)
                {
                    string color = (string)variant["color"];
                    if (!new[] { "blue", "yellow", "red", "rainbow" }.Contains(color) || !colors.Add(color) || variant["count"]?.Type != JTokenType.Integer)
                        throw new InvalidDataException("设施颜色无效、重复或数量不是整数。");
                    int count = (int)variant["count"];
                    var instances = variant["instances"] as JArray ?? new JArray();
                    if (count < 0 || count > 128 || instances.Count > count || generated.Count + count > 512)
                        throw new InvalidDataException("设施数量无效、少于显式实例数或超出清单上限。");
                    for (int i = 0; i < count; i++)
                    {
                        var entry = i < instances.Count ? instances[i] : null;
                        string id = entry == null ? prefix + "_" + color + "_" + (i + 1).ToString("000", System.Globalization.CultureInfo.InvariantCulture) : (string)entry["id"];
                        var definition = (JObject)basis.DeepClone();
                        definition["definitionId"] = id;
                        definition["artwork"] = (string)entry?["artwork"] ?? (string)variant["artwork"];
                        definition["artworkSpriteId"] = (string)entry?["artworkSpriteId"] ?? (string)variant["artworkSpriteId"] ?? "";
                        var data = definition["data"] as JObject ?? new JObject();
                        data["color"] = color; data["facilityId"] = id; data["manifestId"] = id;
                        definition["data"] = data;
                        generated.Add(definition);
                    }
                }
            }
            foreach (var definition in generated.OrderBy(d => (string)d["definitionId"], StringComparer.Ordinal))
                yield return new KeyValuePair<string, JObject>(inventoryPath + ":" + (string)definition["definitionId"], definition);
        }

        // 替换的是稳定牌组槽位，来源 definitionId 保留以便追踪扩展；不由加载顺序决定胜者。
        private void ResolveActiveDefinitions(JToken selection, string mode = "standard", IEnumerable<string> mechanisms = null)
            => ResolveActiveDefinitionsForModes(selection, mode, mechanisms, null);

        private void ResolveActiveDefinitionsForModes(JToken selection, string mode, IEnumerable<string> mechanisms, IEnumerable<string> modes)
        {
            HashSet<string> expansions = null;
            if (selection != null)
            {
                if (!(selection is JArray values) || values.Any(v => v.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)v)))
                    throw new InvalidDataException("enabledExpansionIds 必须为非空字符串数组。");
                expansions = new HashSet<string>(values.Values<string>(), StringComparer.Ordinal);
                if (expansions.Count != values.Count || expansions.Any(id => !definitions.Any(d => d.ExpansionId == id) &&
                    (DiyComposition == null || !(Manifest["expansionDependencies"] as JArray ?? new JArray()).OfType<JObject>().Any(d => (string)d["expansionId"] == id))))
                    throw new InvalidDataException("启用扩展 ID 重复或未在内容清单中定义。");
            }
            var selected = definitions.Where(d => d.Enabled && (expansions == null || expansions.Contains(d.ExpansionId)) &&
                GameplayMechanismCatalog.AppliesToModes(d, modes ?? new[] { mode }, mechanisms)).ToList();
            var byId = selected.ToDictionary(d => d.DefinitionId, StringComparer.Ordinal);
            var replacements = new Dictionary<string, ExternalContentDefinition>(StringComparer.Ordinal);
            foreach (var definition in selected)
            {
                if (definition.ContentType == "enterprise_board")
                    throw new InvalidDataException("该内容类型尚未接入对局，只能作为未启用的定义示例：" + definition.ContentType);
                if (definition.Replaces == null) continue;
                if (!byId.ContainsKey(definition.Replaces.DefinitionId))
                    throw new InvalidDataException("启用替换项必须同时加载并启用其目标扩展与定义：" + definition.DefinitionId);
                if (replacements.ContainsKey(definition.Replaces.DefinitionId))
                    throw new InvalidDataException("多个启用内容替换同一目标，必须明确选择扩展：" + definition.Replaces.DefinitionId);
                replacements.Add(definition.Replaces.DefinitionId, definition);
            }
            foreach (var root in selected.Where(d => d.Replaces == null))
            {
                var leaf = root;
                runtimeIds.Add(leaf.DefinitionId, root.DefinitionId);
                while (replacements.TryGetValue(leaf.DefinitionId, out var next))
                {
                    leaf = next;
                    runtimeIds.Add(leaf.DefinitionId, root.DefinitionId);
                }
                leaf.RuntimeId = root.DefinitionId;
                activeDefinitions.Add(leaf);
            }
        }

        private ExternalContentDefinition FindActiveDefinition(string type, string id)
        {
            if (!runtimeIds.TryGetValue(id ?? "", out var runtimeId)) return null;
            return activeDefinitions.FirstOrDefault(d => d.ContentType == type && d.RuntimeId == runtimeId);
        }

        internal string ActiveSlotId(string id) => runtimeIds.TryGetValue(id, out string root) ? root : id;

        /// <summary>沿正式活动目录校验和装配返回本局内容快照；调用者应按本局配置与内容哈希缓存。</summary>
        public ExternalContentPack CreateActiveSnapshot(YC.Domain.Rules.GameRuleConfiguration configuration)
            => ActiveContentCatalogBuilder.Build(this, configuration).Pack;

        internal ExternalContentPack CreateActiveSnapshot(IEnumerable<string> expansions, string activeHash = "", string mode = "standard", IEnumerable<string> mechanisms = null)
            => CreateActiveSnapshotForModes(expansions, activeHash, new[] { mode }, mechanisms);

        internal ExternalContentPack CreateActiveSnapshotForModes(IEnumerable<string> expansions, string activeHash, IEnumerable<string> modes, IEnumerable<string> mechanisms)
        {
            // 组合包有惰性读取的冻结文件；活动快照必须沿用同一输入，不能退回 core 磁盘路径。
            var snapshot = new ExternalContentPack { RootPath = RootPath, PackId = PackId, SchemaVersion = SchemaVersion,
                Manifest = (JObject)Manifest.DeepClone(), ContentHash = activeHash, PresentationContentHash = PresentationContentHash,
                Presentation = Presentation.WithContentHash(activeHash), snapshotInput = this.snapshotInput,
                snapshotInputHashes = this.snapshotInputHashes, manifestDefinitionCount = this.manifestDefinitionCount,
                officialPreparationOrigin = officialPreparationOrigin ?? this };
            CopyPresentationSourcesTo(snapshot);
            snapshot.definitions.AddRange(definitions.Select(CloneForInternalSnapshot));
            snapshot.presentationFiles.UnionWith(presentationFiles);
            snapshot.settlementHandlers.AddRange(settlementHandlers.Select(YC.Domain.State.GameStateCloneService.DeepClone));
            foreach (var pair in scripts) snapshot.scripts.Add(pair.Key, pair.Value);
            snapshot.assembledModuleTargets.UnionWith(assembledModuleTargets);
            foreach (var pair in files) snapshot.files.Add(pair.Key, pair.Value);
            lock (fileSha256Cache)
                foreach (var pair in fileSha256Cache) snapshot.fileSha256Cache.Add(pair.Key, pair.Value);
            foreach (var pair in artworkSlices) snapshot.artworkSlices.Add(pair.Key, CloneSlice(pair.Value));
            foreach (var pair in sharedArtwork) snapshot.sharedArtwork.Add(pair.Key, pair.Value);
            snapshot.setupRecipes.AddRange(setupRecipes.Select(YC.Domain.State.GameStateCloneService.DeepClone));
            snapshot.DiyComposition = DiyComposition;
            foreach (var pair in mountedScriptOrigins) snapshot.mountedScriptOrigins.Add(pair.Key, pair.Value);
            foreach (var pair in definitionOrigins) snapshot.definitionOrigins.Add(pair.Key, pair.Value);
            snapshot.diyAppendEntries.AddRange(diyAppendEntries.Select(YC.Domain.State.GameStateCloneService.DeepClone));
            snapshot.ResolveActiveDefinitionsForModes(new JArray(expansions), "standard", mechanisms, modes);
            return snapshot;
        }

        internal void SetActiveHash(string hash) { ContentHash = hash; Presentation.BindContentHash(hash); }
        private JObject ReadPresentationJson(string path)
        {
            PresentationFileStore.Resolve(RootPath, path);
            try { var result = ReadJson(path); presentationFiles.Add(path); return result; }
            catch (JsonException error) { throw new InvalidDataException("presentation_json_invalid:" + PackId + "/" + path + ":" + error.Message, error); }
        }
        private byte[] ReadPresentationArtwork(string path)
        { PresentationFileStore.Resolve(RootPath, path); ReadArtwork(path); presentationFiles.Add(path); return ReadFile(path); }
        private void LoadPresentationScript(string path) { LoadScript(path); presentationFiles.Add(path); }
        public bool TryPresent(string scriptPath, YC.Domain.Presentation.GameplayPresentationContext context, out YC.Domain.Presentation.GameplayPresentationResult result, out LuaFailureCode code, out string diagnostic)
        {
            result = null;
            if (!presentationFiles.Contains(scriptPath)) { code = LuaFailureCode.InvalidDefinition; diagnostic = "未登记显示脚本。"; return false; }
            string source = GetScript(scriptPath);
            var definition = new LuaScriptDefinition(PackId + ":presentation", "presentation", "Present", "1", source, LuaContentHasher.ComputeSha256(source));
            try
            {
                if (context?.Purpose == "enterprise_detail") context = PrepareEnterpriseDetailContext(scriptPath, context);
            }
            catch (Exception error) when (error is InvalidDataException || error is ArgumentException)
            { code = LuaFailureCode.InvalidDefinition; diagnostic = error.Message; return false; }
            if (!new MoonSharpLuaRuntimeHost().TryPresent(definition, context, out result, out code, out diagnostic)) return false;
            try { Presentation.ValidateReferences(result); return true; }
            catch (InvalidDataException error) { result = null; code = LuaFailureCode.InvalidReturnShape; diagnostic = error.Message; return false; }
        }

        // 动态身份由查看者可见投影授权；逐级文案只取当前活动目录，绝不读取对局状态。
        private YC.Domain.Presentation.GameplayPresentationContext PrepareEnterpriseDetailContext(string scriptPath,
            YC.Domain.Presentation.GameplayPresentationContext context)
        {
            YC.Domain.Presentation.GameplayPresentationNormalizer.Validate(context);
            var content = activeDefinitions.Find(value => value.DefinitionId == context.SourceDefinitionId &&
                (value.ContentType == "enterprise" || value.ContentType == "department"));
            if (content == null || content.Presentation?.DetailScript != scriptPath)
                throw new InvalidDataException("presentation_enterprise_source_invalid:" + context.SourceDefinitionId);
            var safe = YC.Domain.Presentation.GameplayPresentationNormalizer.Clone(context);
            if (safe.Facts == null || safe.Facts.Kind != YC.Domain.State.NormalizedValueKind.Object)
                throw new InvalidDataException("presentation_enterprise_facts_invalid");
            safe.Facts.Properties.RemoveAll(value => value.Name == "enterpriseLevelDescriptions" || value.Name == "activeDepartmentLevelDescriptions");
            safe.Facts.Properties.Add(new YC.Domain.State.NormalizedValueEntry { Name = "enterpriseLevelDescriptions", Value = LevelDescriptions(content) });
            var active = safe.Facts.Properties.Find(value => value.Name == "activeDepartmentDefinitionId")?.Value;
            if (active != null)
            {
                if (content.ContentType != "enterprise" || (string)content.Data["departmentRewardPolicy"] != "active_department" ||
                    active.Kind != YC.Domain.State.NormalizedValueKind.String || string.IsNullOrWhiteSpace(active.StringValue))
                    throw new InvalidDataException("presentation_active_department_invalid");
                var department = activeDefinitions.Find(value => value.DefinitionId == active.StringValue && value.ContentType == "department" &&
                    (string)value.Data["enterpriseRuntimeId"] == content.RuntimeId);
                if (department == null) throw new InvalidDataException("presentation_active_department_invalid:" + active.StringValue);
                safe.Facts.Properties.Add(new YC.Domain.State.NormalizedValueEntry { Name = "activeDepartmentLevelDescriptions", Value = LevelDescriptions(department) });
            }
            safe.Facts = YC.Domain.State.NormalizedValue.CreateObject(safe.Facts.Properties);
            return safe;
        }
        private static YC.Domain.State.NormalizedValue LevelDescriptions(ExternalContentDefinition content)
        {
            var levels = content.Data[content.ContentType == "department" ? "rewards" : "levels"] as JArray;
            if (levels == null) throw new InvalidDataException("presentation_enterprise_levels_missing:" + content.DefinitionId);
            return YC.Domain.State.NormalizedValue.CreateArray(levels.Where(level => (int?)level["level"] > 0 && level["description"] != null)
                .OrderBy(level => (int)level["level"])
                .Select(level => YC.Domain.Presentation.GameplayPresentationNormalizer.ToNormalized(
                    GameplayPresentationCatalog.ReadDto<YC.Domain.Presentation.GameplayTextRef>(level["description"]))).ToList());
        }

        private static void ValidateReplacement(ExternalContentDefinition definition)
        {
            var replacement = definition.Replaces;
            if (replacement == null) return;
            if (string.IsNullOrWhiteSpace(replacement.ExpansionId) || string.IsNullOrWhiteSpace(replacement.DefinitionId) ||
                replacement.ContentType != definition.ContentType || replacement.DefinitionId == definition.DefinitionId)
                throw new InvalidDataException("替换必须引用同类资源，明确目标扩展包和 ID，且不能替换自身：" + definition.DefinitionId);
        }

        public string ResolvePath(string relative)
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new InvalidDataException("内容资源必须使用包内相对路径。");
            string result = Path.GetFullPath(Path.Combine(RootPath, relative));
            string prefix = RootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("内容路径越出包目录：" + relative);
            return result;
        }
        private byte[] ReadFile(string relative)
        {
            if (files.TryGetValue(relative, out var bytes)) return bytes;
            string path = ResolvePath(relative);
            if (snapshotInput != null)
            {
                if (!snapshotInput.TryGetValue(relative, out bytes)) throw new InvalidDataException("冻结内容快照缺少文件：" + relative);
                files.Add(relative, bytes); return bytes;
            }
            if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("内容文件不存在或超过 16 MiB：" + relative);
            bytes = File.ReadAllBytes(path); files.Add(relative, bytes); return bytes;
        }
        private JObject ReadJson(string relative)
        {
            return JObject.Parse(Encoding.UTF8.GetString(ReadFile(relative)), new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        }
        internal void ReadArtwork(string relative)
        {
            string ext = Path.GetExtension(relative ?? "").ToLowerInvariant();
            if (ext != ".png" && ext != ".jpg" && ext != ".jpeg") throw new InvalidDataException("贴图必须为 PNG 或 JPEG：" + relative);
            ReadFile(relative);
        }
        public bool HasArtworkFile(string relative) => !string.IsNullOrEmpty(relative) && files.ContainsKey(relative);

        internal static ExternalContentDefinition ReadDefinition(JObject json)
        {
            var definitionJson = (JObject)json.DeepClone();
            AbilitySourceLuaCatalog.ValidateRaw(json);
            definitionJson.Remove("presentation");
            if (definitionJson["abilities"] is JArray abilityJsons)
                foreach (var abilityJson in abilityJsons.OfType<JObject>())
                { abilityJson.Remove("presentation"); if (abilityJson["settlement"] is JObject settlementJson) settlementJson.Remove("presentation"); }
            if (definitionJson["abilitySources"] is JArray sourceJsons)
                foreach (JObject sourceJson in sourceJsons)
                foreach (JObject actionJson in (sourceJson.GetValue("actions", StringComparison.OrdinalIgnoreCase) as JArray ?? new JArray()))
                    actionJson.Property("presentation", StringComparison.OrdinalIgnoreCase)?.Remove();
            var definition = definitionJson.ToObject<ExternalContentDefinition>();
            if (json["abilitySources"] is JArray originalSources)
                for (int sourceIndex = 0; sourceIndex < definition.AbilitySources.Count; sourceIndex++)
                {
                    var originalActions = ((JObject)originalSources[sourceIndex]).GetValue("actions", StringComparison.OrdinalIgnoreCase) as JArray;
                    for (int actionIndex = 0; actionIndex < definition.AbilitySources[sourceIndex].Actions.Count; actionIndex++)
                        definition.AbilitySources[sourceIndex].Actions[actionIndex].Presentation = GameplayPresentationCatalog.ReadDto<YC.Domain.Presentation.AbilityActionPresentationDefinition>(
                            ((JObject)originalActions[actionIndex]).GetValue("presentation", StringComparison.OrdinalIgnoreCase));
                }
            definition.Presentation = GameplayPresentationCatalog.ReadDto<YC.Domain.Presentation.ContentPresentationDefinition>(json["presentation"]);
            if (json["abilities"] is JArray originalAbilities)
                for (int i = 0; i < definition.Abilities.Count; i++)
                {
                    definition.Abilities[i].Presentation = GameplayPresentationCatalog.ReadDto<YC.Domain.Presentation.AbilityPresentationDefinition>(originalAbilities[i]["presentation"]);
                    if (definition.Abilities[i].Settlement != null) definition.Abilities[i].Settlement.Presentation = GameplayPresentationCatalog.ReadDto<YC.Domain.Presentation.SettlementPresentationDefinition>(originalAbilities[i]["settlement"]?["presentation"]);
                }
            return definition;
        }

        private static void ValidateItemZoneDeclaration(JObject json, ExternalContentDefinition definition)
        {
            var types = ItemTypeRegistry.CreateBuiltIn();
            var templates = ZoneTemplateRegistry.CreateBuiltIn(types);
            string carrierTypeId = definition.SetupItemType;
            if (types.Find(carrierTypeId) == null) throw new InvalidDataException("itemTypeId 未注册：" + definition.DefinitionId);
            string requiredTypeId = definition.ContentType == "component" ? carrierTypeId : definition.ContentType == "contract" ? ItemTypeRegistry.ContractTokenTypeId : definition.ContentType == "award" ? "core.award_card" : definition.ContentType == "character" ? "core.character_card" : definition.ContentType == "facility" ? "core.facility_card" : definition.ContentType == "event" ? "core.event_card" : definition.ContentType == "entrepreneur_ability" ? "entrepreneur.ability_card" : definition.ContentType == "entrepreneur_round" ? "entrepreneur.round_card" : "core.board_card";
            if (!types.IsAssignableTo(carrierTypeId, requiredTypeId)) throw new InvalidDataException("itemTypeId 物理身份与内容类型不相容：" + definition.DefinitionId);
            if (definition.CardZones == null) throw new InvalidDataException("cardZones 不能为空：" + definition.DefinitionId);
            if (json["cardZones"] == null) return;
            if (!(json["cardZones"] is JArray zones)) throw new InvalidDataException("cardZones 必须为数组：" + definition.DefinitionId);
            var localIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in zones)
            {
                if (!(raw is JObject obj)) throw new InvalidDataException("cardZones 必须为对象数组：" + definition.DefinitionId);
                if (!templates.ValidateExternalFields(obj.Properties().Select(property => property.Name), out var reason)) throw new InvalidDataException(reason + ": " + definition.DefinitionId);
                if (obj.Property("maxMarkersPerPayment") != null && obj["maxMarkersPerPayment"].Type != JTokenType.Integer) throw new InvalidDataException("maxMarkersPerPayment_invalid: " + definition.DefinitionId);
                if (obj["slots"] != null && (obj["slots"] is not JArray slotIds || slotIds.Any(slot => slot.Type != JTokenType.String))) throw new InvalidDataException("slots_invalid:" + definition.DefinitionId);
                // 容量是否提供要看原 JSON，而非反序列化后的默认值。
                if (obj["capacityPolicy"]?.Value<string>() == "unbounded" && obj.Property("capacity") != null) throw new InvalidDataException("capacity_rejected: " + definition.DefinitionId);
            }
            foreach (var declaration in definition.CardZones)
            {
                if (!localIds.Add(declaration.LocalZoneId)) throw new InvalidDataException("localZoneId_duplicate: " + definition.DefinitionId);
                if (!templates.ValidateCardZoneDeclaration(carrierTypeId, declaration, out var reason)) throw new InvalidDataException(reason + ": " + definition.DefinitionId);
            }
        }
        private static void ValidateArtworkSlice(ExternalArtworkSlice slice, string definitionId)
        {
            if (slice == null || slice.X < 0 || slice.Y < 0 || slice.Width <= 0 || slice.Height <= 0 ||
                (long)slice.X + slice.Width > slice.SourceWidth || (long)slice.Y + slice.Height > slice.SourceHeight)
                throw new InvalidDataException("卡牌内容必须提供有效 artworkSlice 矩形：" + definitionId);
        }

        private static ExternalArtworkSlice CloneSlice(ExternalArtworkSlice slice) => slice == null ? null :
            new ExternalArtworkSlice { Id = slice.Id, Artwork = slice.Artwork, SourceWidth = slice.SourceWidth,
                SourceHeight = slice.SourceHeight, X = slice.X, Y = slice.Y, Width = slice.Width, Height = slice.Height };

        private void ReadArtworkSlices(string relative)
        {
            var document = ReadJson(relative);
            if ((int?)document["schemaVersion"] != 1 || (string)document["coordinateOrigin"] != "bottom-left" ||
                !(document["sheets"] is JArray sheets) || !(document["slices"] is JArray slices))
                throw new InvalidDataException("卡牌切片清单缺字段或坐标系不支持：" + relative);
            var byId = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (JObject sheet in sheets)
            {
                string id = (string)sheet["id"];
                if (string.IsNullOrWhiteSpace(id) || byId.ContainsKey(id)) throw new InvalidDataException("整图 ID 为空或重复。");
                int width = (int?)sheet["width"] ?? 0, height = (int?)sheet["height"] ?? 0;
                int rows = (int?)sheet["rows"] ?? 0, columns = (int?)sheet["columns"] ?? 0;
                int cellWidth = (int?)sheet["cellWidth"] ?? 0, cellHeight = (int?)sheet["cellHeight"] ?? 0;
                if (rows <= 0 || columns <= 0 || cellWidth <= 0 || cellHeight <= 0 ||
                    (long)columns * cellWidth != width || (long)rows * cellHeight != height)
                    throw new InvalidDataException("整图网格尺寸不一致：" + id);
                ReadArtwork((string)sheet["artwork"]);
                byId.Add(id, sheet);
            }
            var occupied = new HashSet<string>(StringComparer.Ordinal);
            foreach (JObject entry in slices)
            {
                string id = (string)entry["id"], sheetId = (string)entry["sheetId"];
                if (string.IsNullOrWhiteSpace(id) || artworkSlices.ContainsKey(id) ||
                    sheetId == null || !byId.TryGetValue(sheetId, out var sheet) || !(entry["rect"] is JObject rect))
                    throw new InvalidDataException("切片 ID、整图引用或矩形无效：" + id);
                if (new[] { "x", "y", "width", "height" }.Any(field => rect[field]?.Type != JTokenType.Integer))
                    throw new InvalidDataException("切片矩形必须明确填写四个整数像素值：" + id);
                var slice = rect.ToObject<ExternalArtworkSlice>();
                slice.Id = id; slice.Artwork = (string)sheet["artwork"];
                slice.SourceWidth = (int)sheet["width"]; slice.SourceHeight = (int)sheet["height"];
                ValidateArtworkSlice(slice, id);
                int cell = (int?)entry["cell"] ?? 0, columns = (int)sheet["columns"], rows = (int)sheet["rows"];
                int w = (int)sheet["cellWidth"], h = (int)sheet["cellHeight"];
                if (cell <= 0 || cell > rows * columns || !occupied.Add(sheetId + ":" + cell) ||
                    (sheet["skippedCells"] as JArray)?.Values<int>().Contains(cell) == true ||
                    (int?)entry["row"] != (cell - 1) / columns + 1 || (int?)entry["column"] != (cell - 1) % columns + 1 ||
                    slice.X != ((cell - 1) % columns) * w || slice.Y != slice.SourceHeight - ((cell - 1) / columns + 1) * h ||
                    slice.Width != w || slice.Height != h)
                    throw new InvalidDataException("切片格子越界、重复、已跳过或矩形与原图序号不一致：" + id);
                artworkSlices.Add(id, slice);
            }
        }
        private void ValidateValuationPreviews(ExternalContentDefinition definition)
        {
            if (definition == null || definition.ValuationPreviews == null || definition.ValuationPreviews.Count == 0)
                return;
            var targets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var vp in definition.ValuationPreviews)
            {
                if (vp == null || string.IsNullOrWhiteSpace(vp.TargetId))
                    throw new InvalidDataException("valuation_preview_target_missing:" + definition.DefinitionId);
                if (!targets.Add(vp.TargetId))
                    throw new InvalidDataException("valuation_preview_target_duplicate:" + vp.TargetId);
                if (vp.ProtocolVersion != ValuationPreviewNode.CurrentProtocolVersion)
                    throw new InvalidDataException("valuation_preview_protocol_invalid:" + vp.TargetId);
                if (vp.HasLuaBinding)
                {
                    LoadScript(vp.Script);
                    if (string.IsNullOrWhiteSpace(vp.EntryPoint))
                        throw new InvalidDataException("valuation_preview_entrypoint_missing:" + vp.TargetId);
                }
                else
                {
                    var node = vp.ToStaticNode();
                    if (!node.TryValidate(out string reason))
                        throw new InvalidDataException("valuation_preview_invalid:" + vp.TargetId + ":" + reason);
                    if (node.Summary == null && (node.Branches == null || node.Branches.Count == 0))
                        throw new InvalidDataException("valuation_preview_empty:" + vp.TargetId);
                }
            }
        }

        internal void LoadScript(string relative)
        {
            if (scripts.ContainsKey(relative)) return;
            if (Path.GetExtension(relative) != ".lua") throw new InvalidDataException("脚本必须为 .lua：" + relative);
            string source = Encoding.UTF8.GetString(ReadFile(relative));
            new Script(CoreModules.None).LoadString(source, null, relative); // 只编译，不运行定义中的规则。
            scripts.Add(relative, source);
        }
        public string GetContentScript(string type, string id)
        {
            var definition = FindActiveDefinition(type, id) ?? throw new InvalidDataException("未启用的内容：" + id);
            return GetScript((string)definition.Data["effectScript"]);
        }
        public string GetFacilityScript(string effectId)
        {
            var matching = activeDefinitions.Where(d => d.ContentType == "facility" && (string)d.Data["effectId"] == effectId).ToList();
            if (matching.Count == 0) throw new InvalidDataException("设施效果没有外部定义：" + effectId);
            string path = (string)matching[0].Data["effectScript"];
            if (matching.Any(d => (string)d.Data["effectScript"] != path)) throw new InvalidDataException("相同设施 effectId 的脚本引用必须一致：" + effectId);
            return GetScript(path);
        }
        public string GetScript(string relative) => scripts.TryGetValue(relative, out var source) ? source : throw new InvalidDataException("未登记脚本：" + relative);
        public string GetScriptEntryId(string relative)
        {
            GetScript(relative); // 身份只来自当前包中已登记的路径，不能由 Lua 指定任意存储槽。
            return mountedScriptOrigins.TryGetValue(relative, out var origin)
                ? YC.Domain.State.StableIdFactory.Create("lua-script-entry", origin.PackId, origin.Relative)
                : YC.Domain.State.StableIdFactory.Create("lua-script-entry", PackId, relative);
        }
        public string GetDefinitionSourcePackId(string definitionId) =>
            definitionId != null && definitionOrigins.TryGetValue(definitionId, out var source) ? source : PackId;
        public byte[] GetArtworkBytes(string relative) => (byte[])ReadFile(relative).Clone();
        internal byte[] BorrowFileSha256(string relative)
        {
            byte[] data = ReadFile(relative);
            lock (fileSha256Cache)
            {
                if (fileSha256Cache.TryGetValue(relative, out var cached)) return cached;
                if (snapshotInputHashes != null && snapshotInputHashes.TryGetValue(relative, out var precomputed))
                {
                    fileSha256Cache[relative] = precomputed;
                    return precomputed;
                }
                using (var sha = System.Security.Cryptography.SHA256.Create())
                {
                    var computed = sha.ComputeHash(data);
                    fileSha256Cache[relative] = computed;
                    return computed;
                }
            }
        }
        public string FindArtwork(string type, string id) => FindActiveDefinition(type, id)?.Artwork;
        public ExternalArtworkSlice FindArtworkSlice(string type, string id) => CloneSlice(FindActiveDefinition(type, id)?.ArtworkSlice);
        public ExternalArtworkSlice FindRegisteredArtworkSlice(string id) => id != null && artworkSlices.TryGetValue(id, out var slice) ? CloneSlice(slice) : null;
        public string FindSharedArtwork(string id) => sharedArtwork.TryGetValue(id, out var path) ? path : null;
        public IReadOnlyList<CharacterCardDefinition> CreateCharacters() => activeDefinitions.Where(d => d.ContentType == "character").Select(d =>
        {
            var value = d.Data.ToObject<CharacterCardDefinition>();
            value.TemplateId = UseDefinitionIds ? d.DefinitionId : d.RuntimeId; value.CardId = value.TemplateId; value.Name = d.DisplayName;
            value.PersistentModes = d.Abilities.Where(a => a.SkillType == "persistent").Select(a => new CharacterModeDefinition {
                Mode = a.Mode, AbilityId = a.AbilityId, SkillType = a.SkillType, SettlementActionId = a.SettlementActionId,
                TitleKey = a.TitleKey, DescriptionKey = a.DescriptionKey }).ToList();
            value.ConfiguredStrategyAbilityId = d.Abilities.Single(a => a.Mode == "strategy").AbilityId;
            value.ConfiguredTacticAbilityId = d.Abilities.Single(a => a.Mode == "tactic").AbilityId;
            value.IsExternalDefinition = true;
            if (value.StrategyEffect == CharacterCardEffectKind.Unsupported) value.StrategyEffect = CharacterCardEffectKind.External;
            if (value.TacticEffect == CharacterCardEffectKind.Unsupported) value.TacticEffect = CharacterCardEffectKind.External;
            return value;
        }).ToList().AsReadOnly();
        public IReadOnlyList<EventCardDefinition> CreateEvents() => activeDefinitions.Where(d => d.ContentType == "event").Select(d =>
        {
            var value = d.Data.ToObject<EventCardDefinition>(); value.CardId = UseDefinitionIds ? d.DefinitionId : d.RuntimeId; value.Name = d.DisplayName;
            if (value.DescriptionRef == null && d.Presentation?.Description != null) value.DescriptionRef = d.Presentation.Description.Clone();
            return value;
        }).ToList().AsReadOnly();
        public IReadOnlyList<FacilityCardDefinition> CreateFacilities() => activeDefinitions.Where(d => d.ContentType == "facility").Select(d =>
        {
            var value = d.Data.ToObject<FacilityCardDefinition>(); value.FacilityId = UseDefinitionIds ? d.DefinitionId : d.RuntimeId; value.ManifestId = value.FacilityId; value.Name = d.DisplayName;
            if (value.DescriptionRef == null && d.Presentation?.Description != null) value.DescriptionRef = d.Presentation.Description.Clone();
            return value;
        }).ToList().AsReadOnly();
        public IReadOnlyList<CityStyleDefinition> CreateCityStyles() => activeDefinitions.Where(d => d.ContentType == "city_style").Select(d =>
        {
            var value = d.Data.ToObject<CityStyleDefinition>(); value.CityStyleId = UseDefinitionIds ? d.DefinitionId : d.RuntimeId; value.Name = d.DisplayName;
            value.SpecialActionId = (string)definitions.Single(r => r.DefinitionId == d.RuntimeId).Data["specialActionId"] ?? "";
            if (value.DescriptionRef == null && d.Presentation?.Description != null) value.DescriptionRef = d.Presentation.Description.Clone();
            return value;
        }).ToList().AsReadOnly();
        public IReadOnlyList<SpecialActionDefinition> CreateSpecialActions() => activeDefinitions.Where(d => d.ContentType == "city_style" && d.Data["specialAction"]?.Type == JTokenType.Object).Select(d =>
        {
            var value = d.Data["specialAction"].ToObject<SpecialActionDefinition>(); value.CityStyleId = UseDefinitionIds ? d.DefinitionId : d.RuntimeId;
            value.SpecialActionId = (string)definitions.Single(r => r.DefinitionId == d.RuntimeId).Data["specialActionId"] ?? "";
            return value;
        }).ToList().AsReadOnly();
    }
}
