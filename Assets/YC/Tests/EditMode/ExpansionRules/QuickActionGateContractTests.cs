using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using YC.Domain.Cards;
using YC.Domain.Effects;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Infrastructure.Lua;

namespace YC.Tests.EditMode.ExpansionRules
{
    public sealed class QuickActionGateContractTests
    {
        private static Type PresentationType(string name) =>
            Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);

        private static Sprite ResolveGateSprite(GameStateView view, AbilityActionOption option)
        {
            var controllerType = PresentationType("MobileCityInteractionController");
            var method = controllerType.GetMethod("ResolveQuickActionGateSprite",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.That(method, Is.Not.Null);
            return (Sprite)method.Invoke(null, new object[] { null, view, option });
        }

        private static void BindGameplayPack(ExternalContentPack pack)
        {
            var runtimeType = PresentationType("ExternalContentRuntime");
            runtimeType.GetMethod("BindGameplayPack", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { pack });
        }

        private static void ReleaseGameplayPack()
        {
            var runtimeType = PresentationType("ExternalContentRuntime");
            runtimeType.GetMethod("ReleaseUnloadedGameplayArtwork", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, null);
        }

        [Test]
        public void CoreQuickActionsDistinguishCharacterModeViewerAndResolveDefaultGrantingCards()
        {
            using var f = new PaulContentTestFixture(primaryEntrepreneur: "entrepreneur.ability.A01", setupOnly: true,
                secondaryEntrepreneur: "entrepreneur.ability.D09");
            BindGameplayPack(f.Pack);
            try
            {
                f.Choose(1, "A09");
                var actions = f.Registry.QueryActions(f.State, 1);
                var quickA09 = actions.Single(a => a.ActionId == "entrepreneur.A09.tactic.quick");
                Assert.That(quickA09.EntryKind, Is.EqualTo("quick"));
                Assert.That(quickA09.UsesCharacterModeViewer, Is.False);
                var visible = GameStateViewProjector.Project(f.State, GameStateViewer.Player(1), null, actions, f.Registry);
                var spriteA09 = ResolveGateSprite(visible, quickA09);
                Assert.That(spriteA09, Is.Not.Null);
                Assert.That(spriteA09.name, Does.Contain("A09"));

                var awardDef = f.Pack.Definitions.Single(d => d.DefinitionId == "infected.award.enterprise_special");
                var awardAction = awardDef.AbilitySources.SelectMany(s => s.Actions).Single(a => a.EntryKind == "quick");
                var awardOption = new AbilityActionOption
                {
                    ActionId = awardAction.ActionId,
                    EntryKind = "quick",
                    UsesCharacterModeViewer = false,
                    SourceRef = new AbilitySourceRef
                    {
                        DefinitionId = "infected.award.enterprise_special",
                        ItemId = "award-instance",
                        ActiveFaceId = ""
                    }
                };
                var awardSprite = ResolveGateSprite(visible, awardOption);
                Assert.That(awardSprite, Is.Not.Null);
                Assert.That(awardSprite.name, Does.Contain("infected_award_enterprise_special"));
            }
            finally
            {
                ReleaseGameplayPack();
            }
        }

        [Test]
        public void ManualDiyCardBindingsProjectAndResolveForDefinitionFaceAndArtworkPath()
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            try
            {
                string baseline = artifacts.CopyContent(
                    Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core"),
                    "快速行动门禁手动绑定基线");
                var sourceJson = JObject.Parse(File.ReadAllText(Path.Combine(baseline, "character/texas.json")));
                var actions = new JArray(
                    new JObject
                    {
                        ["actionId"] = "diy.quick.bind_def",
                        ["entryKind"] = "quick",
                        ["bodyHandlerRef"] = "diy.quick.noop",
                        ["presentationRef"] = "texas",
                        ["cardDefinitionId"] = "infected.award.enterprise_special"
                    },
                    new JObject
                    {
                        ["actionId"] = "diy.quick.bind_face",
                        ["entryKind"] = "quick",
                        ["bodyHandlerRef"] = "diy.quick.noop",
                        ["presentationRef"] = "texas",
                        ["cardDefinitionId"] = "entrepreneur.round.A.1",
                        ["cardFaceId"] = "A08"
                    },
                    new JObject
                    {
                        ["actionId"] = "diy.quick.bind_artwork",
                        ["entryKind"] = "quick",
                        ["bodyHandlerRef"] = "diy.quick.noop",
                        ["presentationRef"] = "texas",
                        ["cardArtwork"] = "artwork/entrepreneurs/A09.jpg"
                    });
                ((JArray)sourceJson["abilitySources"]).Add(new JObject
                {
                    ["protocolVersion"] = 1,
                    ["abilityId"] = "diy.quick.gate_bindings",
                    ["kind"] = "quick",
                    ["handlerRef"] = "diy.quick.noop",
                    ["declarationVersion"] = "1.0.0",
                    ["authorizationPolicy"] = "character_covered",
                    ["effectiveZones"] = new JArray("core.zone.character_covered"),
                    ["presentationRef"] = "texas",
                    ["actions"] = actions
                });
                sourceJson["abilityHandlers"] = new JArray(new JObject
                {
                    ["handlerId"] = "diy.quick.noop",
                    ["script"] = "lua/diy.quick.noop.lua",
                    ["version"] = "1.0.0"
                });
                string input = artifacts.CopyContent(baseline, "快速行动门禁手动绑定输入", new Dictionary<string, string>
                {
                    ["character/texas.json"] = sourceJson.ToString(),
                    ["lua/diy.quick.noop.lua"] = "return function(ctx) return {} end"
                });
                var pack = ExternalContentPack.Load(input);
                BindGameplayPack(pack);
                try
                {
                    var configuration = new GameRuleConfiguration
                    {
                        MapId = "map-three-players",
                        PlayerCount = 2,
                        EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" }
                    };
                    var catalog = ActiveContentCatalogBuilder.Build(pack, configuration);
                    configuration.ContentPackHash = catalog.ContentPackHash;
                    var registry = new EffectRegistry();
                    ResourceEffectExecutor.Register(registry);
                    GenericLuaEffectExecutor.Register(registry);
                    catalog.Register(registry);
                    CharacterCoverEffectExecutor.Register(registry);

                    var map = StaticMapDefinitions.Resolve(configuration.MapId);
                    var initial = new GameState
                    {
                        GameId = "quick-gate-" + Guid.NewGuid().ToString("N"),
                        ContentPackHash = catalog.ContentPackHash,
                        MapId = map.MapId,
                        ContentDefinitions = catalog.ContentDefinitions,
                        RuleConfiguration = configuration,
                        Players = new List<PlayerState>
                        {
                            new PlayerState { PlayerId = 1, Name = "甲" },
                            new PlayerState { PlayerId = 2, Name = "乙" }
                        }
                    };
                    var state = new ItemZoneStateFactory().CreateForSetup(initial, map, new[]
                    {
                        new ItemRecipeEntry
                        {
                            EntryId = "character",
                            DefinitionId = "texas",
                            TypeId = "core.basic_character_card",
                            Quantity = 1,
                            PerPlayer = true,
                            InitialZoneRole = "hand"
                        }
                    });
                    state.Round = 1; state.ActionRound = 1; state.Phase = GamePhase.CharacterCover;
                    state.CurrentPlayerId = 1; state.StartPlayerId = 1;
                    var engine = new EffectTreeExecutor(state, registry);
                    engine.CreateRoot(EffectSpec.Create(CharacterCoverEffectExecutor.EffectTypeId, playerId: 1));
                    Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
                    var request = state.EffectRuntime.InteractionRequests.Single(r => r.Status == "open");
                    string card = state.ItemZones.Items.Single(i => i.DefinitionId == "texas" && i.ControllerSubject.PlayerId == 1).ItemId;
                    Assert.That(engine.TrySubmitInteraction(request.GetStableInteractionId(), 1, request.StateRevision,
                        NormalizedValue.CreateString(card), out var reason), Is.True, reason);
                    Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
                    state.Phase = GamePhase.ActionRound1;

                    var queried = registry.QueryActions(state, 1);
                    var visible = GameStateViewProjector.Project(state, GameStateViewer.Player(1), null, queried, registry);

                    var role = visible.AbilityActions.Single(o => o.ActionId == "texas.use");
                    Assert.That(role.UsesCharacterModeViewer, Is.True);

                    var byDef = visible.AbilityActions.Single(o => o.ActionId == "diy.quick.bind_def");
                    Assert.That(byDef.UsesCharacterModeViewer, Is.False);
                    Assert.That(byDef.CardDefinitionId, Is.EqualTo("infected.award.enterprise_special"));
                    var byDefSprite = ResolveGateSprite(visible, byDef);
                    Assert.That(byDefSprite, Is.Not.Null);
                    Assert.That(byDefSprite.name, Does.Contain("infected_award_enterprise_special"));

                    var byFace = visible.AbilityActions.Single(o => o.ActionId == "diy.quick.bind_face");
                    Assert.That(byFace.UsesCharacterModeViewer, Is.False);
                    Assert.That(byFace.CardDefinitionId, Is.EqualTo("entrepreneur.round.A.1"));
                    Assert.That(byFace.CardFaceId, Is.EqualTo("A08"));
                    var byFaceSprite = ResolveGateSprite(visible, byFace);
                    Assert.That(byFaceSprite, Is.Not.Null);
                    Assert.That(byFaceSprite.name, Does.Contain("A08"));

                    var byArtwork = visible.AbilityActions.Single(o => o.ActionId == "diy.quick.bind_artwork");
                    Assert.That(byArtwork.UsesCharacterModeViewer, Is.False);
                    Assert.That(byArtwork.CardArtwork, Is.EqualTo("artwork/entrepreneurs/A09.jpg"));
                    var byArtworkSprite = ResolveGateSprite(visible, byArtwork);
                    Assert.That(byArtworkSprite, Is.Not.Null);
                    Assert.That(byArtworkSprite.name, Does.Contain("A09"));
                }
                finally
                {
                    ReleaseGameplayPack();
                }
            }
            finally
            {
                artifacts.Finish();
            }
        }

        [Test]
        public void InvalidManualCardBindingsAreRejectedAtLoadTime()
        {
            var artifacts = IsolatedTestArtifacts.BeginCase();
            try
            {
                string baseline = artifacts.CopyContent(
                    Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core"),
                    "快速行动门禁非法绑定基线");

                void ExpectFailure(string caseName, JObject actionFields, string expectedMessageFragment)
                {
                    var sourceJson = JObject.Parse(File.ReadAllText(Path.Combine(baseline, "character/texas.json")));
                    var action = new JObject
                    {
                        ["actionId"] = "diy.quick.invalid",
                        ["entryKind"] = "quick",
                        ["bodyHandlerRef"] = "diy.quick.noop",
                        ["presentationRef"] = "texas"
                    };
                    foreach (var prop in actionFields.Properties()) action[prop.Name] = prop.Value.DeepClone();
                    ((JArray)sourceJson["abilitySources"]).Add(new JObject
                    {
                        ["protocolVersion"] = 1,
                        ["abilityId"] = "diy.quick.invalid_source",
                        ["kind"] = "quick",
                        ["handlerRef"] = "diy.quick.noop",
                        ["declarationVersion"] = "1.0.0",
                        ["authorizationPolicy"] = "character_covered",
                        ["effectiveZones"] = new JArray("core.zone.character_covered"),
                        ["presentationRef"] = "texas",
                        ["actions"] = new JArray(action)
                    });
                    sourceJson["abilityHandlers"] = new JArray(new JObject
                    {
                        ["handlerId"] = "diy.quick.noop",
                        ["script"] = "lua/diy.quick.noop.lua",
                        ["version"] = "1.0.0"
                    });
                    string input = artifacts.CopyContent(baseline, caseName, new Dictionary<string, string>
                    {
                        ["character/texas.json"] = sourceJson.ToString(),
                        ["lua/diy.quick.noop.lua"] = "return function(ctx) return {} end"
                    });
                    var error = Assert.Throws<InvalidDataException>(() => ExternalContentPack.Load(input));
                    Assert.That(error.Message, Does.Contain(expectedMessageFragment));
                }

                ExpectFailure("冲突绑定", new JObject
                {
                    ["cardDefinitionId"] = "infected.award.enterprise_special",
                    ["cardArtwork"] = "artwork/entrepreneurs/A09.jpg"
                }, "ability_action_card_binding_conflict");

                ExpectFailure("不存在定义", new JObject
                {
                    ["cardDefinitionId"] = "nonexistent.card.definition"
                }, "ability_action_card_binding_invalid");

                ExpectFailure("不存在卡面", new JObject
                {
                    ["cardDefinitionId"] = "entrepreneur.round.A.1",
                    ["cardFaceId"] = "MISSING_FACE"
                }, "ability_action_card_binding_invalid");
            }
            finally
            {
                artifacts.Finish();
            }
        }

        [Test]
        public void BoundEnterpriseBoardSpriteOpensInQuickActionGateViewer()
        {
            var pack = ExternalContentPack.Current;
            BindGameplayPack(pack);
            GameObject root = null;
            try
            {
                var option = new AbilityActionOption
                {
                    OptionId = "opt-enterprise-bound",
                    ActionId = "diy.quick.bound_enterprise",
                    EntryKind = "quick",
                    Enabled = true,
                    UsesCharacterModeViewer = false,
                    CardDefinitionId = "enterprise.blacksteel",
                    SourceRef = new AbilitySourceRef { DefinitionId = "infected.award.enterprise_special", ItemId = "award-1" }
                };
                var sprite = ResolveGateSprite(new GameStateView(), option);
                Assert.That(sprite, Is.Not.Null);
                Assert.That(sprite.name, Is.EqualTo("enterprise.blacksteel.front"));

                root = new GameObject("快速行动门禁查看器验证", typeof(RectTransform), typeof(Canvas));
                root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                ((RectTransform)root.transform).sizeDelta = new Vector2(1920, 912);
                var prefab = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(
                    "Assets/YC/Presentation/Prefabs/Gameplay/Dialogs/CardViewer.prefab");
                var viewer = UnityEngine.Object.Instantiate(prefab, root.transform).GetComponent(PresentationType("CardViewer"));
                viewer.GetType().GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(viewer, null);

                int confirmed = 0;
                viewer.GetType().GetMethod("OpenQuickAction").Invoke(viewer, new object[]
                {
                    option.CardDefinitionId,
                    sprite,
                    (Func<bool>)(() => true),
                    (Action)(() => confirmed++),
                    null
                });
                Assert.That(viewer.GetType().GetProperty("DisplayedSprite").GetValue(viewer), Is.SameAs(sprite));
                var confirmBtn = (UnityEngine.UI.Button)viewer.GetType().GetProperty("ConfirmQuickActionButton").GetValue(viewer);
                var cancelBtn = (UnityEngine.UI.Button)viewer.GetType().GetProperty("CancelButton").GetValue(viewer);
                var plotBtn = (UnityEngine.UI.Button)viewer.GetType().GetProperty("PlotButton").GetValue(viewer);
                Assert.That(plotBtn.gameObject.activeInHierarchy, Is.False);
                Assert.That(confirmBtn.GetComponentInChildren<UnityEngine.UI.Text>(true).text, Is.EqualTo("确认使用"));
                Assert.That(cancelBtn.GetComponentInChildren<UnityEngine.UI.Text>(true).text, Is.EqualTo("放弃"));
                confirmBtn.onClick.Invoke();
                Assert.That(confirmed, Is.EqualTo(1));
                Assert.That((bool)viewer.GetType().GetProperty("IsShowing").GetValue(viewer), Is.False);
            }
            finally
            {
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                ReleaseGameplayPack();
            }
        }
    }
}
