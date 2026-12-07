using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using YC.Domain.Cards;
using YC.Domain.Items;
using YC.Domain.State;
using YC.Infrastructure.Lua;
using YC.Presentation.Workflows;

namespace YC.Tests.EditMode
{
    public sealed class PlayerDetailEntryTests
    {
        private IReadOnlyList<PlayerDetailDisplayDefinition> definitions;
        private GameStateView view;
        private static ExternalContentDefinition ReadDefinition(string path)
        {
            var json = JObject.Parse(File.ReadAllText(path));
            json.Remove("presentation");
            foreach (var ability in (json["abilities"] as JArray ?? new JArray()).OfType<JObject>())
            { ability.Remove("presentation"); (ability["settlement"] as JObject)?.Remove("presentation"); }
            foreach (var source in (json["abilitySources"] as JArray ?? new JArray()).OfType<JObject>())
            foreach (var action in (source.GetValue("actions", StringComparison.OrdinalIgnoreCase) as JArray ?? new JArray()).OfType<JObject>())
                action.Property("presentation", StringComparison.OrdinalIgnoreCase)?.Remove();
            return json.ToObject<ExternalContentDefinition>();
        }
        [SetUp] public void SetUp()
        {
            var installed = ExternalContentPack.Load(Path.Combine(UnityEngine.Application.streamingAssetsPath, "Content/core"));
            // 未登记感染者也读取实际独立定义，不能用虚构卡文替代。
            var sources = installed.Definitions.ToList();
            foreach (var dir in new[] { "character", "award", "contract" })
            foreach (var path in Directory.GetFiles(Path.Combine(installed.RootPath, dir), "*.json"))
            {
                var source = ReadDefinition(path);
                if (!sources.Any(value => value.DefinitionId == source.DefinitionId)) sources.Add(source);
            }
            definitions = PlayerDetailDisplayCatalog.Read(sources);
            view = new GameStateView { ViewerRole = GameStateViewerRole.Player, ViewerPlayerId = 1 };
            view.Players.Add(new PlayerStateView { PlayerId = 1 }); view.Players.Add(new PlayerStateView { PlayerId = 2 });
        }
        private ItemInstanceState Add(string definition, int player, string template = "core.zone.character_persistent")
        {
            var zone = new ZoneInstanceState { ZoneId = template + player, TemplateId = template, OwnerPlayerId = player };
            if (!view.ItemZones.Zones.Any(value => value.Zone.ZoneId == zone.ZoneId)) view.ItemZones.Zones.Add(new ZoneStateView { Zone = zone });
            var item = new ItemInstanceState { ItemId = definition + player, DefinitionId = definition, ZoneId = zone.ZoneId,
                ControllerSubject = ItemSubjectRef.Player(player), OwnerSubject = ItemSubjectRef.Player(player) };
            view.ItemZones.Items.Add(item); return item;
        }
        private void Activate(ItemInstanceState item, string mode = "tactic", PlayerDetailActivation activation = PlayerDetailActivation.Subscription)
        {
            view.PlayerEffects.Add(new PlayerEffectFactView { FactId = item.ItemId + mode, SourceItemId = item.ItemId,
                DefinitionId = item.DefinitionId, DetailPlayerId = item.ControllerSubject.PlayerId, AbilityId = item.DefinitionId + "." + mode, Activation = activation });
        }
        [Test] public void VisiblePublicItemsAndInactiveCardsDoNotBecomePlayerEffects()
        {
            Add("operator.mudrock", 1); Add("infected.character.amiya", 1, "core.zone.character_covered");
            Add("infected.award.permanent_support", 1, "core.zone.reward_pool");
            Add("infected.component.company_marker", 1, "core.zone.reward_pool");
            Assert.That(PlayerDetailEntryProjector.Project(view, definitions), Is.Empty);
        }
        [Test] public void HeldRewardsUseActualHolderAndLifecycleRegardlessOfDisplayName()
        {
            Add("infected.award.permanent_support", 2, "core.zone.player_rewards");
            Add("infected.award.enterprise_special", 1, "core.zone.player_rewards");
            Add("infected.award.roads", 1, "core.zone.player_rewards");
            Add("infected.award.score", 1, "core.zone.player_rewards");
            Add("infected.contract.lifetime_security", 1, "core.zone.player_rewards");
            var entries = PlayerDetailEntryProjector.Project(view, definitions);
            Assert.That(entries.Count, Is.EqualTo(2));
            Assert.That(entries.Single(entry => entry.SourceItemId.Contains("permanent_support")).DetailPlayerId, Is.EqualTo(2));
            Assert.That(entries.Single(entry => entry.SourceItemId.Contains("lifetime_security")).DetailPlayerId, Is.EqualTo(1));
        }
        [Test] public void OptionsDoNotDuplicateActiveModesAndTextComesVerbatimFromContent()
        {
            var item = Add("infected.character.amiya", 1); Activate(item);
            var before = PlayerDetailEntryProjector.Project(view, definitions).Single();
            view.CharacterSettlementOptions.Add(new CharacterSettlementOption { SourceItemId = item.ItemId, OptionId = "changing-option" });
            var after = PlayerDetailEntryProjector.Project(view, definitions).Single();
            Assert.That(after.EntryId, Is.EqualTo(before.EntryId));
            Assert.That(after.EffectText, Is.EqualTo(definitions.Single(value => value.DefinitionId == item.DefinitionId).EffectText));
            Assert.That(after.DisplayName, Is.EqualTo("阿米娅"));
        }
        [Test] public void TwoEffectiveAbilitiesOnOneCardRemainSeparateAndDelayedEffectCanOutliveCard()
        {
            var item = Add("infected.character.muelsyse", 1); Activate(item); Activate(item, "strategy", PlayerDetailActivation.Delayed);
            var entries = PlayerDetailEntryProjector.Project(view, definitions);
            Assert.That(entries.Count, Is.EqualTo(2)); Assert.That(entries.Select(value => value.EntryId), Is.Unique);
            view.PlayerEffects.RemoveAll(value => value.Activation == PlayerDetailActivation.Subscription);
            item.ZoneId = "discard";
            Assert.That(PlayerDetailEntryProjector.Project(view, definitions).Single().AbilityId, Does.EndWith("strategy"));
            view.PlayerEffects.Clear(); Assert.That(PlayerDetailEntryProjector.Project(view, definitions), Is.Empty);
        }
        [Test] public void StorageMergesIntoCarrierAndForeignMarkersDoNotChangeDetailOwner()
        {
            var item = Add("infected.character.swire", 1); Activate(item);
            var zone = new ZoneInstanceState { ZoneId = "storage", ParentKind = ZoneParentKind.Item, ParentId = item.ItemId,
                TemplateId = "core.zone.card_cube_storage", LocalZoneId = "markers" };
            view.ItemZones.Zones.Add(new ZoneStateView { Zone = zone });
            view.ItemZones.Items.Add(new ItemInstanceState { ItemId = "other-player-marker", ZoneId = zone.ZoneId, OwnerSubject = ItemSubjectRef.Player(2) });
            var entry = PlayerDetailEntryProjector.Project(view, definitions).Single();
            Assert.That(entry.DetailPlayerId, Is.EqualTo(1)); Assert.That(entry.StorageZoneIds, Is.EqualTo(new[] { "storage" }));
            Assert.That(view.ItemZones.Items.Last().OwnerSubject.PlayerId, Is.EqualTo(2));
            view.ItemZones.Items.RemoveAt(view.ItemZones.Items.Count - 1);
            Assert.That(PlayerDetailEntryProjector.Project(view, definitions).Single().StorageZoneIds, Has.Count.EqualTo(1), "空区是否失效由Host事实决定。");
            view.PlayerEffects.Clear(); Assert.That(PlayerDetailEntryProjector.Project(view, definitions), Is.Empty);
        }
        [Test] public void HiddenSourceCannotLeakThroughEffectFactsOrNetworkRoundtrip()
        {
            var item = Add("infected.character.amiya", 2); Activate(item);
            view.ItemZones.Items.Clear();
            var received = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(view));
            Assert.That(PlayerDetailEntryProjector.Project(received, definitions), Is.Empty);
        }
        [Test] public void EveryPersistentOrDeferredOfficialCharacterHasCompleteDisplayMetadata()
        {
            var folder = Path.Combine(UnityEngine.Application.streamingAssetsPath, "Content/core/character");
            foreach (var file in Directory.GetFiles(folder, "*.json"))
            {
                var source = ReadDefinition(file);
                foreach (var ability in source.Abilities.Where(value => value.SkillType == "persistent" || !string.IsNullOrEmpty(value.CleanupScript)))
                    Assert.That(definitions.Any(value => value.DefinitionId == source.DefinitionId && value.AbilityId == ability.AbilityId && !string.IsNullOrWhiteSpace(value.EffectText)), Is.True, ability.AbilityId);
            }
        }
    }

    public sealed class ClosureStoredCardDetailUiTests
    {
        [Test]
        public void PersistentDetailWithStoredCardsOpensBrowserWithCarrierAndStoredCards()
        {
            var basePack = ExternalContentPack.Load(Path.Combine(UnityEngine.Application.streamingAssetsPath, "Content/core"));
            var activePack = basePack.CreateActiveSnapshot(new YC.Domain.Rules.GameRuleConfiguration
            {
                RuleModeId = "entrepreneur",
                PlayerCount = 3,
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" }
            });
            var definitions = PlayerDetailDisplayCatalog.Read(activePack.ActiveDefinitions);
            var view = new GameStateView { ViewerRole = GameStateViewerRole.Player, ViewerPlayerId = 1 };
            view.Players.Add(new PlayerStateView { PlayerId = 1 });
            view.Players.Add(new PlayerStateView { PlayerId = 2 });

            ItemInstanceState Add(string definition, int player, string template = "core.zone.character_persistent")
            {
                var zone = new ZoneInstanceState { ZoneId = template + player, TemplateId = template, OwnerPlayerId = player };
                if (!view.ItemZones.Zones.Any(value => value.Zone.ZoneId == zone.ZoneId)) view.ItemZones.Zones.Add(new ZoneStateView { Zone = zone });
                var item = new ItemInstanceState { ItemId = definition + player, DefinitionId = definition, ZoneId = zone.ZoneId,
                    ControllerSubject = ItemSubjectRef.Player(player), OwnerSubject = ItemSubjectRef.Player(player) };
                view.ItemZones.Items.Add(item);
                return item;
            }
            void Activate(ItemInstanceState item, string mode = "tactic", PlayerDetailActivation activation = PlayerDetailActivation.Subscription) =>
                view.PlayerEffects.Add(new PlayerEffectFactView { FactId = item.ItemId + mode, SourceItemId = item.ItemId,
                    DefinitionId = item.DefinitionId, DetailPlayerId = item.ControllerSubject.PlayerId,
                    AbilityId = item.DefinitionId + "." + mode, Activation = activation });

            var closure = Add("operator.closure", 1);
            Activate(closure);
            var ordersZone = new ZoneInstanceState { ZoneId = "closure-orders-zone", LocalZoneId = "orders",
                ParentKind = ZoneParentKind.Item, ParentId = closure.ItemId, TemplateId = "core.zone.card_facility_storage", OwnerPlayerId = 1 };
            view.ItemZones.Zones.Add(new ZoneStateView { Zone = ordersZone });
            var fac1 = new ItemInstanceState { ItemId = "closure-fac-1", DefinitionId = "building_029", TypeId = "core.facility_card",
                PhysicalKind = ItemPhysicalKind.Card, ZoneId = ordersZone.ZoneId, ControllerSubject = ItemSubjectRef.Player(1), OwnerSubject = ItemSubjectRef.Player(1) };
            var fac2 = new ItemInstanceState { ItemId = "closure-fac-2", DefinitionId = "building_030", TypeId = "core.facility_card",
                PhysicalKind = ItemPhysicalKind.Card, ZoneId = ordersZone.ZoneId, ControllerSubject = ItemSubjectRef.Player(1), OwnerSubject = ItemSubjectRef.Player(1) };
            view.ItemZones.Items.Add(fac1);
            view.ItemZones.Items.Add(fac2);

            var dorothy = Add("operator.dorothy", 1);
            Activate(dorothy);
            var markersZone = new ZoneInstanceState { ZoneId = "dorothy-markers-zone", LocalZoneId = "markers",
                ParentKind = ZoneParentKind.Item, ParentId = dorothy.ItemId, TemplateId = "core.zone.card_cube_storage", OwnerPlayerId = 1 };
            view.ItemZones.Zones.Add(new ZoneStateView { Zone = markersZone });
            view.ItemZones.Items.Add(new ItemInstanceState { ItemId = "dorothy-cube-1", DefinitionId = "core.player_marker", TypeId = "core.player_marker",
                PhysicalKind = ItemPhysicalKind.Cube, ZoneId = markersZone.ZoneId, OwnerSubject = ItemSubjectRef.Player(1) });

            var blueprintOwner = Add("entrepreneur.ability.M13", 1, "core.zone.entrepreneur_active");
            view.PlayerEffects.Add(new PlayerEffectFactView { FactId = "m13-blueprints", SourceItemId = blueprintOwner.ItemId,
                DefinitionId = "entrepreneur.ability.M13", DetailPlayerId = 1, AbilityId = "entrepreneur.M13.blueprint_source", Activation = PlayerDetailActivation.Held });
            var blueprintZone = new ZoneInstanceState { ZoneId = "m13-blueprints-zone", LocalZoneId = "blueprints",
                ParentKind = ZoneParentKind.Item, ParentId = blueprintOwner.ItemId, TemplateId = "core.zone.card_facility_storage", OwnerPlayerId = 1 };
            view.ItemZones.Zones.Add(new ZoneStateView { Zone = blueprintZone });
            var blueprintCard = new ItemInstanceState { ItemId = "m13-fac-1", DefinitionId = "building_031", TypeId = "core.facility_card",
                PhysicalKind = ItemPhysicalKind.Card, ZoneId = blueprintZone.ZoneId, ControllerSubject = ItemSubjectRef.Player(1), OwnerSubject = ItemSubjectRef.Player(1) };
            view.ItemZones.Items.Add(blueprintCard);
            view.HasAbilityActionCatalog = true;

            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
            Type Runtime(string name) => Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);
            object Read(object target, string name) => target.GetType().GetField(name, flags)?.GetValue(target) ?? target.GetType().GetProperty(name, flags)?.GetValue(target);
            object Call(object target, string name, params object[] args) => target.GetType().GetMethods(flags)
                .Single(m => m.Name == name && m.GetParameters().Length == args.Length).Invoke(target, args);

            var runtimeType = Runtime("ExternalContentRuntime");
            var packField = runtimeType.GetField("pack", flags);
            var spritesField = runtimeType.GetField("sprites", flags);
            var previousPack = packField.GetValue(null);
            var sprites = (Dictionary<string, UnityEngine.Sprite>)spritesField.GetValue(null);
            var dummyTex = new UnityEngine.Texture2D(2, 2);
            dummyTex.hideFlags = UnityEngine.HideFlags.HideAndDontSave;
            var dummySprite = UnityEngine.Sprite.Create(dummyTex, new UnityEngine.Rect(0, 0, 2, 2), new UnityEngine.Vector2(0.5f, 0.5f));
            dummySprite.hideFlags = UnityEngine.HideFlags.HideAndDontSave;
            var seededKeys = new[] { "slice:operator.closure.front", "slice:operator.dorothy.front", "slice:facility_030", "slice:facility_031", "slice:facility_032" };
            var priorSprites = seededKeys.ToDictionary(k => k, k => sprites.TryGetValue(k, out var existing) ? existing : null);

            var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>("Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab");
            Assert.That(prefab, Is.Not.Null);
            var root = new UnityEngine.GameObject("ClosureDetailUiTestRoot", typeof(UnityEngine.RectTransform));
            root.SetActive(false);
            var hud = UnityEngine.Object.Instantiate(prefab, root.transform, false);
            var cityController = hud.GetComponentInChildren(Runtime("MobileCityInteractionController"), true);
            if (cityController != null) UnityEngine.Object.DestroyImmediate(cityController);
            root.SetActive(true);
            object frame = null, expansion = null;
            try
            {
                packField.SetValue(null, activePack);
                foreach (var k in seededKeys) sprites[k] = dummySprite;

                var hudView = hud.GetComponent(Runtime("GameplayInteractionHudView"));
                frame = Read(hudView, "Frame");
                Call(frame, "Awake");
                var textCatalog = Call(activePack.Presentation, "WithContentHash", "closure-detail-test");
                Call(frame, "ConfigureGameplayPresentation", textCatalog, new Dictionary<string, string>());

                var currentView = view;
                expansion = hud.GetComponent(Runtime("GameplayExpansionUi"));
                expansion.GetType().GetProperty("DetailDefinitions", flags).SetValue(expansion, definitions);
                Call(expansion, "Configure", (Func<GameStateView>)(() => currentView), (Func<int>)(() => 1),
                    new YC.Domain.Enterprises.EnterpriseDefinitions(), new Dictionary<string, CharacterModeContract>(), (Action<YC.Domain.Commands.GameCommand>)(_ => { }));

                var entries = (IReadOnlyList<PlayerDetailEntry>)Read(expansion, "DetailEntries");
                var closureEntry = entries.Single(e => e.SourceItemId == closure.ItemId);
                Assert.That(closureEntry.EntryKind, Is.EqualTo(PlayerDetailEntryKind.Effect));
                Call(expansion, "InspectDetail", closureEntry);

                var storageBrowser = Read(expansion, "storageBrowser");
                Assert.That(storageBrowser, Is.Not.Null);
                Assert.That((bool)Read(storageBrowser, "IsShowing"), Is.True);
                Assert.That((IReadOnlyList<string>)Read(expansion, "InspectedItemIds"),
                    Is.EqualTo(new[] { closure.ItemId, fac1.ItemId, fac2.ItemId }));

                // 切换快照后刷新应关闭浏览器并清空查看 ID
                var nextView = JsonConvert.DeserializeObject<GameStateView>(JsonConvert.SerializeObject(view));
                nextView.StateRevision = 2;
                currentView = nextView;
                Call(expansion, "Refresh");
                Assert.That((bool)Read(storageBrowser, "IsShowing"), Is.False);
                Assert.That((IReadOnlyList<string>)Read(expansion, "InspectedItemIds"), Is.Empty);

                // StorageArea 类型条目仍只展示仓储区内的卡牌，不前置载体卡
                currentView = view;
                var nextEntries = (IReadOnlyList<PlayerDetailEntry>)Read(expansion, "DetailEntries");
                var storageEntry = nextEntries.Single(e => e.SourceItemId == blueprintOwner.ItemId && e.EntryKind == PlayerDetailEntryKind.StorageArea);
                Call(expansion, "InspectDetail", storageEntry);
                Assert.That((bool)Read(storageBrowser, "IsShowing"), Is.True);
                Assert.That((IReadOnlyList<string>)Read(expansion, "InspectedItemIds"), Is.EqualTo(new[] { blueprintCard.ItemId }));

                // 仅存 Cube 标记的多萝西不打开 storageBrowser，改为打开单卡 CardViewer
                var dorothyEntry = nextEntries.Single(e => e.SourceItemId == dorothy.ItemId);
                Call(expansion, "InspectDetail", dorothyEntry);
                var cardViewer = Read(expansion, "cardViewer");
                Assert.That(cardViewer, Is.Not.Null);
                Assert.That((bool)Read(cardViewer, "IsShowing"), Is.True);
                Assert.That((IReadOnlyList<string>)Read(expansion, "InspectedItemIds"), Is.EqualTo(new[] { dorothy.ItemId }));
            }
            finally
            {
                foreach (var pair in priorSprites)
                {
                    if (pair.Value == null) sprites.Remove(pair.Key);
                    else sprites[pair.Key] = pair.Value;
                }
                UnityEngine.Object.DestroyImmediate(dummySprite);
                UnityEngine.Object.DestroyImmediate(dummyTex);
                packField.SetValue(null, previousPack);
                if (frame != null) Call(frame, "OnDestroy");
                if (expansion != null)
                {
                    var cvField = expansion.GetType().GetField("cardViewer", flags);
                    if (cvField?.GetValue(expansion) is UnityEngine.Component cv && cv != null)
                    {
                        UnityEngine.Object.DestroyImmediate(cv.gameObject);
                        cvField.SetValue(expansion, null);
                    }
                    Call(expansion, "OnDestroy");
                }
                UnityEngine.Object.DestroyImmediate(root);
            }
        }
    }
}
