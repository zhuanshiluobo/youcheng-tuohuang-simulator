using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using YC.AI.Adapters;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Interactions;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Rules;
using YC.Domain.State;
using YC.Domain.Travel;
using YC.Infrastructure.Lua;
using YC.Presentation.Workflows;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Tests.EditMode.ExpansionRules
{
    public sealed class CharacterUseAndConfirmationTests
    {
        private ExternalContentPack pack;

        [OneTimeSetUp]
        public void LoadDefinitions()
        {
            pack = ExternalContentPack.Load(Path.Combine(Directory.GetCurrentDirectory(), "Assets/StreamingAssets/Content/core"));
            if (!CharacterCardDatabase.IsInitialized) CharacterCardDatabase.Initialize(pack.CreateCharacters());
        }

        private GameState PrepareState(out EffectRegistry registry, out RoundExecutionService rounds,
            bool startDouble = true, bool grantHub = false, bool grantBeforeUse = false, bool setupAmiya = false)
        {
            registry = new EffectRegistry();
            rounds = new RoundExecutionService(registry);
            ResourceEffectExecutor.Register(registry);
            CharacterLifecycleService.Register(registry);
            GenericLuaEffectExecutor.Register(registry);
            registry.Register("test.mode.step", context =>
                string.IsNullOrEmpty(context.Node.FlowStage)
                    ? EffectStepResult.Continue("wait").AddInteraction(new EffectInteractionSpec
                    {
                        InteractionTypeId = "character.ability.choice",
                        AnsweringPlayerId = context.Node.PlayerId,
                        Visibility = GameStateVisibilityPolicy.Owner,
                        MinSelections = 1,
                        MaxSelections = 1,
                        AnswerSchema = "candidate_id",
                        CandidateIds = { "confirm" }
                    })
                    : EffectStepResult.Completed(),
                EffectExecutorKind.IntrinsicFlow);

            var packCharacters = pack.CreateCharacters().ToList();
            var definition = packCharacters.Single(c => c.TemplateId == "texas");
            var amiyaDef = new CharacterCardDefinition
            {
                TemplateId = "test.amiya_source",
                CardId = "test.amiya_source",
                Name = "测试阿米娅",
                IsExternalDefinition = true,
                StrategyEffect = CharacterCardEffectKind.External,
                TacticEffect = CharacterCardEffectKind.External,
                ConfiguredStrategyAbilityId = "test.amiya_source.strategy",
                ConfiguredTacticAbilityId = "test.amiya_source.tactic",
                PersistentModes = new List<CharacterModeDefinition>
                {
                    new CharacterModeDefinition
                    {
                        Mode = "tactic",
                        AbilityId = "test.amiya_source.tactic",
                        SkillType = "persistent",
                        SettlementActionId = CharacterSettlementOptionQuery.DoubleUseActionId
                    }
                }
            };
            if (setupAmiya) packCharacters.Add(amiyaDef);
            foreach (var def in setupAmiya ? new[] { definition, amiyaDef } : new[] { definition })
            {
                foreach (string mode in new[] { "strategy", "tactic" })
                {
                    bool tactic = mode == "tactic";
                    string ability = tactic ? def.TacticAbilityId : def.StrategyAbilityId;
                    registry.CharacterActivationSubscriptions[ability] = "test.char." + ability;
                    registry.CharacterAbilityContracts[ability] = new CharacterModeContract
                    {
                        Mode = mode,
                        AbilityId = ability,
                        SkillType = tactic && def.CardId == amiyaDef.CardId ? "persistent" : "normal",
                        SettlementActionId = tactic && def.CardId == amiyaDef.CardId ? CharacterSettlementOptionQuery.DoubleUseActionId : string.Empty
                    };
                    registry.RegisterEventHandler(new EffectEventHandlerRegistration(
                        "test.char." + ability,
                        CharacterAbilityEffectExecutor.CharacterEffectActivatedEventType,
                        ability,
                        "test.char." + ability,
                        context => new List<EffectSpec>
                        {
                            EffectSpec.Create("test.mode.step", playerId: context.Event.PlayerId),
                            ResourceEffectSpecFactory.GainScore(context.Event.PlayerId, tactic ? 3 : 2)
                        },
                        EffectHandlerRole.Primary));
                }
            }

            if (grantBeforeUse)
            {
                registry.RegisterEventHandler(new EffectEventHandlerRegistration(
                    "test.grant.before_use",
                    CharacterLifecycleService.UseStartingEvent,
                    string.Empty,
                    "test.grant.before_use",
                    context => new[]
                    {
                        EffectSpec.Create(
                            LuaDomainEffectTypeIds.SetCharacterDoubleUseRule,
                            Object(
                                "apiVersion", NormalizedValue.CreateInteger(1),
                                "player", NormalizedValue.CreateString(context.Event.PlayerId.ToString()),
                                "scope", NormalizedValue.CreateString("current_use"),
                                "enabled", NormalizedValue.CreateBoolean(true)),
                            context.Event.PlayerId)
                    }));
            }

            var map = StaticMapDefinitions.CreateFourPlayerMap();
            var state = new ItemZoneStateFactory().CreateForSetup(new GameState
            {
                GameId = "game.char_confirmation",
                MapId = map.MapId,
                ContentPackHash = pack.ContentHash,
                ContentDefinitions = new GameContentDefinitions { Characters = packCharacters },
                Round = 1,
                StartPlayerId = 1,
                MaxRounds = 8,
                RuleConfiguration = new GameRuleConfiguration { MapId = map.MapId, PlayerCount = 3, ContentPackHash = pack.ContentHash },
                Players = Enumerable.Range(1, 3).Select(id => new PlayerState { PlayerId = id, Name = "玩家" + id }).ToList()
            }, map, new[]
            {
                new ItemRecipeEntry
                {
                    EntryId = "characters",
                    DefinitionId = "texas",
                    TypeId = "core.basic_character_card",
                    Quantity = 3,
                    PerPlayer = true,
                    InitialZoneRole = "hand"
                }
            });

            Assert.That(rounds.CreateRound(state, 1, 1).IsValid, Is.True);
            var presenter = new CharacterCardPanelPresenter();
            for (int guard = 0; state.Phase == GamePhase.CharacterCover && guard < 12; guard++)
            {
                var coverReq = state.EffectRuntime.InteractionRequests.First(q =>
                    q.Status == "open" && q.InteractionTypeId == CharacterCoverEffectExecutor.InteractionTypeId);
                var coverCmd = presenter.CreateCoverCommand(coverReq.AnsweringPlayerId, coverReq.CandidateIds.First());
                coverCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = coverReq.GetStableInteractionId();
                coverCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = coverReq.StateRevision.ToString();
                Assert.That(new CoverCharacterCardCommandHandler(new CharacterCardService(), registry).Handle(state, coverCmd).Succeeded, Is.True);
            }

            if (!startDouble && !setupAmiya)
            {
                Assert.That(rounds.CompleteMainAction(state, 1).IsValid, Is.True);
            }

            if (setupAmiya)
            {
                Assert.That(rounds.CompleteMainAction(state, 1).IsValid, Is.True);
                int pid = state.CurrentPlayerId;
                var sourceCard = state.CharacterCoverSlots.First(s => s.PlayerId == pid && !string.IsNullOrEmpty(s.CardInstanceId)).CardInstanceId;
                state.ItemZones.Items.Single(i => i.ItemId == sourceCard).DefinitionId = "test.amiya_source";
                var engine = new EffectTreeExecutor(state, registry);
                engine.CreateRoot(CharacterLifecycleService.CreateUseSpec(pid, sourceCard, "tactic"));
                Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
                Answer(state, registry, "confirm");
                var card = state.ItemZones.Items.First(item => item.OwnerSubject.PlayerId == pid &&
                    state.ItemZones.Zones.Single(z => z.ZoneId == item.ZoneId).TemplateId == "core.zone.character_hand").ItemId;
                engine.CreateRoot(EffectSpec.Create(CharacterCoverEffectExecutor.EffectTypeId, playerId: pid));
                Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
                Answer(state, registry, card);
            }

            if (grantHub)
            {
                int pid = state.CurrentPlayerId;
                var engine = new EffectTreeExecutor(state, registry);
                engine.CreateRoot(EffectSpec.Create(
                    LuaDomainEffectTypeIds.SetCharacterDoubleUseRule,
                    Object(
                        "apiVersion", NormalizedValue.CreateInteger(1),
                        "player", NormalizedValue.CreateString(pid.ToString()),
                        "scope", NormalizedValue.CreateString("action_round"),
                        "expiresActionRoundSequence", NormalizedValue.CreateInteger(CharacterLifecycleService.GetActionRoundSequence(state))),
                    pid));
                Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            }

            return state;
        }

        private static void MoveCardDirect(GameState state, EffectRegistry registry, int playerId, string cardId, string destinationZoneId)
        {
            var engine = new EffectTreeExecutor(state, registry);
            engine.CreateRoot(CharacterCardMovement.Create(state, playerId, cardId, destinationZoneId));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);
        }

        private static InteractionRequest CurrentOpen(GameState state) =>
            state.EffectRuntime.InteractionRequests.Last(q => q.Status == "open" && q.InteractionTypeId != RoundExecutionService.MainlineCompletionInteractionTypeId);

        private static void Answer(GameState state, EffectRegistry registry, string choice)
        {
            var req = CurrentOpen(state);
            var engine = new EffectTreeExecutor(state, registry);
            Assert.That(engine.TrySubmitInteraction(req.GetStableInteractionId(), req.AnsweringPlayerId, req.StateRevision, NormalizedValue.CreateString(choice), out string reason), Is.True, reason);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False, state.EffectRuntime.LastFaultMessage);
        }

        [TestCase("start", false)]
        [TestCase("start", true)]
        [TestCase("hub", false)]
        [TestCase("hub", true)]
        [TestCase("before_use", false)]
        [TestCase("before_use", true)]
        [TestCase("amiya", false)]
        [TestCase("amiya", true)]
        public void DoubleUse_AllPathsReturnToSecondModeChoice_AndDeclineFinishesWithV4(string source, bool declineSecond)
        {
            var state = PrepareState(
                out var registry,
                out _,
                startDouble: source == "start",
                grantHub: source == "hub",
                grantBeforeUse: source == "before_use",
                setupAmiya: source == "amiya");

            int pid = state.CurrentPlayerId;
            int baseScore = state.FindPlayer(pid).Score;
            var presenter = new CharacterCardPanelPresenter();
            var view = presenter.BuildView(state, pid);
            var session = new GameSession(state);
            session.RegisterHandler(new UseCharacterCardCommandHandler(new CharacterCardService(), registry));
            session.RegisterHandler(new AnswerInteractionCommandHandler(registry));
            session.RegisterHandler(new InvokeSettlementOptionCommandHandler(registry));

            Assert.That(session.Submit(presenter.CreateBeginUseCommand(pid, view.CoveredCardId)).Succeeded, Is.True);
            var use = state.CharacterUses.Last();
            Assert.That(use.SelectionProtocolVersion, Is.EqualTo(4));

            if (source == "amiya")
            {
                var option = CharacterSettlementOptionQuery.GetOptions(state, pid, use.UseId).Single();
                Assert.That(new EffectTreeExecutor(state, registry).TryInvokeCharacterSettlementOption(pid, option.OptionId, use.UseId, option.StateRevision, out _, out string err), Is.True, err);
                Assert.That(new EffectTreeExecutor(state, registry).RunUntilQuiescent().Faulted, Is.False);
                Answer(state, registry, "strategy-first");
            }
            else
            {
                Answer(state, registry, "strategy");
            }

            Answer(state, registry, "confirm");

            var secondReq = CurrentOpen(state);
            Assert.That(secondReq.InteractionTypeId, Is.EqualTo(CharacterLifecycleService.SecondModeInteractionTypeId));
            Assert.That(secondReq.CandidateIds, Is.EquivalentTo(new[] { "tactic", CharacterLifecycleService.FinishChoiceId }));
            Assert.That(use.CompletedModes, Is.EqualTo(new[] { "strategy" }));
            Assert.That(use.Finished, Is.False);

            if (declineSecond)
            {
                Answer(state, registry, CharacterLifecycleService.FinishChoiceId);
                Assert.That(use.Finished, Is.True);
                Assert.That(use.CompletedModes, Is.EqualTo(new[] { "strategy" }));
                Assert.That(state.FindPlayer(pid).Score, Is.EqualTo(baseScore + 2));
            }
            else
            {
                Answer(state, registry, "tactic");
                Answer(state, registry, "confirm");
                Assert.That(use.Finished, Is.True);
                Assert.That(use.CompletedModes, Is.EqualTo(new[] { "strategy", "tactic" }));
                Assert.That(state.FindPlayer(pid).Score, Is.EqualTo(baseScore + 5));
            }

            Assert.That(CharacterLifecycleService.TryValidate(state, out string validationError), Is.True, validationError);
        }

        [Test]
        public void CardViewerPrefab_SecondModeAndCharacterModeChoice_DisableUsedButtonAndShowDeclineLabel()
        {
            var root = new GameObject("CardViewerTestsRoot", typeof(RectTransform), typeof(Canvas));
            var texture = new Texture2D(256, 360);
            var sprite = Sprite.Create(texture, new Rect(0, 0, 256, 360), Vector2.one * 0.5f);
            try
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/YC/Presentation/Prefabs/Gameplay/Dialogs/CardViewer.prefab");
                Assert.That(prefab, Is.Not.Null);
                var viewerType = Type.GetType("YC.Presentation.CardViewer, Assembly-CSharp", true);
                var effectEnum = Type.GetType("YC.Presentation.CardViewerEffect, Assembly-CSharp", true);
                var viewer = UnityEngine.Object.Instantiate(prefab, root.transform).GetComponent(viewerType);
                viewerType.GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(viewer, null);

                var validateArgs = new object[] { null };
                bool valid = (bool)viewerType.GetMethod("TryValidateConfiguration").Invoke(viewer, validateArgs);
                Assert.That(valid, Is.True, (string)validateArgs[0]);
                Assert.That((string)viewerType.GetProperty("CancelButtonText").GetValue(viewer), Is.EqualTo("取消"));
                string declineText = (string)viewerType.GetProperty("DeclineSecondModeButtonText").GetValue(viewer);
                Assert.That(declineText, Is.EqualTo("放弃使用"));

                var openMethod = viewerType.GetMethods().Single(m =>
                    m.Name == "OpenCharacter" &&
                    m.GetParameters()[4].ParameterType == typeof(string));
                int closes = 0;
                var actionType = typeof(Action<>).MakeGenericType(effectEnum);
                var bridge = new CardViewerTests.CallbackBridge { callback = () => { } };
                var handler = Delegate.CreateDelegate(actionType, bridge, typeof(CardViewerTests.CallbackBridge).GetMethod("Run").MakeGenericMethod(effectEnum));

                openMethod.Invoke(viewer, new object[]
                {
                    "card-1", sprite, false, true, "已使用", string.Empty,
                    (Func<bool>)(() => true), handler, (Action)(() => closes++)
                });
                viewerType.GetMethod("SetCancelButtonText").Invoke(viewer, new object[] { declineText });

                var plotBtn = (Button)viewerType.GetProperty("PlotButton").GetValue(viewer);
                var stratBtn = (Button)viewerType.GetProperty("StrategyButton").GetValue(viewer);
                var cancelBtn = (Button)viewerType.GetProperty("CancelButton").GetValue(viewer);
                Assert.That(plotBtn.interactable, Is.False);
                Assert.That(stratBtn.interactable, Is.True);
                Assert.That(cancelBtn.GetComponentInChildren<Text>(true).text, Is.EqualTo("放弃使用"));

                cancelBtn.onClick.Invoke();
                Assert.That(closes, Is.EqualTo(1));

                openMethod.Invoke(viewer, new object[]
                {
                    "card-1", sprite, true, false, string.Empty, "不可选",
                    (Func<bool>)(() => true), handler, (Action)(() => closes++)
                });
                Assert.That(plotBtn.interactable, Is.True);
                Assert.That(stratBtn.interactable, Is.False);
                Assert.That(cancelBtn.GetComponentInChildren<Text>(true).text, Is.EqualTo("取消"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(sprite);
                UnityEngine.Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void ActivateCharacterEffect_PureLuaExecution_AndNestedSupport_AndGuards()
        {
            var state = PrepareState(out var registry, out _);
            int pid = state.CurrentPlayerId;
            var handZone = state.ItemZones.Zones.Single(z => z.OwnerPlayerId == pid && z.TemplateId == "core.zone.character_hand");
            var discardZone = state.ItemZones.Zones.Single(z => z.OwnerPlayerId == pid && z.TemplateId == "core.zone.character_discard");
            var persistentZone = state.ItemZones.Zones.Single(z => z.OwnerPlayerId == pid && z.TemplateId == "core.zone.character_persistent");

            string handCard = state.ItemZones.Items.First(i => i.OwnerSubject.PlayerId == pid && i.ZoneId == handZone.ZoneId).ItemId;
            string discardCard = state.ItemZones.Items.First(i => i.OwnerSubject.PlayerId == pid && i.ZoneId == handZone.ZoneId && i.ItemId != handCard).ItemId;
            MoveCardDirect(state, registry, pid, discardCard, discardZone.ZoneId);

            var luaHost = new MoonSharpLuaRuntimeHost();
            var compiler = new LuaEffectSpecCompiler();

            List<EffectSpec> CompileLua(string code, int actorId)
            {
                var def = new LuaScriptDefinition("test.standalone", "test.standalone", "test.standalone", "1.0.0", code, LuaContentHasher.ComputeSha256(code));
                var inv = luaHost.Invoke(def, new LuaInvocationContext("test.standalone", "AbilityInvoked", actorId.ToString(), 0, "1.0.0", state.Players.Count, state.Round, 0));
                Assert.That(inv.IsSuccess, Is.True, inv.Diagnostic);
                var ctx = new LuaEffectCompilationContext { State = state, Registry = registry, PlayerId = actorId, SourceId = "test.standalone", StableKeyPrefix = "test.standalone" };
                Assert.That(compiler.TryCompile(inv, ctx, out var specs, out var fault), Is.True, fault?.Diagnostic);
                return specs;
            }

            // 1. Hand card strategy standalone activation
            string handScript = $"return function(ctx) return {{ Effect.ActivateCharacterEffect({{ apiVersion = 1, player = ctx.playerId, cardInstanceId = '{handCard}', mode = 'strategy' }}) }} end";
            var engine = new EffectTreeExecutor(state, registry);
            engine.CreateRoot(CompileLua(handScript, pid).Single());
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            Answer(state, registry, "confirm");
            Assert.That(state.FindPlayer(pid).Score, Is.EqualTo(2));
            Assert.That(state.ItemZones.Items.Single(i => i.ItemId == handCard).ZoneId, Is.EqualTo(handZone.ZoneId));
            Assert.That(state.FindPlayer(pid).UsedCharacterThisRound || state.FindPlayer(pid).UsedCharacterThisTurn, Is.False);
            Assert.That(state.EffectRuntime.RuleEvents.Any(e => e.EventType == CharacterLifecycleService.UseStartingEvent || e.EventType == "CharacterUseFinished"), Is.False);

            // 2. Discard card tactic standalone activation
            string discardScript = $"return function(ctx) return {{ Effect.ActivateCharacterEffect({{ apiVersion = 1, player = ctx.playerId, cardInstanceId = '{discardCard}', mode = 'tactic' }}) }} end";
            engine.CreateRoot(CompileLua(discardScript, pid).Single());
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            Answer(state, registry, "confirm");
            Assert.That(state.FindPlayer(pid).Score, Is.EqualTo(5));
            Assert.That(state.ItemZones.Items.Single(i => i.ItemId == discardCard).ZoneId, Is.EqualTo(discardZone.ZoneId));

            // 3. Persistent card nested inside another active character's effect
            MoveCardDirect(state, registry, pid, discardCard, persistentZone.ZoneId);
            var outerDef = CharacterCardDatabase.Get("liskarm");
            registry.CharacterActivationSubscriptions[outerDef.StrategyAbilityId] = "test.nested.outer";
            registry.CharacterAbilityContracts[outerDef.StrategyAbilityId] = new CharacterModeContract { Mode = "strategy", AbilityId = outerDef.StrategyAbilityId, SkillType = "normal" };
            registry.RegisterEventHandler(new EffectEventHandlerRegistration(
                "test.nested.outer",
                CharacterAbilityEffectExecutor.CharacterEffectActivatedEventType,
                outerDef.StrategyAbilityId,
                "test.nested.outer",
                ctx => CompileLua($"return function(c) return {{ Effect.ActivateCharacterEffect({{ apiVersion = 1, player = c.playerId, cardInstanceId = '{discardCard}', mode = 'strategy' }}) }} end", ctx.Event.PlayerId)));
            registry.CharacterActivationSubscriptions[outerDef.TacticAbilityId] = "test.nested.outer.tactic";
            registry.CharacterAbilityContracts[outerDef.TacticAbilityId] = new CharacterModeContract { Mode = "tactic", AbilityId = outerDef.TacticAbilityId, SkillType = "normal" };
            registry.RegisterEventHandler(new EffectEventHandlerRegistration(
                "test.nested.outer.tactic",
                CharacterAbilityEffectExecutor.CharacterEffectActivatedEventType,
                outerDef.TacticAbilityId,
                "test.nested.outer.tactic",
                ctx => new List<EffectSpec> { EffectSpec.Create("test.mode.step", playerId: ctx.Event.PlayerId) }));

            string coveredCard = state.CharacterCoverSlots.First(s => s.PlayerId == pid && !string.IsNullOrEmpty(s.CardInstanceId)).CardInstanceId;
            state.ItemZones.Items.Single(i => i.ItemId == coveredCard).DefinitionId = "liskarm";
            engine.CreateRoot(CharacterLifecycleService.CreateQuickActionSpec(pid, coveredCard, "strategy", string.Empty, true));
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            Answer(state, registry, "confirm");
            Assert.That(state.FindPlayer(pid).Score, Is.EqualTo(7));
            var finishSecond = CurrentOpen(state);
            Assert.That(finishSecond.InteractionTypeId, Is.EqualTo(CharacterLifecycleService.SecondModeInteractionTypeId));
            Answer(state, registry, CharacterLifecycleService.FinishChoiceId);
            Assert.That(state.ItemZones.Items.Single(i => i.ItemId == discardCard).ZoneId, Is.EqualTo(persistentZone.ZoneId));

            // 4. Guards: missing mode / invalid mode / hidden other player's covered card
            string badModeScript = $"return function(ctx) return {{ Effect.ActivateCharacterEffect({{ apiVersion = 1, player = ctx.playerId, cardInstanceId = '{handCard}', mode = 'both' }}) }} end";
            var badDef = new LuaScriptDefinition("bad", "bad", "bad", "1.0.0", badModeScript, LuaContentHasher.ComputeSha256(badModeScript));
            Assert.That(luaHost.Invoke(badDef, new LuaInvocationContext("bad", "AbilityInvoked", pid.ToString(), 0, "1.0.0", 3, 1, 0)).IsSuccess, Is.False);

            string otherHandCard = state.ItemZones.Items.First(i => i.OwnerSubject.PlayerId == 2 && i.TypeId == "core.basic_character_card").ItemId;
            string hiddenScript = $"return function(ctx) return {{ Effect.ActivateCharacterEffect({{ apiVersion = 1, player = ctx.playerId, cardInstanceId = '{otherHandCard}', mode = 'strategy' }}) }} end";
            string hiddenRoot = engine.CreateRoot(CompileLua(hiddenScript, pid).Single());
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == hiddenRoot).Status, Is.EqualTo(EffectNodeStatus.Failed));
        }

        [Test]
        public void ChoiceCharacterCardMode_SupportsOptionsAndBranchesAndValidation()
        {
            Assert.That(BotRequestRegistry.TryGet(LuaDomainEffectTypeIds.CharacterCardModeInteraction, out var modeEntry), Is.True);
            Assert.That(modeEntry.ExpectedAnswerSchema, Is.EqualTo("candidate_id"));
            Assert.That(modeEntry.SupportsDecline, Is.True);
            Assert.That(BotRequestRegistry.TryGet(CharacterLifecycleService.SecondModeInteractionTypeId, out var secondEntry), Is.True);
            Assert.That(secondEntry.ExpectedAnswerSchema, Is.EqualTo("candidate_id"));

            var state = PrepareState(out var registry, out _);
            int pid = state.CurrentPlayerId;
            var handZone = state.ItemZones.Zones.Single(z => z.OwnerPlayerId == pid && z.TemplateId == "core.zone.character_hand");
            string handCard = state.ItemZones.Items.First(i => i.OwnerSubject.PlayerId == pid && i.ZoneId == handZone.ZoneId).ItemId;

            var luaHost = new MoonSharpLuaRuntimeHost();
            var compiler = new LuaEffectSpecCompiler();

            List<EffectSpec> CompileLua(string code)
            {
                var def = new LuaScriptDefinition("test.choice_mode", "test.choice_mode", "test.choice_mode", "1.0.0", code, LuaContentHasher.ComputeSha256(code));
                var inv = luaHost.Invoke(def, new LuaInvocationContext("test.choice_mode", "AbilityInvoked", pid.ToString(), 0, "1.0.0", 3, 1, 0));
                Assert.That(inv.IsSuccess, Is.True, inv.Diagnostic);
                var ctx = new LuaEffectCompilationContext { State = state, Registry = registry, PlayerId = pid, SourceId = "test.choice_mode", StableKeyPrefix = "test.choice_mode" };
                Assert.That(compiler.TryCompile(inv, ctx, out var specs, out var fault), Is.True, fault?.Diagnostic);
                return specs;
            }

            // 1. Pure options mode
            var engine = new EffectTreeExecutor(state, registry);
            string optionsCode = $"return function(ctx) return {{ Effect.Choice({{ player = ctx.playerId, interactionType = 'character.card.mode', cardInstanceId = '{handCard}', options = {{ 'strategy', 'tactic' }} }}) }} end";
            string optRoot = engine.CreateRoot(CompileLua(optionsCode).Single());
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            var optReq = CurrentOpen(state);
            Assert.That(optReq.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.CharacterCardModeInteraction));
            Assert.That(optReq.CandidateIds, Is.EquivalentTo(new[] { "strategy", "tactic" }));
            Assert.That(optReq.PromptParameters.Properties.Single(p => p.Name == "cardInstanceId").Value.ReferenceId, Is.EqualTo(handCard));
            Answer(state, registry, "tactic");
            var optNode = state.EffectRuntime.EffectNodes.Single(n => n.EffectId == optRoot);
            Assert.That(optNode.Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(optNode.NormalizedResult.StringValue, Is.EqualTo("tactic"));

            // 2. Branch mode with single option + minSelections = 0 decline
            string branchCode = $"return function(ctx) return {{ Effect.Choice({{ player = ctx.playerId, interactionType = 'character.card.mode', cardInstanceId = '{handCard}', minSelections = 0, maxSelections = 1, branches = {{ {{ id = 'strategy', effects = {{ Effect.GainScore({{ recipient = ctx.playerId, amount = 4 }}) }} }} }} }}) }} end";
            engine.CreateRoot(CompileLua(branchCode).Single());
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            var branchReq = CurrentOpen(state);
            Assert.That(branchReq.InteractionTypeId, Is.EqualTo(LuaDomainEffectTypeIds.CharacterCardModeInteraction));
            Assert.That(branchReq.CandidateIds, Is.EquivalentTo(new[] { "strategy" }));
            Assert.That(branchReq.AllowDecline, Is.True);
            Answer(state, registry, "strategy");
            Assert.That(state.FindPlayer(pid).Score, Is.EqualTo(4));

            // Decline branch
            string declineRoot = engine.CreateRoot(CompileLua(branchCode).Single());
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            var decReq = CurrentOpen(state);
            Assert.That(engine.TrySubmitInteraction(decReq.GetStableInteractionId(), pid, decReq.StateRevision, NormalizedValue.CreateBoolean(false), out string decErr), Is.True, decErr);
            Assert.That(engine.RunUntilQuiescent().Faulted, Is.False);
            Assert.That(state.EffectRuntime.EffectNodes.Single(n => n.EffectId == declineRoot).Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(state.FindPlayer(pid).Score, Is.EqualTo(4));

            // 3. Reject missing cardInstanceId / invalid option / non-visible card
            string missingCard = "return function(ctx) return { Effect.Choice({ player = ctx.playerId, interactionType = 'character.card.mode', options = { 'strategy' } }) } end";
            Assert.That(luaHost.Invoke(new LuaScriptDefinition("bad1", "bad1", "bad1", "1.0.0", missingCard, LuaContentHasher.ComputeSha256(missingCard)),
                new LuaInvocationContext("bad1", "AbilityInvoked", pid.ToString(), 0, "1.0.0", 3, 1, 0)).IsSuccess, Is.False);

            string badOpt = $"return function(ctx) return {{ Effect.Choice({{ player = ctx.playerId, interactionType = 'character.card.mode', cardInstanceId = '{handCard}', options = {{ 'both' }} }}) }} end";
            Assert.That(luaHost.Invoke(new LuaScriptDefinition("bad2", "bad2", "bad2", "1.0.0", badOpt, LuaContentHasher.ComputeSha256(badOpt)),
                new LuaInvocationContext("bad2", "AbilityInvoked", pid.ToString(), 0, "1.0.0", 3, 1, 0)).IsSuccess, Is.False);
        }

        [Test]
        public void HasUnselectedAffordableLocation_CoversFreeDraftAffordableInsufficientExplorationAndMaxLimit()
        {
            using (var fZero = new CollectionPlanTestFixture())
            {
                string freePoint = fZero.RemotePoint();
                fZero.Put(1, freePoint, true);
                fZero.Put(1, "A-02", false);
                fZero.State.FindPlayer(1).Resources.GoldVoucher = 0;
                fZero.State.FindPlayer(1).ResourceCollectionStartGoldVoucher = 0;

                fZero.Harvest(false, out var ownerZero);
                var authority = new RouteSelectionSessionAuthority(fZero.Map, fZero.Registry);
                Assert.That(authority.TryRestore(fZero.State, fZero.State.EffectRuntime.EffectNodes.Single(n => n.EffectId == ownerZero), out var session, out var binding).IsValid, Is.True);
                var service = new RouteResourceSelectionService(fZero.Map);
                var presenter = new RouteResourceSelectionPresenter(() => fZero.State, service);
                presenter.Begin(session, binding, session.CollectionFreeLocations.LegalLocationIds);

                // Deselect freePoint -> free unselected collectible point exists
                Assert.That(presenter.Draft.SelectedLocationIds, Does.Contain(freePoint));
                Assert.That(presenter.ToggleLocation(freePoint), Is.True);
                Assert.That(presenter.HasUnselectedAffordableLocation(), Is.True);

                // Re-select freePoint, zero GoldVoucher and city point also selected -> A-02 costs 2 > 0 so false
                Assert.That(presenter.ToggleLocation(freePoint), Is.True);
                if (!presenter.Draft.SelectedLocationIds.Contains(session.StartLocationId))
                    presenter.ToggleLocation(session.StartLocationId);
                Assert.That(presenter.HasUnselectedAffordableLocation(), Is.False);
            }

            using (var fPaid = new CollectionPlanTestFixture())
            {
                fPaid.Put(1, "A-02", false);
                fPaid.State.FindPlayer(1).Resources.GoldVoucher = 5;
                fPaid.State.FindPlayer(1).ResourceCollectionStartGoldVoucher = 5;

                fPaid.Harvest(false, out var ownerPaid);
                var authority = new RouteSelectionSessionAuthority(fPaid.Map, fPaid.Registry);
                Assert.That(authority.TryRestore(fPaid.State, fPaid.State.EffectRuntime.EffectNodes.Single(n => n.EffectId == ownerPaid), out var session, out var binding).IsValid, Is.True);
                var service = new RouteResourceSelectionService(fPaid.Map);
                var presenter = new RouteResourceSelectionPresenter(() => fPaid.State, service);
                presenter.Begin(session, binding, session.CollectionFreeLocations.LegalLocationIds);

                // Sufficient GoldVoucher -> unselected adjacent toll-reachable locations exist
                Assert.That(presenter.HasUnselectedAffordableLocation(), Is.True);

                // Reach MaximumLocations -> false
                int previousMax = session.MaximumLocations;
                typeof(RouteSelectionSession).GetProperty("MaximumLocations").SetValue(session, presenter.Draft.SelectedLocationIds.Count);
                Assert.That(presenter.HasUnselectedAffordableLocation(), Is.False);
                typeof(RouteSelectionSession).GetProperty("MaximumLocations").SetValue(session, previousMax);

                // Exploration session -> false
                typeof(RouteSelectionSession).GetProperty("Purpose").SetValue(session, RouteSelectionPurpose.Exploration);
                Assert.That(presenter.HasUnselectedAffordableLocation(), Is.False);
            }
        }

        [Test]
        public void EventChoiceDialogPrefab_ActionConfirmation_AndFourConfirmationPredicates()
        {
            var root = new GameObject("ConfirmDialogTestRoot", typeof(RectTransform), typeof(Canvas));
            try
            {
                var hud = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/YC/Presentation/Prefabs/Gameplay/GameplayInteractionHud.prefab");
                Assert.That(hud, Is.Not.Null);
                var registryType = Type.GetType("YC.Presentation.GameplayDialogRegistry, Assembly-CSharp", true);
                var dialogType = Type.GetType("YC.Presentation.EventChoiceDialog, Assembly-CSharp", true);
                var viewType = Type.GetType("YC.Presentation.EventChoiceDialogView, Assembly-CSharp", true);
                var controllerType = Type.GetType("YC.Presentation.MobileCityInteractionController, Assembly-CSharp", true);

                var registryComp = UnityEngine.Object.Instantiate(hud.GetComponentInChildren(registryType, true).gameObject, root.transform)
                    .GetComponent(registryType);
                var prefabView = (Component)new SerializedObject(registryComp).FindProperty("eventChoiceDialogPrefab").objectReferenceValue;
                Assert.That(prefabView, Is.Not.Null);
                var valArgs = new object[] { null };
                Assert.That((bool)viewType.GetMethod("TryValidateConfiguration").Invoke(prefabView, valArgs), Is.True, (string)valArgs[0]);

                var dialog = Activator.CreateInstance(dialogType, registryComp, (Func<RectTransform>)(() => (RectTransform)root.transform));
                int confirmed = 0;
                int cancelled = 0;
                dialogType.GetMethod("ShowActionConfirmation").Invoke(dialog, new object[]
                {
                    "确认操作", "确定要结束行动吗？", (Func<bool>)(() => true),
                    (Action)(() => confirmed++), (Action)(() => cancelled++), null, null
                });
                Assert.That((bool)dialogType.GetProperty("IsShowing").GetValue(dialog), Is.True);
                Assert.That((bool)dialogType.GetProperty("IsShowingActionConfirmation").GetValue(dialog), Is.True);

                var activeView = root.GetComponentsInChildren(viewType, true).Single(c => c.gameObject.activeInHierarchy && c.gameObject.name.Contains("Action Confirmation"));
                Assert.That(((Text)viewType.GetProperty("ConditionPaymentExecuteLabel").GetValue(activeView)).text, Is.EqualTo("确认"));
                Assert.That(((Text)viewType.GetProperty("ConditionPaymentDeclineLabel").GetValue(activeView)).text, Is.EqualTo("取消"));
                ((Button)viewType.GetProperty("ConditionPaymentDeclineButton").GetValue(activeView)).onClick.Invoke();
                Assert.That(cancelled, Is.EqualTo(1));
                Assert.That((bool)dialogType.GetProperty("IsShowing").GetValue(dialog), Is.False);

                dialogType.GetMethod("ShowActionConfirmation").Invoke(dialog, new object[]
                {
                    "确认操作", "确定要结束采集吗？", (Func<bool>)(() => true),
                    (Action)(() => confirmed++), (Action)(() => cancelled++), null, null
                });
                activeView = root.GetComponentsInChildren(viewType, true).Single(c => c.gameObject.activeInHierarchy && c.gameObject.name.Contains("Action Confirmation"));
                ((Button)viewType.GetProperty("ConditionPaymentExecuteButton").GetValue(activeView)).onClick.Invoke();
                Assert.That(confirmed, Is.EqualTo(1));

                // Predicates for Round 2 covered character & Cleanup non-unbounded settlements
                var view = new GameStateView();
                view.Characters.Add(new CharacterAvailability { ControllerPlayerId = 1, CanUse = true });
                var endRoundMethod = controllerType.GetMethod("ShouldConfirmEndRoundWithCoveredCharacter", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.That((bool)endRoundMethod.Invoke(null, new object[] { GamePhase.ActionRound2, true, view, 1 }), Is.True);
                Assert.That((bool)endRoundMethod.Invoke(null, new object[] { GamePhase.ActionRound1, true, view, 1 }), Is.False);
                Assert.That((bool)endRoundMethod.Invoke(null, new object[] { GamePhase.ActionRound2, false, view, 1 }), Is.False);
                view.Characters[0].CanUse = false;
                Assert.That((bool)endRoundMethod.Invoke(null, new object[] { GamePhase.ActionRound2, true, view, 1 }), Is.False);

                var closeCleanupMethod = controllerType.GetMethod("ShouldConfirmCloseCleanup", BindingFlags.Static | BindingFlags.NonPublic);
                var endOption = new YC.Domain.Presentation.SettlementEndActionView { WindowId = "win.1", CanCloseCleanupWindow = true, CurrentNodeEffectId = string.Empty };
                view.CharacterSettlementOptions.Add(new CharacterSettlementOption
                {
                    WindowId = "win.1", AnsweringPlayerId = 1, SettlementState = "available", IsEnabled = true, RepeatPolicy = "unbounded"
                });
                Assert.That((bool)closeCleanupMethod.Invoke(null, new object[] { view, endOption, 1 }), Is.False);
                view.CharacterSettlementOptions.Add(new CharacterSettlementOption
                {
                    WindowId = "win.1", AnsweringPlayerId = 1, SettlementState = "available", IsEnabled = true, RepeatPolicy = "once"
                });
                Assert.That((bool)closeCleanupMethod.Invoke(null, new object[] { view, endOption, 1 }), Is.True);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }
    }
}
