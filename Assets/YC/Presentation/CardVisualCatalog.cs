using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using YC.Domain.Cards;
using YC.Domain.Rules;
using YC.Infrastructure.Lua;

namespace YC.Presentation
{
    [CreateAssetMenu(fileName = "CardVisualCatalog", menuName = "YC/Presentation/Card Visual Catalog")]
    public sealed class CardVisualCatalog : ScriptableObject
    {
        public const int ExpectedFacilityCount = 45;
        public const int ExpectedCityStyleCount = 6;
        public const int ExpectedCharacterFrontCount = 5;
        public const int ExpectedCharacterBackCount = 4;
        public const int ExpectedEventCount = 22;
        public const int ExpectedTextureCount = 83;

        [Serializable]
        public sealed class CharacterBackTextureEntry
        {
            [SerializeField] private PlayerColor color;
            [SerializeField] private Texture2D texture;

            public CharacterBackTextureEntry(PlayerColor configuredColor, Texture2D configuredTexture)
            {
                color = configuredColor;
                texture = configuredTexture;
            }

            public PlayerColor Color => color;
            public Texture2D Texture => texture;
        }

        [SerializeField] private CharacterBackTextureEntry[] characterBackTextures =
            new CharacterBackTextureEntry[0];
        [SerializeField] private Texture2D cityBoardTexture;
        [NonSerialized] private Func<string, string> runtimeDefinitionResolver;
        [NonSerialized] private ExternalContentPack cardDefinitionPack;
        [NonSerialized] private HashSet<string> cardDefinitionIds;
        [NonSerialized] private Dictionary<string, (string DefinitionId, string FaceId)> roundFaceCandidates;

        public void BindRuntimeDefinitions(Func<string, string> resolver) => runtimeDefinitionResolver = resolver;
        private string ResolveDefinition(string id) => runtimeDefinitionResolver?.Invoke(id) ?? id;

        private void EnsureCardDefinitionIndex()
        {
            var pack = ExternalContentRuntime.ActivePack;
            if (ReferenceEquals(cardDefinitionPack, pack) && cardDefinitionIds != null && roundFaceCandidates != null) return;
            var definitions = new HashSet<string>(StringComparer.Ordinal);
            var roundFaces = new Dictionary<string, (string DefinitionId, string FaceId)>(StringComparer.Ordinal);
            var itemTypes = YC.Domain.Items.ItemTypeRegistry.CreateBuiltIn();
            foreach (var definition in pack.Definitions.Concat(pack.ActiveDefinitions))
            {
                if (!definition.Enabled) continue;
                bool isCardContent =
                    definition.ContentType == "character" ||
                    definition.ContentType == "facility" ||
                    definition.ContentType == "event" ||
                    definition.ContentType == "award" ||
                    definition.ContentType == "city_style" ||
                    definition.ContentType == "entrepreneur_ability" ||
                    definition.ContentType == "entrepreneur_round" ||
                    (definition.ContentType == "component" &&
                     itemTypes.Find(definition.ItemTypeId)?.PhysicalKind == YC.Domain.Items.ItemPhysicalKind.Card);
                if (!isCardContent) continue;
                if (!string.IsNullOrEmpty(definition.DefinitionId)) definitions.Add(definition.DefinitionId);
                if (!string.IsNullOrEmpty(definition.RuntimeId)) definitions.Add(definition.RuntimeId);
                if (definition.ContentType == "entrepreneur_round" && definition.Data?["faces"] != null)
                {
                    foreach (var face in definition.Data["faces"])
                    {
                        var candidateId = (string)face?["candidateId"];
                        var faceId = (string)face?["faceId"];
                        if (string.IsNullOrEmpty(candidateId)) continue;
                        definitions.Add(candidateId);
                        if (!roundFaces.ContainsKey(candidateId))
                            roundFaces.Add(candidateId, (definition.DefinitionId, faceId ?? string.Empty));
                    }
                }
            }
            cardDefinitionIds = definitions;
            roundFaceCandidates = roundFaces;
            cardDefinitionPack = pack;
        }

        // 只读正式内容类型，不读取图片、图集或纹理；无图的有效定义仍是卡牌。
        public bool IsCardDefinition(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            EnsureCardDefinitionIndex();
            // 实例由调用方的正式候选声明／可见投影解析；类型判断不调用Host实例解析器。
            return cardDefinitionIds.Contains(id);
        }

        public int FacilityCount => CountContent("facility");
        public int CityStyleCount => CountContent("city_style");
        public int CharacterFrontCount => CountContent("character");
        public int CharacterBackCount => characterBackTextures == null ? 0 : characterBackTextures.Length;
        public int EventCount => CountContent("event");
        public int TextureCount => FacilityCount + CityStyleCount + CharacterFrontCount +
                                   CharacterBackCount + EventCount + (cityBoardTexture == null ? 0 : 1);

        private void OnEnable()
        {
#if UNITY_EDITOR
            if (!UnityEditor.AssetDatabase.Contains(this)) return;
#endif
            ValidateConfiguration();
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            if (!UnityEditor.AssetDatabase.Contains(this)) return;
            try { ValidateConfiguration(); }
            catch (Exception exception) { Debug.LogError("[CardVisualCatalog] " + exception.Message, this); }
        }

        public void ConfigureForEditor(
            IReadOnlyList<CharacterBackTextureEntry> configuredCharacterBacks,
            Texture2D configuredCityBoardTexture)
        {
            characterBackTextures = Copy(configuredCharacterBacks);
            cityBoardTexture = configuredCityBoardTexture;
            ValidateConfiguration();
            UnityEditor.EditorUtility.SetDirty(this);
        }
#endif

        public bool TryValidateConfiguration(out string reason)
        {
            try
            {
                ValidateConfiguration();
                reason = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                reason = exception.Message;
                return false;
            }
        }

        public Sprite GetFacility(string facilityId)
        {
            var definitionId = ResolveDefinition(facilityId);
            return ExternalContentRuntime.GetArtworkSprite("facility", definitionId) ??
                ExternalContentRuntime.GetDeclaredArtworkSprite("facility", definitionId);
        }

        public Sprite GetCityStyle(string cityStyleId) => ExternalContentRuntime.GetArtworkSprite("city_style", ResolveDefinition(cityStyleId));

        public Sprite GetCharacterFront(string cardId)
        {
            cardId = ResolveDefinition(cardId);
            var direct = ExternalContentRuntime.GetArtworkSprite("character", cardId);
            if (direct != null) return direct;
            var definition = CharacterCardDatabase.Get(cardId);
            return definition == null ? null : ExternalContentRuntime.GetArtworkSprite("character", definition.TemplateId);
        }

        public Texture2D GetCharacterBack(PlayerColor color) =>
            GetCharacterBack("character_back_" + ((int)color).ToString());

        public Texture2D GetCharacterBack(string backVisualKey) =>
            backVisualKey == "operator_back" || backVisualKey == "flowing_shape_back" || backVisualKey == "character_back_0" ||
            backVisualKey == "character_back_1" || backVisualKey == "character_back_2" ||
            backVisualKey == "character_back_3"
                ? ExternalContentRuntime.GetSharedArtwork(backVisualKey) : null;

        public Sprite GetEvent(string cardId) => ExternalContentRuntime.GetArtworkSprite("event", ResolveDefinition(cardId));

        public Sprite GetAward(string cardId)
        {
            var definitionId = ResolveDefinition(cardId);
            return ExternalContentRuntime.GetArtworkSprite("award", definitionId) ??
                ExternalContentRuntime.GetDeclaredArtworkSprite("award", definitionId);
        }

        public Sprite GetCardSprite(string id, string faceId = "")
        {
            if (string.IsNullOrEmpty(id)) return null;
            EnsureCardDefinitionIndex();
            if (roundFaceCandidates.TryGetValue(id, out var roundFace))
                return ExternalContentRuntime.GetDeclaredCardArtwork(roundFace.DefinitionId, roundFace.FaceId);
            var definitionId = ResolveDefinition(id);
            if (!string.IsNullOrEmpty(faceId))
            {
                var faced = ExternalContentRuntime.GetDeclaredCardArtwork(definitionId, faceId);
                if (faced != null) return faced;
            }
            return GetCharacterFront(definitionId) ??
                GetFacility(definitionId) ??
                GetEvent(definitionId) ??
                GetAward(definitionId) ??
                GetCityStyle(definitionId) ??
                ExternalContentRuntime.GetDeclaredCardArtwork(definitionId, faceId);
        }

        public Texture2D GetCityBoard() => ExternalContentRuntime.GetSharedArtwork("city_board");

        private void ValidateConfiguration()
        {
            if (characterBackTextures == null || characterBackTextures.Length != ExpectedCharacterBackCount)
                throw new InvalidOperationException("character back entries must contain exactly four persistent references.");
            var colors = new HashSet<PlayerColor>();
            foreach (var entry in characterBackTextures)
            {
                if (entry == null || !colors.Add(entry.Color))
                    throw new InvalidOperationException("character back color is missing or duplicated.");
                RequirePersistentTexture(entry.Texture, "character back '" + entry.Color + "'");
            }
            RequirePersistentTexture(cityBoardTexture, "city board");
        }

        private static int CountContent(string contentType)
        {
            var definitions = ExternalContentRuntime.Pack.ActiveDefinitions;
            var count = 0;
            foreach (var definition in definitions)
                if (definition.ContentType == contentType) count++;
            return count;
        }

        private static void RequirePersistentTexture(Texture2D texture, string label)
        {
            if (texture == null) throw new InvalidOperationException(label + " texture is missing.");
#if UNITY_EDITOR
            if (!UnityEditor.AssetDatabase.TryGetGUIDAndLocalFileIdentifier(texture, out var guid, out long localId) ||
                string.IsNullOrEmpty(guid) || localId == 0)
                throw new InvalidOperationException(label + " texture is not a persistent asset reference.");
#endif
        }

#if UNITY_EDITOR
        private static T[] Copy<T>(IReadOnlyList<T> source)
        {
            if (source == null) return new T[0];
            var result = new T[source.Count];
            for (var i = 0; i < source.Count; i++) result[i] = source[i];
            return result;
        }
#endif
    }
}
