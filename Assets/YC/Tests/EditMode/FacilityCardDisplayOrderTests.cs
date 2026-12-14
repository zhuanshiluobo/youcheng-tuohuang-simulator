using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using YC.Application.Gameplay;
using YC.Domain.Commands;
using YC.Domain.Facilities;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Presentation;
using YC.Presentation.Workflows;

namespace YC.Tests.EditMode
{
    public sealed class FacilityCardDisplayOrderTests
    {
        private static GameState CreateFacilityState(
            out ZoneInstanceState[] supplySlots,
            out ZoneInstanceState closureOrders,
            out ZoneInstanceState martinBlueprints,
            out ZoneInstanceState playerSupply,
            out ZoneInstanceState deckZone,
            out ZoneInstanceState reserveZone)
        {
            var state = new GameState
            {
                GameId = "facility-display-order-test",
                EntitySchemaVersion = GameProtocolVersions.Entity,
                ContentDefinitions = new GameContentDefinitions
                {
                    Facilities = new List<FacilityCardDefinition>
                    {
                        new FacilityCardDefinition { FacilityId = "fac_rainbow_1", ManifestId = "fac_rainbow_1", Name = "彩一", Color = "rainbow", GoldVoucherCost = 30 },
                        new FacilityCardDefinition { FacilityId = "fac_blue_1", ManifestId = "fac_blue_1", Name = "蓝一", Color = "blue", GoldVoucherCost = 16 },
                        new FacilityCardDefinition { FacilityId = "fac_blue_2", ManifestId = "fac_blue_2", Name = "蓝二", Color = "blue", GoldVoucherCost = 12 },
                        new FacilityCardDefinition { FacilityId = "fac_yellow_1", ManifestId = "fac_yellow_1", Name = "黄一", Color = "yellow", GoldVoucherCost = 20 },
                        new FacilityCardDefinition { FacilityId = "fac_yellow_2", ManifestId = "fac_yellow_2", Name = "黄二", Color = "yellow", GoldVoucherCost = 10 },
                        new FacilityCardDefinition { FacilityId = "fac_red_1", ManifestId = "fac_red_1", Name = "红一", Color = "red", GoldVoucherCost = 18 },
                        new FacilityCardDefinition { FacilityId = "fac_red_2", ManifestId = "fac_red_2", Name = "红二", Color = "red", GoldVoucherCost = 9 }
                    }
                },
                ItemZones = new ItemZoneRuntimeState()
            };

            supplySlots = new ZoneInstanceState[FacilitySupplyService.SupplySize];
            for (var i = 0; i < supplySlots.Length; i++)
            {
                supplySlots[i] = new ZoneInstanceState
                {
                    ZoneId = "zone.supply." + i,
                    TemplateId = FacilityLayerQuery.SupplyTemplate,
                    LocalZoneId = "facility_supply_" + i,
                    VisibilityPolicyId = ItemZoneVisibility.Public
                };
                state.ItemZones.Zones.Add(supplySlots[i]);
                state.ItemZones.Orders.Add(new ZoneOrderState { ZoneId = supplySlots[i].ZoneId });
            }

            var persistentZone = new ZoneInstanceState
            {
                ZoneId = "zone.persistent.p1",
                TemplateId = "core.zone.character_persistent",
                LocalZoneId = "persistent",
                OwnerPlayerId = 1,
                VisibilityPolicyId = ItemZoneVisibility.Public
            };
            var entrepreneurZone = new ZoneInstanceState
            {
                ZoneId = "zone.entrepreneur.p1",
                TemplateId = "core.zone.entrepreneur_active",
                LocalZoneId = "entrepreneur_active",
                OwnerPlayerId = 1,
                VisibilityPolicyId = ItemZoneVisibility.Public
            };
            state.ItemZones.Zones.Add(persistentZone);
            state.ItemZones.Zones.Add(entrepreneurZone);

            state.ItemZones.Items.Add(new ItemInstanceState
            {
                ItemId = "carrier.closure",
                DefinitionId = "operator.closure",
                TypeId = "core.operator_card",
                PhysicalKind = ItemPhysicalKind.Card,
                ZoneId = persistentZone.ZoneId,
                OwnerSubject = ItemSubjectRef.Player(1),
                ControllerSubject = ItemSubjectRef.Player(1)
            });
            state.ItemZones.Items.Add(new ItemInstanceState
            {
                ItemId = "carrier.martin",
                DefinitionId = "entrepreneur.ability.M13",
                TypeId = "core.entrepreneur_ability_card",
                PhysicalKind = ItemPhysicalKind.Card,
                ZoneId = entrepreneurZone.ZoneId,
                OwnerSubject = ItemSubjectRef.Player(1),
                ControllerSubject = ItemSubjectRef.Player(1)
            });

            closureOrders = new ZoneInstanceState
            {
                ZoneId = "zone.storage.closure",
                TemplateId = "core.zone.card_facility_storage",
                LocalZoneId = "orders",
                ParentKind = ZoneParentKind.Item,
                ParentId = "carrier.closure",
                OwnerPlayerId = 1,
                VisibilityPolicyId = ItemZoneVisibility.Public
            };
            martinBlueprints = new ZoneInstanceState
            {
                ZoneId = "zone.storage.martin",
                TemplateId = "core.zone.card_facility_storage",
                LocalZoneId = "blueprints",
                ParentKind = ZoneParentKind.Item,
                ParentId = "carrier.martin",
                OwnerPlayerId = 1,
                VisibilityPolicyId = ItemZoneVisibility.Public
            };
            playerSupply = new ZoneInstanceState
            {
                ZoneId = "zone.player_supply.p1",
                TemplateId = "core.zone.player_supply",
                LocalZoneId = "supply",
                OwnerPlayerId = 1,
                VisibilityPolicyId = ItemZoneVisibility.Public
            };
            deckZone = new ZoneInstanceState
            {
                ZoneId = "zone.facility_deck",
                TemplateId = "core.zone.card_deck",
                LocalZoneId = "facility_deck",
                VisibilityPolicyId = ItemZoneVisibility.Hidden
            };
            reserveZone = new ZoneInstanceState
            {
                ZoneId = "zone.box_reserve",
                TemplateId = "core.zone.box_reserve",
                LocalZoneId = "reserve",
                VisibilityPolicyId = ItemZoneVisibility.Hidden
            };
            state.ItemZones.Zones.AddRange(new[] { closureOrders, martinBlueprints, playerSupply, deckZone, reserveZone });
            state.ItemZones.Orders.Add(new ZoneOrderState { ZoneId = deckZone.ZoneId });
            return state;
        }

        private static ItemInstanceState AddFacility(GameState state, string itemId, string definitionId, ZoneInstanceState zone)
        {
            var item = new ItemInstanceState
            {
                ItemId = itemId,
                DefinitionId = definitionId,
                TypeId = "core.facility_card",
                PhysicalKind = ItemPhysicalKind.Card,
                ZoneId = zone.ZoneId
            };
            state.ItemZones.Items.Add(item);
            state.ItemZones.Orders.Find(order => order.ZoneId == zone.ZoneId)?.ItemIds.Add(itemId);
            return item;
        }

        private static ItemZoneStateView ProjectPublicVisible(GameState state)
        {
            var view = new ItemZoneStateView();
            foreach (var zone in state.ItemZones.Zones)
            {
                bool visible = zone.VisibilityPolicyId != ItemZoneVisibility.Hidden;
                view.Zones.Add(new ZoneStateView
                {
                    Zone = GameStateCloneService.DeepClone(zone),
                    IdentitiesVisible = visible,
                    ItemCount = state.ItemZones.Items.Count(i => i.ZoneId == zone.ZoneId)
                });
                if (!visible) continue;
                foreach (var item in state.ItemZones.Items.Where(i => i.ZoneId == zone.ZoneId))
                    view.Items.Add(GameStateCloneService.DeepClone(item));
                var order = state.ItemZones.Orders.Find(o => o.ZoneId == zone.ZoneId);
                if (order != null) view.Orders.Add(GameStateCloneService.DeepClone(order));
            }
            return view;
        }

        private static BuildFacilityOptionQueryResult Option(ItemInstanceState item) =>
            new BuildFacilityOptionQueryResult(
                item.ItemId,
                ValidationResult.Success,
                new List<BuildFacilitySlotOptionResult>(),
                new BuildFacilityPaymentOptionResult("resources", ValidationResult.Success),
                new BuildFacilityPaymentOptionResult("gold", ValidationResult.Success),
                new ResourceSet(),
                item.DefinitionId,
                item.ZoneId);

        [Test]
        public void BuildPageAndCardPickerKeepSupplySlotsFirstAndPlaceNonSupplyBehindInSameOrder()
        {
            var state = CreateFacilityState(out var supply, out var closureOrders, out var martinBlueprints, out _, out _, out _);
            // 故意让非供应区的 ItemId 字典序小于供应区，且供应槽 0..5 的 ItemId 逆序排列。
            var storedBlue = AddFacility(state, "000_stored_blue", "fac_blue_1", closureOrders);
            var storedRed = AddFacility(state, "001_stored_red", "fac_red_1", closureOrders);
            var blueprintYellow = AddFacility(state, "002_martin_yellow", "fac_yellow_1", martinBlueprints);
            var s0 = AddFacility(state, "z9_supply_0", "fac_rainbow_1", supply[0]);
            var s1 = AddFacility(state, "z8_supply_1", "fac_red_2", supply[1]);
            var s2 = AddFacility(state, "z7_supply_2", "fac_blue_2", supply[2]);
            var s3 = AddFacility(state, "z6_supply_3", "fac_yellow_2", supply[3]);
            var s4 = AddFacility(state, "z5_supply_4", "fac_red_1", supply[4]);
            var s5 = AddFacility(state, "z4_supply_5", "fac_blue_1", supply[5]);

            var visible = ProjectPublicVisible(state);
            var scrambledItems = new[] { storedBlue, s5, blueprintYellow, s2, storedRed, s0, s4, s1, s3 };
            var expectedOrder = new[]
            {
                s0.ItemId, s1.ItemId, s2.ItemId, s3.ItemId, s4.ItemId, s5.ItemId,
                storedRed.ItemId, storedBlue.ItemId,
                blueprintYellow.ItemId
            };

            var sortedOptions = FacilityCardDisplayOrder.SortOptions(state, visible, scrambledItems.Select(Option).ToArray());
            Assert.That(sortedOptions.Select(option => option.FacilityId), Is.EqualTo(expectedOrder));

            var request = new InteractionRequestProjection
            {
                VisibleToViewer = true,
                InteractionId = "facility.build.free.mixed",
                InteractionTypeId = "facility.entry.choice",
                AnsweringPlayerId = 1,
                CandidateSetId = "set.mixed",
                CandidateSetVersion = 1,
                StateRevision = 5,
                MinSelections = 1,
                MaxSelections = 1,
                Status = "open",
                CandidateIds = scrambledItems.Select(item => item.ItemId).ToList()
            };
            request.PromptParameters.Properties.Add(new NormalizedValueEntry
            {
                Name = "candidateDefinitionIds",
                Value = NormalizedValue.CreateArray(scrambledItems.Select(item => NormalizedValue.CreateString(item.DefinitionId)).ToList())
            });
            var before = JsonConvert.SerializeObject(request);

            var definitionsById = scrambledItems.ToDictionary(item => item.ItemId, item => item.DefinitionId, StringComparer.Ordinal);
            var displayRequest = FacilityCardDisplayOrder.ForDisplay(state, visible, request, id => definitionsById[id]);

            Assert.That(displayRequest, Is.Not.SameAs(request));
            Assert.That(displayRequest.CandidateIds, Is.EqualTo(expectedOrder));
            Assert.That(displayRequest.CandidateIds, Is.EqualTo(sortedOptions.Select(option => option.FacilityId)),
                "卡牌选择页面与建设页面的设施排序必须完全一致。");
            var reorderedDefinitions = displayRequest.PromptParameters.Properties
                .Single(entry => entry.Name == "candidateDefinitionIds").Value.Items
                .Select(item => item.StringValue).ToArray();
            Assert.That(reorderedDefinitions, Is.EqualTo(expectedOrder.Select(id => definitionsById[id])));
            Assert.That(JsonConvert.SerializeObject(request), Is.EqualTo(before), "只排序显示副本，不得修改权威请求。");
        }

        [Test]
        public void DeckAndMultiNonSupplySourcesSortDeterministicallyByColorAndCatalogWithoutLeakingDeckOrder()
        {
            var state = CreateFacilityState(out var supply, out var closureOrders, out _, out var playerSupply, out var deckZone, out var reserveZone);
            // 隐藏牌堆的真实洗牌顺序为：彩 -> 蓝2 -> 红2 -> 黄1 -> 红1 -> 蓝1
            var deckRainbow = AddFacility(state, "d_1", "fac_rainbow_1", deckZone);
            var deckBlue2 = AddFacility(state, "d_2", "fac_blue_2", deckZone);
            var deckRed2 = AddFacility(state, "d_3", "fac_red_2", deckZone);
            var deckYellow1 = AddFacility(state, "d_4", "fac_yellow_1", deckZone);
            var deckRed1 = AddFacility(state, "d_5", "fac_red_1", deckZone);
            var deckBlue1 = AddFacility(state, "d_6", "fac_blue_1", deckZone);

            var visible = ProjectPublicVisible(state);
            Assert.That(visible.Items.Any(item => item.ZoneId == deckZone.ZoneId), Is.False, "隐藏牌堆实例不得进入公开投影。");

            var deckOptions = new[] { deckRainbow, deckBlue2, deckRed2, deckYellow1, deckRed1, deckBlue1 }.Select(Option).ToArray();
            var sortedDeck = FacilityCardDisplayOrder.SortOptions(state, visible, deckOptions);
            var expectedDeck = new[]
            {
                deckRed1.ItemId, deckRed2.ItemId,
                deckYellow1.ItemId,
                deckBlue1.ItemId, deckBlue2.ItemId,
                deckRainbow.ItemId
            };
            Assert.That(sortedDeck.Select(option => option.FacilityId), Is.EqualTo(expectedDeck),
                "牌堆设施按红->黄->蓝->彩与目录顺序排列，且不暴露隐藏洗牌顺序。");

            // 混合来源验证：供应区 -> 卡牌存储区 -> 玩家供应区 -> 牌堆 -> 储备区。
            var supplyCard = AddFacility(state, "z_supply", "fac_rainbow_1", supply[2]);
            var storedCard = AddFacility(state, "a_stored", "fac_blue_1", closureOrders);
            var playerSupplyCard = AddFacility(state, "a_player_supply", "fac_red_1", playerSupply);
            var reserveCard = AddFacility(state, "a_reserve", "fac_yellow_1", reserveZone);
            visible = ProjectPublicVisible(state);

            var mixed = new[] { reserveCard, deckRed1, playerSupplyCard, storedCard, supplyCard }.Select(Option).ToArray();
            var sortedMixed = FacilityCardDisplayOrder.SortOptions(state, visible, mixed);
            Assert.That(sortedMixed.Select(option => option.FacilityId), Is.EqualTo(new[]
            {
                supplyCard.ItemId,
                storedCard.ItemId,
                playerSupplyCard.ItemId,
                deckRed1.ItemId,
                reserveCard.ItemId
            }));
        }

        [Test]
        public void NonFacilityAndExecutionChoiceRequestsRemainUntouched()
        {
            var state = CreateFacilityState(out var supply, out _, out _, out _, out _, out _);
            var s0 = AddFacility(state, "item_s0", "fac_red_1", supply[0]);
            var s1 = AddFacility(state, "item_s1", "fac_blue_1", supply[1]);
            var visible = ProjectPublicVisible(state);

            var mixedRequest = new InteractionRequestProjection
            {
                VisibleToViewer = true,
                InteractionId = "mixed-with-skip",
                InteractionTypeId = "lua.choice",
                AnsweringPlayerId = 1,
                MinSelections = 1,
                MaxSelections = 1,
                Status = "open",
                CandidateIds = new List<string> { s1.ItemId, "choice.skip", s0.ItemId }
            };
            Assert.That(FacilityCardDisplayOrder.ForDisplay(state, visible, mixedRequest, id => id == s0.ItemId ? s0.DefinitionId : id == s1.ItemId ? s1.DefinitionId : id),
                Is.SameAs(mixedRequest));

            var executeRequest = new InteractionRequestProjection
            {
                VisibleToViewer = true,
                InteractionId = "execute-branch",
                InteractionTypeId = "effect.choice.execute",
                AnswerSchema = "candidate_id",
                AnsweringPlayerId = 1,
                MinSelections = 1,
                MaxSelections = 1,
                Status = "open",
                CandidateIds = new List<string> { s1.ItemId, s0.ItemId }
            };
            Assert.That(FacilityCardDisplayOrder.ForDisplay(state, visible, executeRequest, id => id == s0.ItemId ? s0.DefinitionId : s1.DefinitionId),
                Is.SameAs(executeRequest));
        }

        [Test]
        public void ActualBuildDialogPrefabRendersSupplySlotsOrderedBeforeNonSupplyAndPreservesStacks()
        {
            var state = CreateFacilityState(out var supply, out var closureOrders, out _, out _, out _, out _);
            state.Players.Add(new PlayerState { PlayerId = 1, Resources = new ResourceSet() });
            var stored = AddFacility(state, "000_closure_stored", "fac_red_1", closureOrders);
            var s0Top = AddFacility(state, "z9_supply_0_top", "fac_rainbow_1", supply[0]);
            var s0Under = AddFacility(state, "z9_supply_0_under", "fac_yellow_1", supply[0]);
            var s1 = AddFacility(state, "z5_supply_1", "fac_blue_1", supply[1]);
            var s2 = AddFacility(state, "z1_supply_2", "fac_red_2", supply[2]);

            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/YC/Presentation/Prefabs/Gameplay/Dialogs/FacilityBuildDialog.prefab");
            var catalog = AssetDatabase.LoadAssetAtPath<ScriptableObject>("Assets/YC/Presentation/Content/CardVisualCatalog.asset");
            var hudPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab");
            Assert.That(prefab, Is.Not.Null);
            Assert.That(hudPrefab, Is.Not.Null);

            var hud = UnityEngine.Object.Instantiate(hudPrefab);
            var instance = UnityEngine.Object.Instantiate(prefab);
            try
            {
                var dialogs = hud.GetComponentInChildren(Type.GetType("YC.Presentation.GameplayDialogRegistry, Assembly-CSharp", true), true);
                var visualCatalog = dialogs.GetType().GetProperty("CardVisualCatalog", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(dialogs);
                var copy = dialogs.GetType().GetProperty("EffectDialogLayoutProfile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(dialogs);
                var viewType = Type.GetType("YC.Presentation.FacilityBuildDialogView, Assembly-CSharp", true);
                var view = instance.GetComponent(viewType);
                instance.SetActive(true);

                var scrambledOptions = new[] { stored, s2, s0Top, s1 }.Select(Option).ToArray();
                var model = new BuildFacilityDraftViewModel(
                    BuildFacilityDraftPhase.Selecting,
                    scrambledOptions,
                    null,
                    null,
                    -1,
                    string.Empty,
                    string.Empty,
                    Array.Empty<int>(),
                    _ => { },
                    isSupplySource: false);

                viewType.GetMethod("RefreshSupplyStatus").Invoke(view, new object[] { state, 1, new PublicDeckStateView() });
                viewType.GetMethod("Show").Invoke(view, new object[]
                {
                    model,
                    Array.Empty<FacilityPlacement>(),
                    1,
                    visualCatalog,
                    copy,
                    string.Empty,
                    string.Empty,
                    new Func<bool>(() => true),
                    new Action<string>(_ => { }),
                    new Action<int>(_ => { }),
                    new Action<string>(_ => { }),
                    new Action(() => { }),
                    new Action(() => { }),
                    false
                });

                var candidatesRoot = (RectTransform)viewType.GetField("candidates", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(view);
                var activeSlots = new List<Transform>();
                for (var i = 0; i < candidatesRoot.childCount; i++)
                {
                    var child = candidatesRoot.GetChild(i);
                    if (child.gameObject.activeSelf) activeSlots.Add(child);
                }

                Assert.That(activeSlots.Count, Is.EqualTo(4), "应渲染 3 个供应槽位 + 1 个非供应区槽位。");
                var slotTopIds = activeSlots.Select(slot =>
                {
                    var cardViews = slot.GetComponentsInChildren(Type.GetType("YC.Presentation.FacilityEffectCardView, Assembly-CSharp", true), false);
                    var topCard = cardViews.Last();
                    var button = (Button)topCard.GetType().GetProperty("Button").GetValue(topCard);
                    var automation = button.GetComponents<Component>().Single(c => c.GetType().Name == "PlayerAutomationId");
                    return (string)automation.GetType().GetField("Id").GetValue(automation);
                }).ToArray();

                Assert.That(slotTopIds, Is.EqualTo(new[]
                {
                    "build.candidate." + s0Top.ItemId,
                    "build.candidate." + s1.ItemId,
                    "build.candidate." + s2.ItemId,
                    "build.candidate." + stored.ItemId
                }), "建设页面在非纯默认供应源下仍应先按供应槽顺序排列，再将非供应区可选牌排在后面。");

                var stackedSlotCards = activeSlots[0].GetComponentsInChildren(Type.GetType("YC.Presentation.FacilityEffectCardView, Assembly-CSharp", true), false);
                Assert.That(stackedSlotCards.Length, Is.EqualTo(2), "供应槽叠层在混合可选牌视图下仍应保留下层展示。");
                var underButton = (Button)stackedSlotCards[0].GetType().GetProperty("Button").GetValue(stackedSlotCards[0]);
                var topButton = (Button)stackedSlotCards[1].GetType().GetProperty("Button").GetValue(stackedSlotCards[1]);
                Assert.That(underButton.interactable, Is.False, "叠层下层设施不可直接点选建设。");
                Assert.That(topButton.interactable, Is.True, "叠层顶层设施应保持可选。");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
                UnityEngine.Object.DestroyImmediate(hud);
            }
        }
    }
}
