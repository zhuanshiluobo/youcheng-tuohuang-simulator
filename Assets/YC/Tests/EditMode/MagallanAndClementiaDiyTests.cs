using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UI;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Application.Sessions;
using YC.Domain.Cards;
using YC.Domain.Commands;
using YC.Domain.Effects;
using YC.Domain.Enterprises;
using YC.Domain.Facilities;
using YC.Domain.Influence;
using YC.Domain.Items;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.Scoring;
using YC.Domain.State;
using YC.Infrastructure.Lua;
using YC.Infrastructure.Multiplayer;
using YC.Presentation.Maps;
using YC.Tests.EditMode.ExpansionRules;
using static YC.Domain.Effects.ItemTransferEffectExecutor;

namespace YC.Tests.EditMode
{
    public sealed class MagallanAndClementiaDiyTests
    {
        private const BindingFlags AllFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        private static string CoreRoot => Path.Combine(UnityEngine.Application.streamingAssetsPath, "Content/core");
        private static string UnifiedEntrepreneurPackRoot =>
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "内置DIY", "包", "企业家DIY"));
        private static string PopePackRoot => UnifiedEntrepreneurPackRoot;
        private static string MagallanPackRoot => UnifiedEntrepreneurPackRoot;
        private static string ClementiaPackRoot => UnifiedEntrepreneurPackRoot;
        private static string EmmaPackRoot => UnifiedEntrepreneurPackRoot;

        private static Type PresentationType(string name) => Type.GetType("YC.Presentation." + name + ", Assembly-CSharp", true);
        private static Type MultiplayerType(string name) => Type.GetType("YC.Infrastructure.Multiplayer." + name + ", Assembly-CSharp", true);
        private static List<string> OpenLocations(GameState state) =>
            StaticMapDefinitions.Resolve(state.MapId).Locations.Where(l => !l.IsRedZone).Select(l => l.LocationId).ToList();

        private static void CopyDirectory(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), true);
            }
            foreach (string subDir in Directory.GetDirectories(sourceDir))
                CopyDirectory(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
        }

        private sealed class BootstrappedDiySession : IDisposable
        {
            public readonly ExternalContentPack Core;
            public readonly DiyInstalledRepository Repository;
            public readonly GameSession Session;
            public readonly EffectRegistry Registry;
            public readonly object ActivePresentation;
            public readonly RoundExecutionService Rounds;
            public readonly int PlayerCount;

            private readonly SceneRuntimeCatalogScope catalogScope;
            private readonly GameObject ownerGo;
            private readonly Type runtimeType;
            private readonly YC.AI.Coordination.BotMatchController botController;
            private readonly FieldInfo coreField;
            private readonly FieldInfo gameplayPackField;
            private readonly FieldInfo repoField;
            private readonly FieldInfo providerField;
            private readonly FieldInfo contextField;
            private readonly object oldCore;
            private readonly object oldGameplayPack;
            private readonly object oldRepo;
            private readonly object oldProvider;
            private readonly object oldContext;

            public GameState State => Session.State;
            public EffectTreeExecutor Engine => Rounds.CreateCommandExecutor(State);

            public BootstrappedDiySession(int playerCount, int seed, params string[] diyPackRoots)
            {
                Core = ExternalContentPack.Load(CoreRoot);
                string tempDataRoot = Path.GetFullPath(Path.Combine("TestResults", "DIY-MagallanClementia", Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(tempDataRoot);

                var enabled = new List<string> { "core", "enterprise", "infected" };
                foreach (string srcRoot in diyPackRoots.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var snap = DiyPackSnapshot.Load(srcRoot);
                    string modDest = Path.Combine(tempDataRoot, "Mods", snap.Manifest.PackId, snap.Manifest.Version);
                    CopyDirectory(srcRoot, modDest);
                    foreach (var exp in snap.Manifest.Expansions)
                        if (!enabled.Contains(exp.ExpansionId)) enabled.Add(exp.ExpansionId);
                }

                var discovered = DiyPackDiscovery.Scan(new DiyDataPaths(tempDataRoot));
                Assert.That(discovered.All(d => d.Status == DiyDiscoveryStatus.Parsed), Is.True,
                    string.Join("; ", discovered.Select(d => d.Diagnostic)));
                var profile = DiyVersionProfile.Empty();
                profile.BindUniqueDefaults(discovered);
                Repository = new DiyInstalledRepository(Core, discovered, profile);

                var config = new GameRuleConfiguration
                {
                    PlayerCount = playerCount,
                    MapId = playerCount == 4 ? StaticMapDefinitions.FourPlayerMapId : StaticMapDefinitions.ThreePlayerMapId,
                    RuleModeId = "entrepreneur",
                    EnabledExpansionIds = enabled,
                    PlayerStageSchedulingMode = PlayerStageSchedulingMode.Sequential,
                    OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion
                };
                var selected = Repository.ResolveLocal(config);
                config.LockedContentPacks = selected.CreateRuleLocks();
                var catalog = ActiveContentCatalogBuilder.Build(Core, config, selected);
                config.ContentPackHash = catalog.ContentPackHash;

                catalogScope = new SceneRuntimeCatalogScope();
                runtimeType = PresentationType("ExternalContentRuntime");
                var providerType = MultiplayerType("BasicRoomContentCapabilityProvider");
                var serviceType = MultiplayerType("OnlineRoomServiceProvider");
                var contextType = PresentationType("GameLaunchContext");
                var bootstrapType = PresentationType("GameSessionBootstrapper");

                const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
                coreField = runtimeType.GetField("pack", statics);
                gameplayPackField = runtimeType.GetField("gameplayPack", statics);
                repoField = runtimeType.GetField("diyRepository", statics);
                providerField = serviceType.GetField("contentCapabilities", statics);
                contextField = contextType.GetField("<Instance>k__BackingField", statics);

                oldCore = coreField.GetValue(null);
                oldGameplayPack = gameplayPackField.GetValue(null);
                oldRepo = repoField.GetValue(null);
                oldProvider = providerField.GetValue(null);
                oldContext = contextField.GetValue(null);

                ownerGo = new GameObject("MagallanClementiaBootstrapFixture");
                runtimeType.GetMethod("ReleaseUnloadedGameplayArtwork", AllFlags)?.Invoke(null, null);
                coreField.SetValue(null, Core);
                gameplayPackField.SetValue(null, null);
                repoField.SetValue(null, Repository);
                providerField.SetValue(null, Activator.CreateInstance(providerType,
                    new object[] { (Func<ExternalContentPack>)(() => Core), (Func<DiyInstalledRepository>)(() => Repository) }));
                contextField.SetValue(null, null);

                object launch = ownerGo.AddComponent(contextType);
                var seats = Enumerable.Range(1, playerCount).Select(i => new PlayerSeat
                {
                    PlayerId = i,
                    PlayerName = "玩家" + i,
                    Color = (PlayerColor)(i - 1)
                }).ToList();
                string gameId = "diy-test-" + Guid.NewGuid().ToString("N");
                var playerOrder = Enumerable.Range(1, playerCount).ToArray();
                contextType.GetMethods(AllFlags).Single(m => m.Name == "Configure" && m.GetParameters().Length == 9)
                    .Invoke(launch, new object[] { LaunchMode.Local, 1, "测试房", seats, config, playerOrder, gameId, seed, GameplayRandomRuntime.Create(gameId) });

                object built = bootstrapType.GetMethod("BuildForGameplay", AllFlags)
                    .Invoke(null, new object[] { launch, false, false });
                FacilityCardDatabase.InitializeExternal(Core.CreateFacilities());
                YC.Domain.CityStyles.CityStyleDatabase.InitializeExternal(Core.CreateCityStyles());
                YC.Domain.SpecialActions.SpecialActionDatabase.InitializeExternal(Core.CreateSpecialActions());
                PlayerCount = playerCount;
                Session = (GameSession)built.GetType().GetField("Session", AllFlags).GetValue(built);
                Registry = (EffectRegistry)built.GetType().GetField("EffectRegistry", AllFlags).GetValue(built);
                ActivePresentation = built.GetType().GetField("ActivePresentation", AllFlags).GetValue(built);
                Rounds = new RoundExecutionService(Registry);

                var mapQuery = new MapQueryService(StaticMapDefinitions.Resolve(config.MapId));
                botController = new YC.AI.Coordination.BotMatchController(
                    LaunchMode.Local,
                    mapQuery,
                    State.ContentDefinitions,
                    catalog.TextCatalog,
                    Registry);
                for (int pid = 1; pid <= playerCount; pid++)
                {
                    botController.ConfigureBotSeat(
                        new YC.AI.Coordination.BotSeatConfiguration
                        {
                            PlayerId = pid,
                            BotRngSeed = seed * 1009 + pid * 37,
                            DisplayName = "Bot" + pid
                        },
                        mapQuery,
                        gameId,
                        new YC.AI.Policies.RandomBaselinePolicy());
                }
            }

            public IReadOnlyList<InteractionRequest> OpenRequests =>
                State.EffectRuntime.InteractionRequests.Where(r => r.Status == "open" &&
                    !r.InteractionTypeId.StartsWith(InteractionRequest.MainlineCompletionInteractionPrefix, StringComparison.Ordinal)).ToList();

            public string FormatFaultDiagnostic()
            {
                var fn = State.EffectRuntime.EffectNodes.LastOrDefault(n => n.Status == EffectNodeStatus.Faulted);
                string nodeInfo = fn == null
                    ? "no-faulted-node"
                    : $"type={fn.EffectTypeId}, source={fn.SourceId}, ability={fn.ContinuationAbilityId}, handler={fn.ContinuationHandlerId}, stage={fn.FlowStage}, args={fn.NormalizedArguments?.ToDeterministicString()}";
                string recentEvents = string.Join(", ", State.EffectRuntime.RuleEvents
                    .Skip(Math.Max(0, State.EffectRuntime.RuleEvents.Count - 5))
                    .Select(e => e.EventType + ":" + e.RouteKey));
                string botDiag = string.Join(" | ", botController.Coordinator.Seats.Values
                    .Select(s => $"P{s.PlayerId}:{s.LastDiagnostic}"));
                string openReqs = string.Join(" | ", State.EffectRuntime.InteractionRequests
                    .Where(r => r.Status == "open")
                    .Select(r => $"{r.InteractionTypeId}@P{r.AnsweringPlayerId}(rev={r.StateRevision})"));
                return $"{State.EffectRuntime.LastFaultCode}: {State.EffectRuntime.LastFaultMessage} [{nodeInfo}] [events={recentEvents}] [bots={botDiag}] [open={openReqs}]";
            }

            public void Pump()
            {
                var res = Engine.RunUntilQuiescent();
                Assert.That(res.Faulted, Is.False, FormatFaultDiagnostic());
                RoundExecutionService.RefreshConcurrentInteractionRevisions(State);
            }

            public void AnswerOption(InteractionRequest req, string candidateId)
            {
                var cmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = req.AnsweringPlayerId };
                cmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = req.GetStableInteractionId();
                cmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = req.StateRevision.ToString(CultureInfo.InvariantCulture);
                cmd.OptionIds.Add(candidateId);
                var result = Session.Submit(cmd);
                Assert.That(result.Succeeded, Is.True, "正式候选回答被拒绝 [" + req.InteractionTypeId + " -> " + candidateId + "]: " + result.Validation?.Reason);
            }

            public bool StepWithPolicy(IDictionary<int, string> entrepreneurChoices = null, ISet<string> preferredFaceCandidates = null, string preferredSingleOption = null)
            {
                for (int pid = 1; pid <= PlayerCount; pid++)
                {
                    var view = Session.ProjectFor(GameStateViewer.Player(pid));
                    var openForPid = view.Interactions.FirstOrDefault(r =>
                        r.Status == "open" &&
                        r.AnsweringPlayerId == pid &&
                        !string.IsNullOrEmpty(r.InteractionId) &&
                        State.EffectRuntime.InteractionRequests.Any(q =>
                            q.Status == "open" &&
                            q.GetStableInteractionId() == r.InteractionId &&
                            !q.InteractionTypeId.StartsWith(InteractionRequest.MainlineCompletionInteractionPrefix, StringComparison.Ordinal)));
                    if (openForPid != null)
                    {
                        var rawReq = State.EffectRuntime.InteractionRequests.SingleOrDefault(q =>
                            q.Status == "open" && q.GetStableInteractionId() == openForPid.InteractionId);
                        if (rawReq != null && rawReq.InteractionTypeId == FacilitySelectionEffectExecutor.NormalBuildInteractionType)
                        {
                            var candidateOrder = new List<string>();
                            if (!string.IsNullOrEmpty(preferredSingleOption) && openForPid.CandidateIds.Contains(preferredSingleOption))
                                candidateOrder.Add(preferredSingleOption);
                            candidateOrder.AddRange(openForPid.CandidateIds.Where(c => !candidateOrder.Contains(c)));

                            string lastPrepReason = "";
                            foreach (string cardId in candidateOrder)
                            {
                                var cardItem = State.ItemZones.Items.FirstOrDefault(i => i.ItemId == cardId);
                                if (cardItem == null) continue;
                                foreach (string payMode in new[] { "gold", "resources" })
                                {
                                    var prepCmd = new GameCommand
                                    {
                                        CommandId = "prep-build-" + Guid.NewGuid().ToString("N"),
                                        Kind = GameCommandKind.PreparePaymentDraft,
                                        PlayerId = pid,
                                        TargetId = cardId,
                                        Parameters = new Dictionary<string, string>
                                        {
                                            ["operation"] = "prepare_effect_build",
                                            ["selectionOwnerEffectId"] = rawReq.OwnerEffectId,
                                            ["selectionInteractionId"] = openForPid.InteractionId,
                                            ["selectionCandidateSetId"] = rawReq.CandidateSetId,
                                            ["selectionCandidateSetVersion"] = rawReq.CandidateSetVersion.ToString(CultureInfo.InvariantCulture),
                                            ["expectedRevision"] = rawReq.StateRevision.ToString(CultureInfo.InvariantCulture),
                                            ["paymentMode"] = payMode,
                                            ["expectedSourceZoneId"] = cardItem.ZoneId
                                        }
                                    };
                                    var prepRes = Session.Submit(prepCmd);
                                    if (prepRes.Succeeded)
                                        return true;
                                    lastPrepReason = prepRes.Validation?.Reason ?? "";
                                }
                            }
                            if (openForPid.AllowDecline)
                            {
                                var declineCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = pid };
                                declineCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = openForPid.InteractionId;
                                declineCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = view.StateRevision.ToString(CultureInfo.InvariantCulture);
                                declineCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "false";
                                var declineRes = Session.Submit(declineCmd);
                                Assert.That(declineRes.Succeeded, Is.True, declineRes.Validation?.Reason);
                                return true;
                            }
                            Assert.Fail("PreparePaymentDraft 无法为任何候选设施准备费用，最后原因: " + lastPrepReason);
                        }
                        if (!string.IsNullOrEmpty(preferredSingleOption) && openForPid.CandidateIds.Contains(preferredSingleOption))
                        {
                            var customCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = pid };
                            customCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = openForPid.InteractionId;
                            customCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = view.StateRevision.ToString(CultureInfo.InvariantCulture);
                            customCmd.OptionIds.Add(preferredSingleOption);
                            var customRes = Session.Submit(customCmd);
                            Assert.That(customRes.Succeeded, Is.True, customRes.Validation?.Reason);
                            return true;
                        }
                        if (rawReq != null &&
                            rawReq.InteractionTypeId == EntrepreneurFlow.ChooseInteraction &&
                            entrepreneurChoices != null &&
                            entrepreneurChoices.TryGetValue(pid, out string preferredEnt) &&
                            openForPid.CandidateIds.Contains(preferredEnt))
                        {
                            var entCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = pid };
                            entCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = openForPid.InteractionId;
                            entCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = view.StateRevision.ToString(CultureInfo.InvariantCulture);
                            entCmd.OptionIds.Add(preferredEnt);
                            var entRes = Session.Submit(entCmd);
                            Assert.That(entRes.Succeeded, Is.True, entRes.Validation?.Reason);
                            return true;
                        }
                        if (rawReq != null &&
                            rawReq.InteractionTypeId == EntrepreneurFlow.FaceInteraction &&
                            preferredFaceCandidates != null)
                        {
                            string matchedFace = openForPid.CandidateIds.FirstOrDefault(preferredFaceCandidates.Contains);
                            if (!string.IsNullOrEmpty(matchedFace))
                            {
                                var faceCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = pid };
                                faceCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = openForPid.InteractionId;
                                faceCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = view.StateRevision.ToString(CultureInfo.InvariantCulture);
                                faceCmd.OptionIds.Add(matchedFace);
                                var faceRes = Session.Submit(faceCmd);
                                Assert.That(faceRes.Succeeded, Is.True, faceRes.Validation?.Reason);
                                return true;
                            }
                        }
                    }

                    if (botController.TryStep(Session, pid, out _, out var botOutcome) && botOutcome != null && botOutcome.Accepted)
                        return true;
                }
                return false;
            }

            public void CompleteSetupThroughEntrance(IDictionary<int, string> entrepreneurChoices, ISet<string> preferredFaceCandidates = null)
            {
                for (int guard = 0; guard < 500; guard++)
                {
                    if (State.Round >= 1 && State.Phase != GamePhase.Entrance && State.Phase != GamePhase.Setup)
                        return;
                    Assert.That(StepWithPolicy(entrepreneurChoices, preferredFaceCandidates), Is.True,
                        "开局与入场推进不应停滞，当前阶段: " + State.Phase + " 回合: " + State.Round);
                }
                Assert.Fail("未能在预算步数内完成开局与入场推进");
            }

            public void Dispose()
            {
                if (ownerGo != null) UnityEngine.Object.DestroyImmediate(ownerGo);
                runtimeType?.GetMethod("ReleaseUnloadedGameplayArtwork", AllFlags)?.Invoke(null, null);
                coreField?.SetValue(null, oldCore);
                gameplayPackField?.SetValue(null, oldGameplayPack);
                repoField?.SetValue(null, oldRepo);
                providerField?.SetValue(null, oldProvider);
                contextField?.SetValue(null, oldContext);
                catalogScope?.Dispose();
            }
        }

        [Test]
        public void SilenceLockTokenAndClementiaBeacon_ProjectToMapTokensViewAndRenderNormalizedSprites()
        {
            using var env = new BootstrappedDiySession(2, 101, ClementiaPackRoot);
            env.CompleteSetupThroughEntrance(new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.clementia.ability.C00",
                [2] = "entrepreneur.ability.A01"
            });
            AdvanceUntilActionWindow(env, 1, 1, null);

            var beaconsOnMap = env.State.ItemZones.Items
                .Where(i => i.DefinitionId == "diy.entrepreneur.clementia.beacon_token" &&
                            !string.IsNullOrEmpty(TokenMovementProfileRegistry.LocationForZone(env.State, i.ZoneId)))
                .ToList();
            Assert.That(beaconsOnMap, Has.Count.EqualTo(3), "Round 1 开始时 3 枚信标均应已随机部署至地图资源点");

            string sharedLoc = env.State.FindPlayer(2).CityLocationId;
            MoveItemForFixture(env.State, beaconsOnMap[0], InfluenceLockRules.TokenZone(env.State, sharedLoc));
            env.Engine.CreateRoot(EffectSpec.Create(
                CharacterContentEffectExecutor.Prefix + "city_lock",
                Object(
                    "apiVersion", NormalizedValue.CreateInteger(1),
                    "player", NormalizedValue.CreateString("2"),
                    "definitionId", NormalizedValue.CreateString("infected.component.influence_lock_token")),
                playerId: 2));
            env.Pump();
            string lockTokenId = env.State.ItemZones.Items.Single(i => i.DefinitionId == "infected.component.influence_lock_token").ItemId;

            var view = GameStateViewProjector.ProjectForPlayer(env.State, 1);
            Assert.That(view.MapTokens.Any(t => t.ItemId == lockTokenId && t.DefinitionId == "infected.component.influence_lock_token" && t.LocationId == sharedLoc), Is.True);
            foreach (var b in beaconsOnMap)
            {
                string bLoc = TokenMovementProfileRegistry.LocationForZone(env.State, b.ZoneId);
                Assert.That(view.MapTokens.Any(t => t.ItemId == b.ItemId && t.DefinitionId == "diy.entrepreneur.clementia.beacon_token" && t.LocationId == bLoc), Is.True);
            }

            var runtimeType = PresentationType("ExternalContentRuntime");
            var getSprite = runtimeType.GetMethod("GetArtworkSprite", AllFlags);
            var lockSprite = (Sprite)getSprite.Invoke(null, new object[] { "component", "infected.component.influence_lock_token" });
            var beaconSprite = (Sprite)getSprite.Invoke(null, new object[] { "component", "diy.entrepreneur.clementia.beacon_token" });
            Assert.That(lockSprite, Is.Not.Null, "赫默影响力锁定指示物贴图必须成功加载");
            Assert.That(beaconSprite, Is.Not.Null, "克莱门莎信标贴图必须成功加载");

            var rootGo = new GameObject("MapTokenUiProbeRoot");
            Sprite gavialDummySprite = null;
            Texture2D gavialTex = null;
            MapDisplayLayout layout = null;
            try
            {
                var uiType = PresentationType("GameplayExpansionUi");
                var mapViewType = PresentationType("MapView");
                var ui = (MonoBehaviour)rootGo.AddComponent(uiType);

                var hostGo = new GameObject("TokenHost", typeof(RectTransform));
                hostGo.transform.SetParent(rootGo.transform, false);
                var tplGo = new GameObject("TokenTextTemplate", typeof(RectTransform), typeof(Text), typeof(Button));
                tplGo.transform.SetParent(rootGo.transform, false);

                gavialTex = new Texture2D(180, 180);
                gavialDummySprite = Sprite.Create(gavialTex, new Rect(0, 0, 180, 180), new Vector2(0.5f, 0.5f), 100f);
                var gavialTplGo = new GameObject("GavialSpriteTemplate", typeof(SpriteRenderer));
                gavialTplGo.transform.SetParent(rootGo.transform, false);
                var gavialSr = gavialTplGo.GetComponent<SpriteRenderer>();
                gavialSr.sprite = gavialDummySprite;
                gavialSr.sortingOrder = 15;
                gavialTplGo.transform.localScale = Vector3.one;

                var mapGo = new GameObject("MapViewProbe", typeof(SpriteRenderer), typeof(MapCoordinateSpace));
                mapGo.transform.SetParent(rootGo.transform, false);
                var mapSr = mapGo.GetComponent<SpriteRenderer>();
                mapSr.sprite = gavialDummySprite;
                var coordSpace = mapGo.GetComponent<MapCoordinateSpace>();
                var mapDef = StaticMapDefinitions.Resolve(env.State.MapId);
                layout = ScriptableObject.CreateInstance<MapDisplayLayout>();
                layout.MapId = env.State.MapId;
                layout.MapSprite = gavialDummySprite;
                layout.Locations = mapDef.Locations.Select((l, idx) => new MapLocationLayoutDefinition
                {
                    LocationId = l.LocationId,
                    NormalizedPosition = new Vector2(0.1f + (idx % 5) * 0.18f, 0.2f + (idx / 5) * 0.25f)
                }).ToList();
                coordSpace.Configure(mapSr, layout, mapGo.transform);

                var mapView = (MonoBehaviour)mapGo.AddComponent(mapViewType);
                mapViewType.GetField("coordinateSpace", AllFlags).SetValue(mapView, coordSpace);

                uiType.GetField("mapTokenHost", AllFlags).SetValue(ui, hostGo.GetComponent<RectTransform>());
                uiType.GetField("mapTokenTemplate", AllFlags).SetValue(ui, tplGo.GetComponent<Text>());
                uiType.GetField("mapGavialTokenTemplate", AllFlags).SetValue(ui, gavialSr);
                uiType.GetField("mapView", AllFlags).SetValue(ui, mapView);

                uiType.GetMethod("RefreshMapTokens", AllFlags).Invoke(ui, new object[] { view });

                var spriteDict = (IDictionary)uiType.GetField("gavialMapTokens", AllFlags).GetValue(ui);
                var textDict = (IDictionary)uiType.GetField("mapTokens", AllFlags).GetValue(ui);
                Assert.That(textDict.Contains(lockTokenId), Is.False, "有贴图的赫默锁区指示物不应再回退为文字按钮");
                Assert.That(spriteDict.Contains(lockTokenId), Is.True);
                Assert.That(spriteDict.Contains(beaconsOnMap[0].ItemId), Is.True);

                var lockVisual = (SpriteRenderer)spriteDict[lockTokenId];
                var beaconVisual = (SpriteRenderer)spriteDict[beaconsOnMap[0].ItemId];
                Assert.That(lockVisual.sprite, Is.SameAs(lockSprite));
                Assert.That(beaconVisual.sprite, Is.SameAs(beaconSprite));

                float lockWorldExtent = Mathf.Max(lockVisual.sprite.bounds.size.x * Mathf.Abs(lockVisual.transform.localScale.x),
                    lockVisual.sprite.bounds.size.y * Mathf.Abs(lockVisual.transform.localScale.y));
                float beaconWorldExtent = Mathf.Max(beaconVisual.sprite.bounds.size.x * Mathf.Abs(beaconVisual.transform.localScale.x),
                    beaconVisual.sprite.bounds.size.y * Mathf.Abs(beaconVisual.transform.localScale.y));
                Assert.That(lockWorldExtent, Is.EqualTo(1.8f).Within(0.01f));
                Assert.That(beaconWorldExtent, Is.EqualTo(1.8f).Within(0.01f));
                Assert.That(lockVisual.transform.position.x, Is.Not.EqualTo(beaconVisual.transform.position.x), "同地块多枚贴图指示物应自动横向错位");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(rootGo);
                if (layout != null) UnityEngine.Object.DestroyImmediate(layout);
                if (gavialDummySprite != null) UnityEngine.Object.DestroyImmediate(gavialDummySprite);
                if (gavialTex != null) UnityEngine.Object.DestroyImmediate(gavialTex);
            }
        }

        [Test]
        public void Clementia_PlacesBeaconsBeforeCityEntrance_AndEnteringBeaconLocationJumpsImmediately()
        {
            var entChoices = new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.clementia.ability.C00",
                [2] = "diy.entrepreneur.emma.ability.E00"
            };

            BootstrappedDiySession matchedEnv = null;
            InteractionRequest entranceReq = null;
            string targetBeaconLoc = null;
            YC.Domain.Items.ItemInstanceState targetBeacon = null;

            for (int trySeed = 201; trySeed <= 220; trySeed++)
            {
                var candidateEnv = new BootstrappedDiySession(2, trySeed, ClementiaPackRoot);
                for (int guard = 0; guard < 200; guard++)
                {
                    entranceReq = candidateEnv.OpenRequests.FirstOrDefault(r =>
                        r.InteractionTypeId == PlayerEntranceEffectExecutor.InteractionTypeId);
                    if (entranceReq != null) break;
                    Assert.That(candidateEnv.StepWithPolicy(entChoices), Is.True);
                }
                Assert.That(entranceReq, Is.Not.Null, "推进至入场阶段应产生首位玩家的入场选点交互");
                Assert.That(candidateEnv.State.Players.All(p => string.IsNullOrEmpty(p.CityLocationId)), Is.True,
                    "首位玩家选入场点前尚无任何移动城市入场");

                var beaconsBeforeEntrance = candidateEnv.State.ItemZones.Items
                    .Where(i => i.DefinitionId == "diy.entrepreneur.clementia.beacon_token")
                    .ToList();
                var locsBeforeEntrance = beaconsBeforeEntrance
                    .Select(b => TokenMovementProfileRegistry.LocationForZone(candidateEnv.State, b.ZoneId))
                    .Where(l => !string.IsNullOrEmpty(l))
                    .ToList();
                Assert.That(locsBeforeEntrance, Has.Count.EqualTo(3),
                    "在移动城市入场前（InitialEnterprisesConfirmed 后），3 枚信标必须已经随机部署在地图资源点上");
                Assert.That(locsBeforeEntrance.Distinct().Count(), Is.EqualTo(3),
                    "入场前随机部署的 3 枚信标必须位于互不相同的资源点");
                Assert.That(locsBeforeEntrance, Is.SubsetOf(OpenLocations(candidateEnv.State)),
                    "入场前部署的信标必须位于已开放的非红区资源点");

                var firstView = GameStateViewProjector.ProjectForPlayer(candidateEnv.State, entranceReq.AnsweringPlayerId);
                Assert.That(firstView.MapTokens.Count(t => t.DefinitionId == "diy.entrepreneur.clementia.beacon_token"), Is.EqualTo(3),
                    "选入场点前玩家地图视图必须已能看到全部 3 枚信标");

                string hitLoc = entranceReq.CandidateIds.FirstOrDefault(c => locsBeforeEntrance.Contains(c));
                if (!string.IsNullOrEmpty(hitLoc))
                {
                    matchedEnv = candidateEnv;
                    targetBeaconLoc = hitLoc;
                    targetBeacon = beaconsBeforeEntrance.Single(b =>
                        TokenMovementProfileRegistry.LocationForZone(candidateEnv.State, b.ZoneId) == hitLoc);
                    break;
                }
                candidateEnv.Dispose();
            }

            Assert.That(matchedEnv, Is.Not.Null, "应在自然随机种子下命中至少一个可入场绿点存在预置信标的开局");
            using (matchedEnv)
            {
                var map = StaticMapDefinitions.Resolve(matchedEnv.State.MapId);
                var enterCmd = new GameCommand
                {
                    CommandId = "enter-on-beacon-" + Guid.NewGuid().ToString("N"),
                    Kind = GameCommandKind.ChooseInitialLocation,
                    PlayerId = entranceReq.AnsweringPlayerId,
                    TargetId = targetBeaconLoc
                };
                enterCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = entranceReq.GetStableInteractionId();
                enterCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] =
                    entranceReq.StateRevision.ToString(CultureInfo.InvariantCulture);

                var enterRes = matchedEnv.Session.Submit(enterCmd);
                Assert.That(enterRes.Succeeded, Is.True, enterRes.Validation?.Reason);

                Assert.That(matchedEnv.State.FindPlayer(entranceReq.AnsweringPlayerId).CityLocationId, Is.EqualTo(targetBeaconLoc),
                    "玩家应允许在有信标的合法入场资源点落放移动城市");

                string jumpedLoc = TokenMovementProfileRegistry.LocationForZone(matchedEnv.State, targetBeacon.ZoneId);
                Assert.That(jumpedLoc, Is.Not.Null.And.Not.Empty);
                Assert.That(jumpedLoc, Is.Not.EqualTo(targetBeaconLoc),
                    "移动城市入场落到有信标的资源点时（甚至早于入场绿事件牌选择前），该信标必须立即跳离落城点");
                var adjacentIds = map.Routes
                    .Where(r => r.FromLocationId == targetBeaconLoc || r.ToLocationId == targetBeaconLoc)
                    .Select(r => r.FromLocationId == targetBeaconLoc ? r.ToLocationId : r.FromLocationId)
                    .ToList();
                Assert.That(adjacentIds, Does.Contain(jumpedLoc), "被入场移动城市顶走的信标必须跳至相邻开放资源点");

                var allBeaconLocsNow = matchedEnv.State.ItemZones.Items
                    .Where(i => i.DefinitionId == "diy.entrepreneur.clementia.beacon_token")
                    .Select(b => TokenMovementProfileRegistry.LocationForZone(matchedEnv.State, b.ZoneId))
                    .ToList();
                Assert.That(allBeaconLocsNow.Distinct().Count(), Is.EqualTo(3), "跳离后 3 枚信标仍不得重叠");
                Assert.That(allBeaconLocsNow, Does.Not.Contain(targetBeaconLoc), "落城点上不得再残留任何信标");

                matchedEnv.CompleteSetupThroughEntrance(entChoices);
                var cityLocsAfterEntrance = matchedEnv.State.Players.Select(p => p.CityLocationId).ToHashSet();
                var beaconLocsAfterEntrance = matchedEnv.State.ItemZones.Items
                    .Where(i => i.DefinitionId == "diy.entrepreneur.clementia.beacon_token")
                    .Select(b => TokenMovementProfileRegistry.LocationForZone(matchedEnv.State, b.ZoneId))
                    .ToList();
                Assert.That(beaconLocsAfterEntrance, Has.Count.EqualTo(3));
                Assert.That(beaconLocsAfterEntrance.Distinct().Count(), Is.EqualTo(3));
                Assert.That(beaconLocsAfterEntrance.Intersect(cityLocsAfterEntrance), Is.Empty,
                    "全员入场结束进入第 1 回合后，任何移动城市所在资源点均不得与信标同格");
            }
        }

        [Test]
        public void EventCardRevealed_PreChoiceHookAndSkipEventCardChoice_SkipsOptionUiAndSurvivesRecovery()
        {
            string diyRoot = Path.GetFullPath(Path.Combine("TestResults", "DIY-SkipEventChoice", Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(diyRoot);
            var packJson = new JObject
            {
                ["format"] = "nomadcity.diy",
                ["schemaVersion"] = 1,
                ["packId"] = "demo.skip_event",
                ["version"] = "1.0.0",
                ["displayName"] = "跳过事件奖励测试包",
                ["author"] = "天箫殒没",
                ["description"] = "测试 EventCardRevealed 前置窗口与 Effect.SkipEventCardChoice",
                ["contentApiVersion"] = 1,
                ["requiredCapabilities"] = new JArray("diy.pack.v1", "diy.rule_bindings.events.v1"),
                ["dependencies"] = new JArray(new JObject { ["packId"] = "core", ["versionRange"] = ">=2.2.0 <3.0.0" }),
                ["expansions"] = new JArray(new JObject
                {
                    ["expansionId"] = "demo.skip_event.exp",
                    ["displayName"] = "跳过事件奖励",
                    ["description"] = "翻开事件牌前置奖励并跳过奖励选择",
                    ["requires"] = new JArray("infected"),
                    ["applicableModes"] = new JArray("entrepreneur"),
                    ["requiredCapabilities"] = new JArray("diy.rule_bindings.events.v1"),
                    ["ruleBindings"] = new JArray(new JObject
                    {
                        ["bindingId"] = "demo.skip_event.on_reveal",
                        ["eventType"] = "EventCardRevealed",
                        ["script"] = "lua/on_reveal.lua",
                        ["version"] = "1.0.0"
                    })
                }),
                ["definitions"] = new JArray(),
                ["setupRecipes"] = new JArray()
            };
            File.WriteAllText(Path.Combine(diyRoot, "pack.json"), packJson.ToString(), new UTF8Encoding(false));
            Directory.CreateDirectory(Path.Combine(diyRoot, "lua"));
            File.WriteAllText(Path.Combine(diyRoot, "lua", "on_reveal.lua"),
                "return function(ctx)\n" +
                "  local who = 'p' .. tostring(ctx.payload.playerId)\n" +
                "  return {\n" +
                "    Effect.GainResource({ recipient = who, resourceType = 'gold_voucher', amount = 6 }),\n" +
                "    Effect.SkipEventCardChoice({ apiVersion = 1, player = who })\n" +
                "  }\n" +
                "end\n",
                new UTF8Encoding(false));

            using var env = new BootstrappedDiySession(2, 202, diyRoot);
            env.CompleteSetupThroughEntrance(new Dictionary<int, string>
            {
                [1] = "entrepreneur.ability.A01",
                [2] = "entrepreneur.ability.D09"
            });

            string unexploredLoc = OpenLocations(env.State).First(lid =>
                !env.State.ItemZones.Items.Any(i => i.TypeId == "core.resource_point_token" &&
                    env.State.ItemZones.Zones.Any(z => z.ZoneId == i.ZoneId &&
                        env.State.ItemZones.Zones.Any(p => p.ZoneId == z.ParentId && p.LocalZoneId == lid))));
            int goldBefore = env.State.FindPlayer(1).Resources.GoldVoucher;

            var resolveSpec = EventCardEffectSpecFactory.Resolve(1, EventColor.Green, unexploredLoc, "", "explore");
            string rootId = env.Engine.CreateRoot(resolveSpec);
            env.Pump();

            var node = env.State.EffectRuntime.EffectNodes.Single(n => n.EffectId == rootId);
            Assert.That(node.Status, Is.EqualTo(EffectNodeStatus.Completed), "调用 SkipEventCardChoice 后不应弹出奖励选择交互，应直接完成");
            Assert.That(Text(node.NormalizedResult, "outcome"), Is.EqualTo("choice_skipped"));
            Assert.That(env.State.FindPlayer(1).Resources.GoldVoucher, Is.EqualTo(goldBefore + 6), "EventCardRevealed 前置奖励应已入账");
            Assert.That(env.OpenRequests.Any(r => r.InteractionTypeId == "event_card.choose_option"), Is.False);

            var recovered = HostRecoveryService.Recover(env.Session.CreateHostArchive(), env.Registry);
            Assert.That(recovered.Succeeded, Is.True, recovered.Diagnostic);
        }

        [Test]
        public void MagallanAndClementiaPacks_ParseCompilePresentationAndBootstrapTogether()
        {
            var magSnap = DiyPackSnapshot.Load(MagallanPackRoot);
            var clemSnap = DiyPackSnapshot.Load(ClementiaPackRoot);
            Assert.That(magSnap.Manifest.Author, Does.Contain("天箫殒没"));
            Assert.That(clemSnap.Manifest.Author, Does.Contain("天箫殒没"));

            using var env = new BootstrappedDiySession(3, 303, MagallanPackRoot, ClementiaPackRoot);
            Assert.That(env.ActivePresentation, Is.Not.Null, "两套 DIY 企业家包的 schemaVersion:2 转译文案与图标必须全部通过编译");

            env.CompleteSetupThroughEntrance(new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.magallan.ability.V00",
                [2] = "diy.entrepreneur.clementia.ability.C00",
                [3] = "entrepreneur.ability.A01"
            });

            string p1Supply = FindZone(env.State, "supply", 1).ZoneId;
            string reserveZone = FindZone(env.State, "reserve").ZoneId;
            var supplyTenglong = env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && i.ZoneId == p1Supply).ToList();
            var reserveTenglong = env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && i.ZoneId == reserveZone).ToList();
            Assert.That(supplyTenglong, Has.Count.EqualTo(5));
            Assert.That(reserveTenglong, Has.Count.EqualTo(20));
            Assert.That(reserveTenglong.All(i => i.OriginalSupplyZoneId == p1Supply), Is.True);

            var beacons = env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.clementia.beacon_token").ToList();
            Assert.That(beacons, Has.Count.EqualTo(3));
            var beaconLocs = beacons.Select(b => TokenMovementProfileRegistry.LocationForZone(env.State, b.ZoneId)).ToList();
            Assert.That(beaconLocs.All(l => !string.IsNullOrEmpty(l)), Is.True);
            Assert.That(beaconLocs.Distinct().Count(), Is.EqualTo(3));
            foreach (string loc in beaconLocs)
                Assert.That(env.State.Players.Any(p => p.CityLocationId == loc), Is.False, "信标不得放置在有移动城市的资源点");

            var recovered = HostRecoveryService.Recover(env.Session.CreateHostArchive(), env.Registry);
            Assert.That(recovered.Succeeded, Is.True, recovered.Diagnostic);
        }

        [Test]
        public void MagallanRules_V1ABuildFlip_DroneCapAndRetire()
        {
            using var env = new BootstrappedDiySession(2, 404, MagallanPackRoot);
            env.CompleteSetupThroughEntrance(new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.magallan.ability.V00",
                [2] = "entrepreneur.ability.A01"
            });

            AdvanceUntilActionWindow(env, 1, 1, new HashSet<string> { "diy.entrepreneur.magallan.candidate.V1A" });
            env.State.FindPlayer(1).Resources.GoldVoucher = 30;
            env.State.FindPlayer(1).Resources.Originium = 10;
            env.State.FindPlayer(1).Resources.Iron = 10;
            env.State.FindPlayer(1).Resources.OriginiumShard = 10;
            env.State.FindPlayer(1).Resources.PureOriginium = 10;

            var viewBeforeBuild = GameStateViewProjector.ProjectForPlayer(env.State, 1);
            Assert.That(viewBeforeBuild.RequiresAuthoritativeMainBuild, Is.True, "V1A 生效时主行动建设应启用权威流程");
            var beginCmd = new GameCommand { Kind = GameCommandKind.BuildFacility, PlayerId = 1 };
            beginCmd.Parameters[BuildFacilityCommandHandler.BeginEffectSelectionParameter] = "true";
            var beginRes = env.Session.Submit(beginCmd);
            Assert.That(beginRes.Succeeded, Is.True, beginRes.Validation?.Reason);
            env.Pump();

            var revealedZone = env.State.ItemZones.Zones.Single(z => z.LocalZoneId == "revealed_facilities");
            var revealedCards = env.State.ItemZones.Items.Where(i => i.ZoneId == revealedZone.ZoneId).Select(i => i.ItemId).ToList();
            Assert.That(revealedCards, Has.Count.EqualTo(2), "FacilityBuildStarting 应从设施牌堆顶翻开 2 张设施卡");

            for (int guard = 0; guard < 30 && env.OpenRequests.Count > 0; guard++)
            {
                Assert.That(env.StepWithPolicy(preferredSingleOption: revealedCards[0]), Is.True);
            }
            Assert.That(env.State.ItemZones.Items.Where(i => i.ZoneId == revealedZone.ZoneId), Is.Empty, "未建设的翻开牌应已放回设施卡牌堆顶");
            var deckZone = FindZone(env.State, "facility_deck");
            var deckOrder = env.State.ItemZones.Orders.Single(o => o.ZoneId == deckZone.ZoneId).ItemIds;
            Assert.That(deckOrder[0], Is.EqualTo(revealedCards[1]), "剩下的翻开设施卡应回到设施卡牌堆最顶部");

            string retiredZone = FindZone(env.State, "retired").ZoneId;
            var infService = new InfluenceService(new MapQueryService(StaticMapDefinitions.Resolve(env.State.MapId)));
            for (int i = 0; i < 3; i++)
            {
                var legalSlots = infService.GetLegalPlacementSlotIds(env.State, ItemSubjectRef.Player(1), "entrepreneur.gang_marker");
                Assert.That(legalSlots, Is.Not.Empty, "前 3 个无人机放置前应有合法影响力槽位");
                string slot = legalSlots[0];
                string pid = env.Engine.CreateRoot(InfluenceEffectSpecFactory.PlaceInfluence(
                    1, slot, "test", new RuleSubjectReference { SubjectType = "player", PlayerId = 1 }, "other_intrinsic_flow", "", "entrepreneur.gang_marker"));
                env.Pump();
                var pNode = env.State.EffectRuntime.EffectNodes.Single(n => n.EffectId == pid);
                Assert.That(pNode.Status, Is.EqualTo(EffectNodeStatus.Completed));
            }
            var placedDrones = env.State.ItemZones.Items
                .Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" &&
                            env.State.ItemZones.Zones.Single(z => z.ZoneId == i.ZoneId).TemplateId == "core.zone.influence_slots")
                .Select(i => i.ItemId).ToList();
            Assert.That(placedDrones, Has.Count.EqualTo(3));

            string fourthId = env.Engine.CreateRoot(InfluenceEffectSpecFactory.PlaceInfluence(
                1, "", "test", new RuleSubjectReference { SubjectType = "player", PlayerId = 1 }, "other_intrinsic_flow", "", "entrepreneur.gang_marker"));
            env.Pump();
            var fourthNode = env.State.EffectRuntime.EffectNodes.Single(n => n.EffectId == fourthId);
            Assert.That(Value(fourthNode.NormalizedResult, "changed")?.BooleanValue, Is.Not.True, "默认最多 3 个腾龙同时作为影响力");

            env.Engine.CreateRoot(InfluenceEffectSpecFactory.RemoveInfluence(1, placedDrones[0], "test_remove"));
            env.Pump();
            Assert.That(env.State.ItemZones.Items.Single(i => i.ItemId == placedDrones[0]).ZoneId, Is.EqualTo(retiredZone),
                "被移除的无人机必须进入游戏盒退场区 box_retired");
        }

        [Test]
        public void MagallanRules_V1ABuildCancelRestoresDeckTopWithoutReorderPrompt_WhileSupplyBuildPromptsOrder()
        {
            using var env = new BootstrappedDiySession(2, 405, MagallanPackRoot);
            env.CompleteSetupThroughEntrance(new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.magallan.ability.V00",
                [2] = "entrepreneur.ability.A01"
            });

            AdvanceUntilActionWindow(env, 1, 1, new HashSet<string> { "diy.entrepreneur.magallan.candidate.V1A" });
            env.State.FindPlayer(1).Resources.GoldVoucher = 30;
            env.State.FindPlayer(1).Resources.Originium = 10;
            env.State.FindPlayer(1).Resources.Iron = 10;
            env.State.FindPlayer(1).Resources.OriginiumShard = 10;
            env.State.FindPlayer(1).Resources.PureOriginium = 10;

            var deckZone = FindZone(env.State, "facility_deck");
            var deckOrderBefore = env.State.ItemZones.Orders.Single(o => o.ZoneId == deckZone.ZoneId).ItemIds.ToList();
            Assert.That(deckOrderBefore.Count, Is.GreaterThanOrEqualTo(2));
            string origTop0 = deckOrderBefore[0];
            string origTop1 = deckOrderBefore[1];

            var beginCmd = new GameCommand { Kind = GameCommandKind.BuildFacility, PlayerId = 1 };
            beginCmd.Parameters[BuildFacilityCommandHandler.BeginEffectSelectionParameter] = "true";
            var beginRes = env.Session.Submit(beginCmd);
            Assert.That(beginRes.Succeeded, Is.True, beginRes.Validation?.Reason);
            env.Pump();

            var revealedZone = env.State.ItemZones.Zones.Single(z => z.LocalZoneId == "revealed_facilities");
            var revealedCards = env.State.ItemZones.Items.Where(i => i.ZoneId == revealedZone.ZoneId).Select(i => i.ItemId).ToList();
            Assert.That(revealedCards, Is.EquivalentTo(new[] { origTop0, origTop1 }), "翻开的 2 张设施卡应为原设施牌堆顶前 2 张");

            var buildReq = env.OpenRequests.Single(r => r.AnsweringPlayerId == 1);
            Assert.That(buildReq.AllowDecline, Is.True, "主行动建设面板选择应允许取消");
            Assert.That(env.Engine.TrySubmitInteraction(buildReq.GetStableInteractionId(), 1, buildReq.StateRevision,
                NormalizedValue.CreateBoolean(false), out string declineReason), Is.True, declineReason);
            env.Pump();

            Assert.That(env.OpenRequests, Is.Empty, "取消建设后不得弹出改牌序（V1A.return_order.prompt）或其他多余交互");
            Assert.That(env.State.ItemZones.Items.Where(i => i.ZoneId == revealedZone.ZoneId), Is.Empty, "取消建设后翻开区应清空");
            var deckOrderAfterCancel = env.State.ItemZones.Orders.Single(o => o.ZoneId == deckZone.ZoneId).ItemIds;
            Assert.That(deckOrderAfterCancel[0], Is.EqualTo(origTop0), "取消建设后牌堆顶第 1 张应保持原序");
            Assert.That(deckOrderAfterCancel[1], Is.EqualTo(origTop1), "取消建设后牌堆顶第 2 张应保持原序");
            Assert.That(env.State.FindPlayer(1).ActedMainActionThisTurn, Is.False, "取消建设不应消耗主行动");

            // 再测一次实际建设常规供应槽设施：此时剩 2 张翻开牌，必须弹出改牌序选择
            var beginCmd2 = new GameCommand { Kind = GameCommandKind.BuildFacility, PlayerId = 1 };
            beginCmd2.Parameters[BuildFacilityCommandHandler.BeginEffectSelectionParameter] = "true";
            Assert.That(env.Session.Submit(beginCmd2).Succeeded, Is.True);
            env.Pump();

            var supplySlotZoneIds = env.State.ItemZones.Zones
                .Where(z => z.TemplateId == "core.zone.facility_supply_slot")
                .Select(z => z.ZoneId).ToHashSet();
            var buildReq2 = env.OpenRequests.Single(r => r.AnsweringPlayerId == 1);
            var regularSupplyCards = buildReq2.CandidateIds
                .Where(id => env.State.ItemZones.Items.Any(i => i.ItemId == id && supplySlotZoneIds.Contains(i.ZoneId)))
                .ToList();
            Assert.That(regularSupplyCards, Is.Not.Empty, "应存在可建设的常规供应槽设施");

            bool preparedRegular = false;
            foreach (string cardId in regularSupplyCards)
            {
                var cardItem = env.State.ItemZones.Items.Single(i => i.ItemId == cardId);
                foreach (string payMode in new[] { "gold", "resources" })
                {
                    var prepCmd = new GameCommand
                    {
                        CommandId = "prep-regular-build-" + Guid.NewGuid().ToString("N"),
                        Kind = GameCommandKind.PreparePaymentDraft,
                        PlayerId = 1,
                        TargetId = cardId,
                        Parameters = new Dictionary<string, string>
                        {
                            ["operation"] = "prepare_effect_build",
                            ["selectionOwnerEffectId"] = buildReq2.OwnerEffectId,
                            ["selectionInteractionId"] = buildReq2.GetStableInteractionId(),
                            ["selectionCandidateSetId"] = buildReq2.CandidateSetId,
                            ["selectionCandidateSetVersion"] = buildReq2.CandidateSetVersion.ToString(CultureInfo.InvariantCulture),
                            ["expectedRevision"] = buildReq2.StateRevision.ToString(CultureInfo.InvariantCulture),
                            ["paymentMode"] = payMode,
                            ["expectedSourceZoneId"] = cardItem.ZoneId
                        }
                    };
                    if (env.Session.Submit(prepCmd).Succeeded)
                    {
                        preparedRegular = true;
                        break;
                    }
                }
                if (preparedRegular) break;
            }
            Assert.That(preparedRegular, Is.True, "玩家资源充裕时应能为至少一张常规供应槽设施准备费用");
            env.Pump();

            bool sawReorderPrompt = false;
            var seenPrompts = new List<string>();
            for (int guard = 0; guard < 30 && env.OpenRequests.Count > 0; guard++)
            {
                var req = env.OpenRequests.First();
                seenPrompts.Add(req.InteractionTypeId + ":" + req.PromptKey);
                if (req.PromptKey == "diy.entrepreneur:magallan.V1A.return_order.prompt")
                {
                    sawReorderPrompt = true;
                    Assert.That(req.CandidateIds, Has.Count.EqualTo(2));
                    env.AnswerOption(req, req.CandidateIds[0]);
                    env.Pump();
                    continue;
                }
                if (req.InteractionTypeId == "effect.resource.payment_confirmation")
                {
                    env.AnswerOption(req, req.CandidateIds.Contains("pay") ? "pay" : req.CandidateIds[0]);
                    env.Pump();
                    continue;
                }
                Assert.That(env.StepWithPolicy(), Is.True);
                env.Pump();
            }
            Assert.That(sawReorderPrompt, Is.True,
                "实际建造常规供应槽设施并剩 2 张翻开牌时，应弹出 V1A 改牌序选择，实际交互序列=" + string.Join(" -> ", seenPrompts));
            Assert.That(env.State.ItemZones.Items.Where(i => i.ZoneId == revealedZone.ZoneId), Is.Empty);
        }

        [Test]
        public void MagallanRules_DroneRemovalBypassesDorothyTacticIntoBoxRetired_IncludingConcurrentAndReplace()
        {
            using var env = new BootstrappedDiySession(2, 406, MagallanPackRoot);
            env.CompleteSetupThroughEntrance(new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.magallan.ability.V00",
                [2] = "entrepreneur.ability.A01"
            });

            AdvanceUntilActionWindow(env, 1, 1, new HashSet<string> { "diy.entrepreneur.magallan.candidate.V1A" });

            // 将多萝西放入玩家 1 持续区并确认其计谋订阅生效
            var dorothy = env.State.ItemZones.Items.FirstOrDefault(i => i.DefinitionId == "operator.dorothy");
            Assert.That(dorothy, Is.Not.Null, "企业扩展对局中应存在多萝西角色牌实例");
            var persistentZone = env.State.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.character_persistent" && z.OwnerPlayerId == 1);
            MoveItemForFixture(env.State, dorothy, persistentZone.ZoneId);
            dorothy.ControllerSubject = ItemSubjectRef.Player(1);
            var dorothyMarkersZone = env.State.ItemZones.Zones.Single(z => z.ParentId == dorothy.ItemId && z.LocalZoneId == "markers");
            Assert.That(CharacterLifecycleService.IsSubscriptionActive(env.State, dorothy.ItemId, "operator.dorothy.tactic"), Is.True,
                "多萝西在持续区时其计谋应处于激活状态");

            string retiredZone = FindZone(env.State, "retired").ZoneId;
            var infService = new InfluenceService(new MapQueryService(StaticMapDefinitions.Resolve(env.State.MapId)));
            var legalSlots = infService.GetLegalPlacementSlotIds(env.State, ItemSubjectRef.Player(1), "entrepreneur.gang_marker");
            Assert.That(legalSlots.Count, Is.GreaterThanOrEqualTo(3));

            string drone1 = PlacePlayerDroneForFixture(env.State, 1, legalSlots[0]);
            string drone2 = PlacePlayerDroneForFixture(env.State, 1, legalSlots[1]);
            string normalCube = PlacePlayerCubeForFixture(env.State, 1, legalSlots[2]);

            // 1. 本地顺序：移除无人机 -> 多萝西不弹窗，无人机直接回 box_retired，且可正常存读档恢复
            env.Engine.CreateRoot(InfluenceEffectSpecFactory.RemoveInfluence(1, drone1, "test_remove_drone_1"));
            env.Pump();
            Assert.That(env.OpenRequests, Is.Empty, "多萝西计谋在场时移除无人机也不应弹出存牌选择");
            Assert.That(env.State.ItemZones.Items.Single(i => i.ItemId == drone1).ZoneId, Is.EqualTo(retiredZone),
                "无人机 1 被移除后必须直接进入游戏盒退场区 box_retired");
            Assert.That(env.State.ItemZones.Items.Count(i => i.ZoneId == dorothyMarkersZone.ZoneId), Is.EqualTo(0),
                "多萝西牌上不应截留无人机");
            var recoveredAfterRemove = HostRecoveryService.Recover(env.Session.CreateHostArchive(), env.Registry);
            Assert.That(recoveredAfterRemove.Succeeded, Is.True, "强制离场进盒后存档恢复必须通过: " + recoveredAfterRemove.Diagnostic);

            // 2. 替换无人机 -> 同样直接回 box_retired，不给多萝西弹窗
            env.Engine.CreateRoot(InfluenceEffectSpecFactory.ReplaceInfluence(2, drone2, "test_replace_drone_2",
                new RuleSubjectReference { SubjectType = "player", PlayerId = 2 }, "other_intrinsic_flow"));
            env.Pump();
            Assert.That(env.OpenRequests, Is.Empty, "多萝西计谋在场时替换无人机也不应弹出存牌选择");
            Assert.That(env.State.ItemZones.Items.Single(i => i.ItemId == drone2).ZoneId, Is.EqualTo(retiredZone),
                "无人机 2 被替换后必须直接进入游戏盒退场区 box_retired");

            // 3. 并发联机模式对手普通移除无人机 -> 不得因旁路漏回盒，必须直接进 box_retired
            env.State.RuleConfiguration.PlayerStageSchedulingMode = PlayerStageSchedulingMode.Concurrent;
            var moreSlots = infService.GetLegalPlacementSlotIds(env.State, ItemSubjectRef.Player(1), "entrepreneur.gang_marker");
            string drone3 = PlacePlayerDroneForFixture(env.State, 1, moreSlots[0]);
            env.Engine.CreateRoot(InfluenceEffectSpecFactory.RemoveInfluence(2, drone3, "test_concurrent_remove_drone_3"));
            env.Pump();
            Assert.That(env.OpenRequests, Is.Empty, "并发模式对手移除无人机时多萝西也不应弹窗");
            Assert.That(env.State.ItemZones.Items.Single(i => i.ItemId == drone3).ZoneId, Is.EqualTo(retiredZone),
                "并发模式对手移除无人机后必须直接进入游戏盒退场区 box_retired");
            env.State.RuleConfiguration.PlayerStageSchedulingMode = PlayerStageSchedulingMode.Sequential;

            // 4. 对照：移除麦哲伦的普通玩家标记 -> 多萝西计谋仍正常弹出存牌选择
            env.Engine.CreateRoot(InfluenceEffectSpecFactory.RemoveInfluence(1, normalCube, "test_remove_normal_cube"));
            env.Pump();
            Assert.That(env.OpenRequests.Any(r => r.PromptKey == "operator.dorothy.store"), Is.True,
                "移除麦哲伦普通玩家标记时，多萝西计谋应正常弹出存牌选择");
        }

        [Test]
        public void MagallanRevision_V1B_V3ABC_V5A_V7A_AllSixBalanceChangesWorkEndToEnd()
        {
            var entChoices = new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.magallan.ability.V00",
                [2] = "entrepreneur.ability.A01"
            };

            // 1. V1B + V3A + V5A + V7A 路径验证
            using (var env = new BootstrappedDiySession(2, 611, MagallanPackRoot))
            {
                var faces = new HashSet<string>
                {
                    "diy.entrepreneur.magallan.candidate.V1B",
                    "diy.entrepreneur.magallan.candidate.V3A",
                    "diy.entrepreneur.magallan.candidate.V5A",
                    "diy.entrepreneur.magallan.candidate.V7A"
                };
                env.CompleteSetupThroughEntrance(entChoices, faces);
                AdvanceUntilActionWindow(env, 1, 1, faces);

                // --- 验证 1B·全域测绘：翻开事件牌后按最短路得金券，且追加 1 次 [调度] ---
                string unexploredLoc = OpenLocations(env.State).First(lid =>
                    !env.State.ItemZones.Items.Any(i => i.TypeId == "core.resource_point_token" &&
                        env.State.ItemZones.Zones.Any(z => z.ZoneId == i.ZoneId &&
                            env.State.ItemZones.Zones.Any(p => p.ZoneId == z.ParentId && p.LocalZoneId == lid))));
                int goldBefore1B = env.State.FindPlayer(1).Resources.GoldVoucher;
                string resolveRoot = env.Engine.CreateRoot(EventCardEffectSpecFactory.Resolve(1, EventColor.Green, unexploredLoc, "", "explore"));
                env.Pump();

                bool sawDispatchMove = false;
                var seen1B = new List<string>();
                for (int guard = 0; guard < 30 && env.OpenRequests.Count > 0; guard++)
                {
                    var req = env.OpenRequests.First();
                    seen1B.Add($"{req.InteractionTypeId}@P{req.AnsweringPlayerId}({req.PromptKey})");
                    if (req.AnsweringPlayerId == 1 &&
                        (req.PromptKey.StartsWith("effect.influence.move.", StringComparison.Ordinal) ||
                         req.InteractionTypeId.StartsWith("effect.influence.move", StringComparison.Ordinal)))
                    {
                        sawDispatchMove = true;
                        Assert.That(env.State.FindPlayer(1).Resources.GoldVoucher, Is.GreaterThanOrEqualTo(goldBefore1B),
                            "V1B 翻开事件牌后应在调度前结算最短路金券收益");
                    }
                    if (req.PromptKey == "event_card.choose_option")
                    {
                        env.AnswerOption(req, req.CandidateIds[0]);
                        env.Pump();
                        continue;
                    }
                    Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
                    env.Pump();
                }
                var rootKids = env.State.EffectRuntime.EffectNodes
                    .Where(n => n.ParentEffectId == resolveRoot || env.State.EffectRuntime.EffectNodes.Any(p => p.ParentEffectId == resolveRoot && n.ParentEffectId == p.EffectId))
                    .Select(n => $"{n.EffectTypeId}({n.Status}:{n.FailureReason}:{n.SourceId})").ToList();
                var p1Infs = env.State.Map.Influences.Where(i => i.PlayerId == 1).Select(i => $"{i.InfluenceId}@{i.LocationId}/{i.RouteId}").ToList();
                var goldAfter1B = env.State.FindPlayer(1).Resources.GoldVoucher;
                Assert.That(sawDispatchMove, Is.True,
                    $"V1B 翻开事件牌后末尾必须追加 1 次 [调度] 交互 | gold={goldBefore1B}->{goldAfter1B} | seen={string.Join(",", seen1B)} | p1Infs={string.Join(",", p1Infs)} | kids={string.Join(",", rootKids)}");
                Assert.That(env.State.EffectRuntime.EffectNodes.Single(n => n.EffectId == resolveRoot).Status, Is.EqualTo(EffectNodeStatus.Completed));

                // --- 验证 3A·高效制冷：快速行动仅放 1 机（无普通影响力选择与调度），收尾每 2 相邻格得 2 金 ---
                AdvanceUntilActionWindow(env, 3, 1, faces);
                var v3aAction = env.Registry.QueryActions(env.State, 1).Single(a =>
                    a.SourceRef.AuthorizedPlayerId == 1 && a.ActionId == "diy.entrepreneur.magallan.V3A.quick");
                // 确保场上无人机未满上限以便直接放置
                string p1Supply = FindZone(env.State, "supply", 1).ZoneId;
                var infZones = env.State.ItemZones.Zones.Where(z => z.TemplateId == "core.zone.influence_slots").Select(z => z.ZoneId).ToHashSet();
                foreach (var d in env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)).ToList())
                    MoveItemForFixture(env.State, d, p1Supply);

                Assert.That(env.Session.Submit(AbilityActionCommand.Create(1, v3aAction)).Succeeded, Is.True);
                env.Pump();
                bool sawPlaceSlot = false;
                bool sawOldChoiceOrMove = false;
                for (int guard = 0; guard < 15 && env.OpenRequests.Count > 0; guard++)
                {
                    var req = env.OpenRequests.First();
                    if (req.PromptKey == "diy.entrepreneur:magallan.place_choice.prompt" ||
                        req.PromptKey.StartsWith("effect.influence.move.", StringComparison.Ordinal) ||
                        req.InteractionTypeId.StartsWith("effect.influence.move", StringComparison.Ordinal))
                        sawOldChoiceOrMove = true;
                    if (req.PromptKey.StartsWith("effect.influence.place.", StringComparison.Ordinal) ||
                        req.InteractionTypeId.StartsWith("effect.influence.place", StringComparison.Ordinal))
                        sawPlaceSlot = true;
                    Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
                    env.Pump();
                }
                Assert.That(sawPlaceSlot, Is.True, "V3A 快速行动应直接进入放置 1 个无人机");
                Assert.That(sawOldChoiceOrMove, Is.False, "V3A 快速行动不应再弹出普通部署二选一或追加调度");

                // 精确测算 V3A 收尾：只留 1 枚无人机在已知度数 >= 2 的开放资源点，验证收益为 pairs * 2 而非 pairs * 3
                foreach (var d in env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)).ToList())
                    MoveItemForFixture(env.State, d, p1Supply);
                var map = StaticMapDefinitions.Resolve(env.State.MapId);
                var openSet = OpenLocations(env.State).ToHashSet();
                string probeLoc = openSet.First(lid =>
                    map.Routes.Count(r => (r.FromLocationId == lid || r.ToLocationId == lid) && openSet.Contains(r.FromLocationId) && openSet.Contains(r.ToLocationId)) >= 2);
                int adjOpenRouteCount = map.Routes.Count(r =>
                    (r.FromLocationId == probeLoc || r.ToLocationId == probeLoc) && openSet.Contains(r.FromLocationId) && openSet.Contains(r.ToLocationId));
                int expectedV3AGold = (adjOpenRouteCount / 2) * 2;
                Assert.That(expectedV3AGold, Is.GreaterThanOrEqualTo(2));
                // 清空该地块槽位并放入 1 枚无人机
                foreach (var occ in env.State.ItemZones.Items.Where(i => i.SlotId == InfluenceService.GetLocationSlotId(probeLoc, 0)).ToList())
                    MoveItemForFixture(env.State, occ, !string.IsNullOrEmpty(occ.OriginalSupplyZoneId) ? occ.OriginalSupplyZoneId : FindZone(env.State, "supply", occ.OwnerSubject.PlayerId).ZoneId);
                PlacePlayerDroneForFixture(env.State, 1, InfluenceService.GetLocationSlotId(probeLoc, 0));

                int goldBeforeV3ACleanup = env.State.FindPlayer(1).Resources.GoldVoucher;
                env.Registry.Register("fixture.magallan.v3a.cleanup", ctx => EffectStepResult.Completed().AddEvent(
                    new EffectEventRequest { EventType = "PlayerCleanupStarted", PlayerId = 1, OwnerNodeId = ctx.Node.EffectId, SourceEffectId = ctx.Node.EffectId }));
                env.Engine.CreateRoot(EffectSpec.Create("fixture.magallan.v3a.cleanup", playerId: 1));
                env.Pump();
                Assert.That(env.State.FindPlayer(1).Resources.GoldVoucher - goldBeforeV3ACleanup, Is.EqualTo(expectedV3AGold),
                    $"V3A 收尾每 2 个相邻格应给 2 金券（相邻={adjOpenRouteCount}，期望={expectedV3AGold}，不应再给 3 金）");

                // --- 验证 5A·绝境调度：盖牌阶段 1 至纯源石 -> 3 腾龙（且与 V00.cover 同窗无 ID 冲突，移除无人机仍进盒） ---
                AdvanceUntilActionWindow(env, 5, 1, faces);
                env.State.FindPlayer(1).Resources.PureOriginium = 2;
                env.State.FindPlayer(1).Resources.GoldVoucher = 10;
                // 推进至第 6 回合盖牌阶段触发 V00.cover 与 V5A.runtime
                bool sawV5ACoverPrompt = false;
                int pureBeforeV5A = -1;
                int supplyTenglongBeforeCover = -1;
                bool answeredV5ACover = false;
                bool answeredV00Cover = false;
                for (int guard = 0; guard < 1500; guard++)
                {
                    if (env.State.Round == 6 && env.State.Phase == GamePhase.ActionRound1)
                        break;
                    var v5aReq = env.OpenRequests.FirstOrDefault(r =>
                        r.AnsweringPlayerId == 1 && r.Presentation?.Prompt?.Key == "diy.entrepreneur:magallan.V5A.cover.condition");
                    if (v5aReq != null)
                    {
                        sawV5ACoverPrompt = true;
                        if (supplyTenglongBeforeCover < 0)
                            supplyTenglongBeforeCover = env.State.ItemZones.Items.Count(i => i.ZoneId == p1Supply && i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker");
                        pureBeforeV5A = env.State.FindPlayer(1).Resources.PureOriginium;
                        var okCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                        okCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = v5aReq.GetStableInteractionId();
                        okCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = v5aReq.StateRevision.ToString(CultureInfo.InvariantCulture);
                        okCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "true";
                        Assert.That(env.Session.Submit(okCmd).Succeeded, Is.True);
                        answeredV5ACover = true;
                        continue;
                    }
                    var v00Req = env.OpenRequests.FirstOrDefault(r =>
                        r.AnsweringPlayerId == 1 && r.Presentation?.Prompt?.Key == "diy.entrepreneur:magallan.V00.cover.condition");
                    if (v00Req != null)
                    {
                        if (supplyTenglongBeforeCover < 0)
                            supplyTenglongBeforeCover = env.State.ItemZones.Items.Count(i => i.ZoneId == p1Supply && i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker");
                        var okCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                        okCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = v00Req.GetStableInteractionId();
                        okCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = v00Req.StateRevision.ToString(CultureInfo.InvariantCulture);
                        okCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "true";
                        Assert.That(env.Session.Submit(okCmd).Succeeded, Is.True);
                        answeredV00Cover = true;
                        continue;
                    }
                    var payReq = env.OpenRequests.FirstOrDefault(r => r.AnsweringPlayerId == 1 && r.CandidateIds.Contains("pay"));
                    if (payReq != null)
                    {
                        env.AnswerOption(payReq, "pay");
                        continue;
                    }
                    Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
                }
                Assert.That(sawV5ACoverPrompt && answeredV5ACover, Is.True, "第 6 回合盖牌阶段必须触发 V5A 支付 1 至纯源石换 3 腾龙");
                Assert.That(env.State.FindPlayer(1).Resources.PureOriginium, Is.EqualTo(pureBeforeV5A - 1), "V5A 应精确扣除 1 至纯源石");
                int supplyTenglongAfterCover = env.State.ItemZones.Items.Count(i => i.ZoneId == p1Supply && i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker");
                int expectedGain = answeredV00Cover ? 4 : 3;
                Assert.That(supplyTenglongAfterCover - supplyTenglongBeforeCover, Is.EqualTo(expectedGain),
                    "V5A 盖牌支付 1 至纯源石应将 3 个腾龙放入玩家供应区，且与 V00.cover 并存时无实例 ID 冲突");

                // 验证激活 V5A 且本回合触发过盖牌后，被移除的无人机依然回 box_retired（不再改回供应区）
                string retiredZone = FindZone(env.State, "retired").ZoneId;
                var infService = new InfluenceService(new MapQueryService(map));
                var freeSlot = infService.GetLegalPlacementSlotIds(env.State, ItemSubjectRef.Player(1), "entrepreneur.gang_marker").First();
                string testDrone = PlacePlayerDroneForFixture(env.State, 1, freeSlot);
                env.Engine.CreateRoot(InfluenceEffectSpecFactory.RemoveInfluence(1, testDrone, "test_v5a_retire"));
                env.Pump();
                Assert.That(env.State.ItemZones.Items.Single(i => i.ItemId == testDrone).ZoneId, Is.EqualTo(retiredZone),
                    "V5A 改版后不再拦截无人机回盒，被移除无人机仍应进入 box_retired");

                // --- 验证 7A·越过群山：删除快速行动与行动槽，解除游戏盒腾龙得分上限 ---
                AdvanceUntilActionWindow(env, 7, 1, faces);
                Assert.That(env.Registry.QueryActions(env.State, 1).Any(a => a.ActionId == "diy.entrepreneur.magallan.V7A.quick"), Is.False,
                    "V7A 改版后必须彻底删除快速行动");
                Assert.That(env.State.ItemZones.Zones.Any(z => z.LocalZoneId == "track_V7A"), Is.False,
                    "V7A 改版后不应再创建行动指示槽 track_V7A");

                // 推进至第 8 回合收尾阶段，将场上无人机置为 2 个并将 9 个腾龙放入 box_retired，随后走真实终局计分验证 2 + 3 = 5 VP（打破原 2 VP 上限）
                bool preparedForFinal = false;
                for (int guard = 0; guard < 1500; guard++)
                {
                    if (env.State.Round == 8 && env.State.Phase == GamePhase.FinalScoring && env.State.FinalScoring?.IsResolved == true)
                        break;
                    if (!preparedForFinal && env.State.Round == 8 && env.State.Phase == GamePhase.ActionRound2)
                    {
                        foreach (var d in env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)).ToList())
                            MoveItemForFixture(env.State, d, p1Supply);
                        var v7aSlots = infService.GetLegalPlacementSlotIds(env.State, ItemSubjectRef.Player(1), "entrepreneur.gang_marker").Take(2).ToList();
                        Assert.That(v7aSlots, Has.Count.EqualTo(2));
                        PlacePlayerDroneForFixture(env.State, 1, v7aSlots[0]);
                        PlacePlayerDroneForFixture(env.State, 1, v7aSlots[1]);
                        var nonBoardTenglong = env.State.ItemZones.Items
                            .Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && !infZones.Contains(i.ZoneId))
                            .ToList();
                        Assert.That(nonBoardTenglong.Count, Is.GreaterThanOrEqualTo(9));
                        string reserveZone = FindZone(env.State, "reserve").ZoneId;
                        for (int i = 0; i < nonBoardTenglong.Count; i++)
                            MoveItemForFixture(env.State, nonBoardTenglong[i], i < 9 ? retiredZone : reserveZone);
                        preparedForFinal = true;
                    }
                    Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
                }
                Assert.That(preparedForFinal, Is.True, "应进入第 8 回合收尾并布置 V7A 终局计分局面");
                Assert.That(env.State.FinalScoring?.IsResolved, Is.True, "第 8 回合真实终局计分应顺利完成");

                int finalDrones = env.State.ItemZones.Items.Count(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId));
                int finalRetired = env.State.ItemZones.Items.Count(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && i.ZoneId == retiredZone);
                Assert.That(finalRetired, Is.GreaterThanOrEqualTo(9), "终局时游戏盒中应至少有 9 个腾龙以验证突破原 2VP 上限");
                int expectedV7AScore = finalDrones + (finalRetired / 3);
                Assert.That(finalRetired / 3, Is.GreaterThanOrEqualTo(3));

                var v7aFinalResolveNode = env.State.EffectRuntime.EffectNodes.Single(n =>
                    n.EffectTypeId == AbilitySourceEffectExecutor.TypeId &&
                    Text(n.NormalizedArguments, "abilityId") == "diy.entrepreneur.magallan.V7A.final");
                var v7aGainNode = env.State.EffectRuntime.EffectNodes.Single(n =>
                    n.ParentEffectId == v7aFinalResolveNode.EffectId &&
                    n.EffectTypeId == "effect.score.gain");
                Assert.That(Value(v7aGainNode.NormalizedArguments, "amount")?.IntegerValue, Is.EqualTo(expectedV7AScore),
                    $"V7A 真实终局计分：{finalDrones} 无人机 + 游戏盒 {finalRetired} 腾龙 ({finalRetired / 3}VP，无上限) 应合计获得 {expectedV7AScore}VP");
            }

            // 2. V3B·激光开采：快速行动费用由 4 金上调至 6 金
            using (var env = new BootstrappedDiySession(2, 612, MagallanPackRoot))
            {
                var facesB = new HashSet<string>
                {
                    "diy.entrepreneur.magallan.candidate.V1A",
                    "diy.entrepreneur.magallan.candidate.V3B"
                };
                env.CompleteSetupThroughEntrance(entChoices, facesB);
                AdvanceUntilActionWindow(env, 3, 1, facesB);

                string p1Supply = FindZone(env.State, "supply", 1).ZoneId;
                var infZones = env.State.ItemZones.Zones.Where(z => z.TemplateId == "core.zone.influence_slots").Select(z => z.ZoneId).ToHashSet();
                foreach (var d in env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)).ToList())
                    MoveItemForFixture(env.State, d, p1Supply);

                // 持有 5 金券时应不足以支付 6 金券
                env.State.FindPlayer(1).Resources.GoldVoucher = 5;
                var v3bOpt = env.Registry.QueryActions(env.State, 1).Single(a =>
                    a.SourceRef.AuthorizedPlayerId == 1 && a.ActionId == "diy.entrepreneur.magallan.V3B.quick");
                Assert.That(env.Session.Submit(AbilityActionCommand.Create(1, v3bOpt)).Succeeded, Is.True);
                env.Pump();
                for (int guard = 0; guard < 10 && env.OpenRequests.Count > 0; guard++)
                {
                    var req = env.OpenRequests.First();
                    if (req.Presentation?.Prompt?.Key == "diy.entrepreneur:magallan.V3B.quick.condition")
                    {
                        if (req.CandidateIds.Contains("pay"))
                        {
                            var payCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                            payCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = req.GetStableInteractionId();
                            payCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = req.StateRevision.ToString(CultureInfo.InvariantCulture);
                            payCmd.OptionIds.Add("pay");
                            Assert.That(env.Session.Submit(payCmd).Succeeded, Is.False, "仅 5 金券时不应允许提交 V3B 6 金支付");
                        }
                        if (req.CandidateIds.Contains("decline"))
                        {
                            env.AnswerOption(req, "decline");
                            continue;
                        }
                        var decCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                        decCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = req.GetStableInteractionId();
                        decCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = req.StateRevision.ToString(CultureInfo.InvariantCulture);
                        decCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "false";
                        Assert.That(env.Session.Submit(decCmd).Succeeded, Is.True);
                        continue;
                    }
                    Assert.That(env.StepWithPolicy(entChoices, facesB), Is.True);
                }
                Assert.That(env.State.FindPlayer(1).Resources.GoldVoucher, Is.EqualTo(5), "仅 5 金券时不应支付成功 V3B 的 6 金快速行动");
                Assert.That(env.State.ItemZones.Items.Count(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)), Is.EqualTo(0),
                    "仅 5 金券时不应放置无人机");

                // 推进至第 4 回合重置行动槽，持有 6 金券时应精确扣 6 金并放置 1 无人机
                AdvanceUntilActionWindow(env, 4, 1, facesB);
                foreach (var d in env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)).ToList())
                    MoveItemForFixture(env.State, d, p1Supply);
                env.State.FindPlayer(1).Resources.GoldVoucher = 6;
                var v3bOpt2 = env.Registry.QueryActions(env.State, 1).Single(a =>
                    a.SourceRef.AuthorizedPlayerId == 1 && a.ActionId == "diy.entrepreneur.magallan.V3B.quick");
                Assert.That(env.Session.Submit(AbilityActionCommand.Create(1, v3bOpt2)).Succeeded, Is.True);
                env.Pump();
                for (int guard = 0; guard < 15 && env.OpenRequests.Count > 0; guard++)
                {
                    var req = env.OpenRequests.First();
                    if (req.CandidateIds.Contains("pay"))
                    {
                        env.AnswerOption(req, "pay");
                        continue;
                    }
                    if (req.Presentation?.Prompt?.Key == "diy.entrepreneur:magallan.V3B.quick.condition")
                    {
                        var okCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                        okCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = req.GetStableInteractionId();
                        okCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = req.StateRevision.ToString(CultureInfo.InvariantCulture);
                        okCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "true";
                        Assert.That(env.Session.Submit(okCmd).Succeeded, Is.True);
                        continue;
                    }
                    Assert.That(env.StepWithPolicy(entChoices, facesB), Is.True);
                }
                Assert.That(env.State.FindPlayer(1).Resources.GoldVoucher, Is.EqualTo(0), "V3B 快速行动应精确支付 6 金券");
                Assert.That(env.State.ItemZones.Items.Count(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)), Is.EqualTo(1),
                    "支付 6 金券后应放置 1 个无人机");
            }

            // 3. V3C·武装打击：快速行动不再获得 5 金券，也不再提供普通部署二选一，仅放置 1 无人机
            using (var env = new BootstrappedDiySession(2, 613, MagallanPackRoot))
            {
                var facesC = new HashSet<string>
                {
                    "diy.entrepreneur.magallan.candidate.V1A",
                    "diy.entrepreneur.magallan.candidate.V3C"
                };
                env.CompleteSetupThroughEntrance(entChoices, facesC);
                AdvanceUntilActionWindow(env, 3, 1, facesC);

                string p1Supply = FindZone(env.State, "supply", 1).ZoneId;
                var infZones = env.State.ItemZones.Zones.Where(z => z.TemplateId == "core.zone.influence_slots").Select(z => z.ZoneId).ToHashSet();
                foreach (var d in env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)).ToList())
                    MoveItemForFixture(env.State, d, p1Supply);

                int goldBefore3C = env.State.FindPlayer(1).Resources.GoldVoucher;
                var v3cOpt = env.Registry.QueryActions(env.State, 1).Single(a =>
                    a.SourceRef.AuthorizedPlayerId == 1 && a.ActionId == "diy.entrepreneur.magallan.V3C.quick");
                Assert.That(env.Session.Submit(AbilityActionCommand.Create(1, v3cOpt)).Succeeded, Is.True);
                env.Pump();
                bool sawPlaceSlot = false;
                bool sawOldChoice = false;
                for (int guard = 0; guard < 15 && env.OpenRequests.Count > 0; guard++)
                {
                    var req = env.OpenRequests.First();
                    if (req.PromptKey == "diy.entrepreneur:magallan.place_choice.prompt") sawOldChoice = true;
                    if (req.PromptKey.StartsWith("effect.influence.place.", StringComparison.Ordinal) ||
                        req.InteractionTypeId.StartsWith("effect.influence.place", StringComparison.Ordinal)) sawPlaceSlot = true;
                    Assert.That(env.StepWithPolicy(entChoices, facesC), Is.True);
                    env.Pump();
                }
                Assert.That(sawPlaceSlot, Is.True, "V3C 快速行动应直接进入放置 1 个无人机");
                Assert.That(sawOldChoice, Is.False, "V3C 快速行动不应再弹出普通部署二选一");
                Assert.That(env.State.FindPlayer(1).Resources.GoldVoucher, Is.EqualTo(goldBefore3C), "V3C 快速行动不应再额外获得 5 金券");
                Assert.That(env.State.ItemZones.Items.Count(i => i.DefinitionId == "diy.entrepreneur.magallan.tenglong_marker" && infZones.Contains(i.ZoneId)), Is.EqualTo(1));
            }
        }

        [Test]
        public void ClementiaVsMagallan_RoadCrossingExpulsion_ChainRemovalFailureUnderV7A_AndC7AScoring()
        {
            using var env = new BootstrappedDiySession(2, 505, ClementiaPackRoot, MagallanPackRoot);
            var preferredFaces = new HashSet<string>
            {
                "diy.entrepreneur.clementia.candidate.C1A",
                "diy.entrepreneur.clementia.candidate.C3A",
                "diy.entrepreneur.clementia.candidate.C5A",
                "diy.entrepreneur.clementia.candidate.C7A",
                "diy.entrepreneur.magallan.candidate.V1A",
                "diy.entrepreneur.magallan.candidate.V3A",
                "diy.entrepreneur.magallan.candidate.V5A",
                "diy.entrepreneur.magallan.candidate.V7A"
            };
            env.CompleteSetupThroughEntrance(new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.clementia.ability.C00",
                [2] = "diy.entrepreneur.magallan.ability.V00"
            }, preferredFaces);

            AdvanceUntilActionWindow(env, 1, 1, preferredFaces);
            var map = StaticMapDefinitions.Resolve(env.State.MapId);
            var mapQuery = new MapQueryService(map);

            string clemCityLoc = env.State.FindPlayer(1).CityLocationId;
            var traversedRoute = map.Routes.First(r =>
                (r.FromLocationId == clemCityLoc || r.ToLocationId == clemCityLoc) &&
                OpenLocations(env.State).Contains(r.FromLocationId) &&
                OpenLocations(env.State).Contains(r.ToLocationId) &&
                !env.State.Map.RoadRouteIds.Contains(r.RouteId));
            string destLoc = traversedRoute.FromLocationId == clemCityLoc ? traversedRoute.ToLocationId : traversedRoute.FromLocationId;

            var infZones = env.State.ItemZones.Zones.Where(z => z.TemplateId == "core.zone.influence_slots").Select(z => z.ZoneId).ToHashSet();
            string p1Supply = FindZone(env.State, "supply", 1).ZoneId;
            string p2Supply = FindZone(env.State, "supply", 2).ZoneId;
            foreach (var cube in env.State.ItemZones.Items.Where(i => infZones.Contains(i.ZoneId)).ToList())
            {
                string backZone = !string.IsNullOrEmpty(cube.OriginalSupplyZoneId)
                    ? cube.OriginalSupplyZoneId
                    : (cube.OwnerSubject.PlayerId == 1 ? p1Supply : p2Supply);
                MoveItemForFixture(env.State, cube, backZone);
            }

            var roadRoute = map.Routes.First(r =>
                r.RouteId != traversedRoute.RouteId &&
                (r.FromLocationId == clemCityLoc || r.ToLocationId == clemCityLoc) &&
                OpenLocations(env.State).Contains(r.FromLocationId) &&
                OpenLocations(env.State).Contains(r.ToLocationId));
            string acrossRoadLoc = roadRoute.FromLocationId == clemCityLoc ? roadRoute.ToLocationId : roadRoute.FromLocationId;

            var roadZone = env.State.ItemZones.Zones.Single(z =>
                z.TemplateId == "core.zone.route_road" &&
                env.State.ItemZones.Zones.Single(p => p.ZoneId == z.ParentId).LocalZoneId == roadRoute.RouteId);
            var reserveRoad = env.State.ItemZones.Items.FirstOrDefault(i => i.TypeId == "core.road_token" && i.ZoneId != roadZone.ZoneId);
            if (reserveRoad != null)
            {
                MoveItemForFixture(env.State, reserveRoad, roadZone.ZoneId);
            }
            else if (!env.State.Map.RoadRouteIds.Contains(roadRoute.RouteId))
            {
                env.Engine.CreateRoot(EffectSpec.Create(
                    LuaDomainEffectTypeIds.PlaceRoad,
                    Object(
                        "apiVersion", NormalizedValue.CreateInteger(1),
                        "player", NormalizedValue.CreateString("1"),
                        "routeId", NormalizedValue.CreateString(roadRoute.RouteId)),
                    playerId: 1));
                env.Pump();
            }
            Assert.That(env.State.Map.RoadRouteIds, Does.Contain(roadRoute.RouteId));

            if (env.State.FindPlayer(2).CityLocationId == acrossRoadLoc ||
                env.State.FindPlayer(2).CityLocationId == destLoc)
            {
                string safeCityLoc = OpenLocations(env.State).First(l =>
                    l != acrossRoadLoc && l != clemCityLoc && l != destLoc && l != env.State.FindPlayer(1).CityLocationId);
                MoveMobileCityForFixture(env.State, 2, safeCityLoc);
            }
            var beacons = env.State.ItemZones.Items.Where(i => i.DefinitionId == "diy.entrepreneur.clementia.beacon_token").ToList();
            string reserveZone = FindZone(env.State, "reserve").ZoneId;
            MoveItemForFixture(env.State, beacons[0], InfluenceLockRules.TokenZone(env.State, acrossRoadLoc));
            MoveItemForFixture(env.State, beacons[1], reserveZone);
            MoveItemForFixture(env.State, beacons[2], reserveZone);

            // 1. 跨越公路（跨过公路把对面资源点当作相邻目标，公路算 1 步）链式驱离验证
            string routeSlot = InfluenceService.GetRouteSlotId(traversedRoute.RouteId, 0);
            PlacePlayerCubeForFixture(env.State, 2, routeSlot);
            PlacePlayerCubeForFixture(env.State, 2, InfluenceService.GetLocationSlotId(clemCityLoc, 0));
            PlacePlayerCubeForFixture(env.State, 2, InfluenceService.GetLocationSlotId(clemCityLoc, 1));

            env.Engine.CreateRoot(CityMoveEffectSpecFactory.Move(1, destLoc, waiveBaseCost: true, consumeMainAction: false));
            env.Pump();
            for (int guard = 0; guard < 30 && env.OpenRequests.Count > 0; guard++)
            {
                Assert.That(env.StepWithPolicy(preferredSingleOption: traversedRoute.RouteId), Is.True);
                env.Pump();
            }

            Assert.That(env.State.Map.Influences.Count(x => x.RouteId == traversedRoute.RouteId), Is.EqualTo(0), "经过航道上的影响力应已被驱离");
            Assert.That(env.State.Map.Influences.Count(x => x.LocationId == acrossRoadLoc), Is.EqualTo(1),
                "clemCityLoc 满位被链式驱离的影响力应跨过公路直接移入对面资源点 acrossRoadLoc");

            // 2. 自然推进至第 7 回合激活真实 C7A 与 V7A，在麦哲伦 V7A 保护下验证链式驱离“移除失败 -> 上游子进入放入失败分支”
            AdvanceUntilActionWindow(env, 7, 1, preferredFaces);
            if (env.State.FindPlayer(2).CityLocationId == acrossRoadLoc ||
                env.State.FindPlayer(2).CityLocationId == clemCityLoc ||
                env.State.FindPlayer(2).CityLocationId == destLoc)
            {
                string safeCityLoc = OpenLocations(env.State).First(l =>
                    l != acrossRoadLoc && l != clemCityLoc && l != destLoc && l != env.State.FindPlayer(1).CityLocationId);
                MoveMobileCityForFixture(env.State, 2, safeCityLoc);
            }
            MoveMobileCityForFixture(env.State, 1, clemCityLoc);
            var extraRoadOnTraversed = env.State.ItemZones.Items.FirstOrDefault(i =>
                i.TypeId == "core.road_token" &&
                env.State.ItemZones.Zones.Single(z => z.ZoneId == i.ZoneId).TemplateId == "core.zone.route_road" &&
                env.State.ItemZones.Zones.Single(p => p.ZoneId == env.State.ItemZones.Zones.Single(z => z.ZoneId == i.ZoneId).ParentId).LocalZoneId == traversedRoute.RouteId);
            if (extraRoadOnTraversed != null) MoveItemForFixture(env.State, extraRoadOnTraversed, reserveZone);
            if (!env.State.Map.RoadRouteIds.Contains(roadRoute.RouteId))
            {
                var rToken = env.State.ItemZones.Items.First(i => i.TypeId == "core.road_token");
                MoveItemForFixture(env.State, rToken, roadZone.ZoneId);
            }

            foreach (var cube in env.State.ItemZones.Items.Where(i => infZones.Contains(i.ZoneId)).ToList())
            {
                string backZone = !string.IsNullOrEmpty(cube.OriginalSupplyZoneId)
                    ? cube.OriginalSupplyZoneId
                    : (cube.OwnerSubject.PlayerId == 1 ? p1Supply : p2Supply);
                MoveItemForFixture(env.State, cube, backZone);
            }
            MoveItemForFixture(env.State, beacons[0], InfluenceLockRules.TokenZone(env.State, acrossRoadLoc));
            MoveItemForFixture(env.State, beacons[1], reserveZone);
            MoveItemForFixture(env.State, beacons[2], reserveZone);

            var farLocs = OpenLocations(env.State).Where(l => l != clemCityLoc && l != destLoc && l != acrossRoadLoc).Take(3).ToList();
            for (int i = 0; i < 3; i++)
                PlacePlayerDroneForFixture(env.State, 2, InfluenceService.GetLocationSlotId(farLocs[i], 0));

            PlacePlayerCubeForFixture(env.State, 2, InfluenceService.GetLocationSlotId(acrossRoadLoc, 0));
            PlacePlayerCubeForFixture(env.State, 2, InfluenceService.GetLocationSlotId(acrossRoadLoc, 1));
            string mid1 = PlacePlayerCubeForFixture(env.State, 1, InfluenceService.GetLocationSlotId(clemCityLoc, 0));
            string mid2 = PlacePlayerCubeForFixture(env.State, 1, InfluenceService.GetLocationSlotId(clemCityLoc, 1));
            string incoming = PlacePlayerCubeForFixture(env.State, 1, routeSlot);

            env.Engine.CreateRoot(CityMoveEffectSpecFactory.Move(1, destLoc, waiveBaseCost: true, consumeMainAction: false));
            env.Pump();
            for (int guard = 0; guard < 30 && env.OpenRequests.Count > 0; guard++)
            {
                Assert.That(env.StepWithPolicy(preferredSingleOption: traversedRoute.RouteId), Is.True);
                env.Pump();
            }

            Assert.That(env.State.Map.Influences.Count(x => x.LocationId == acrossRoadLoc), Is.EqualTo(2),
                "受麦哲伦 V7A 保护的信标处非无人机影响力不得被驱离移除");
            int midRemaining = new[] { mid1, mid2 }.Count(id => env.State.Map.Influences.Any(x => x.InfluenceId == id));
            Assert.That(midRemaining, Is.EqualTo(1), "链式驱离的中间子因下游信标处子受 V7A 保护移除失败，应进入放入失败分支被移除且不退回原位");
            Assert.That(env.State.Map.Influences.Any(x => x.InfluenceId == incoming && x.LocationId == clemCityLoc), Is.True,
                "中间子被移除腾空后，上游被驱离子应移入该腾空格");

            // 3. 验证克莱门莎 C7A 区块控制修正（scoringModifiers.v1）
            var scoring = new ScoringModifierQueryService(mapQuery, env.Registry);
            var snapshot = scoring.BuildControlSnapshot(env.State, "c7a-control-check");
            string cityRegion = map.Locations.Single(l => l.LocationId == env.State.FindPlayer(1).CityLocationId).RegionId;
            string beaconRegion = map.Locations.Single(l => l.LocationId == acrossRoadLoc).RegionId;
            var cityRegSnap = snapshot.Regions.Single(r => r.RegionId == cityRegion);
            var beaconRegSnap = snapshot.Regions.Single(r => r.RegionId == beaconRegion);
            int expectedCityBonus = cityRegion == beaconRegion ? 2 : 1;
            Assert.That(cityRegSnap.InfluenceModifiers.Where(m => m.PlayerId == 1).Sum(m => m.Delta), Is.EqualTo(expectedCityBonus));
            Assert.That(beaconRegSnap.InfluenceCounts[1], Is.GreaterThanOrEqualTo(1), "C7A 在有信标的区块即使无己方实体也视为有 1 额外影响力");
        }

        [Test]
        public void FullHeadlessMatch_MagallanAndClementia_CompletesAll8RoundsAndMidMatchRecovery()
        {
            using var env = new BootstrappedDiySession(2, 808, MagallanPackRoot, ClementiaPackRoot);
            var entrepreneurChoices = new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.magallan.ability.V00",
                [2] = "diy.entrepreneur.clementia.ability.C00"
            };
            env.CompleteSetupThroughEntrance(entrepreneurChoices);

            bool didMidGameRecovery = false;
            for (int step = 0; step < 3000; step++)
            {
                if (env.State.Round == 8 && env.State.Phase == GamePhase.FinalScoring && env.State.FinalScoring?.IsResolved == true)
                    break;

                Assert.That(env.State.EffectRuntime.Status, Is.Not.EqualTo(EffectRuntimeStatus.PausedFault),
                    env.FormatFaultDiagnostic());

                if (!didMidGameRecovery && env.State.Round == 5 && env.State.Phase == GamePhase.ActionRound1)
                {
                    var recovered = HostRecoveryService.Recover(env.Session.CreateHostArchive(), env.Registry);
                    Assert.That(recovered.Succeeded, Is.True, "第 5 回合含 Lua memory 与双 DIY 企业家状态的存档恢复必须成功: " + recovered.Diagnostic);
                    Assert.That(RuleStateDigestService.Compute(recovered.State), Is.EqualTo(RuleStateDigestService.Compute(env.State)));
                    didMidGameRecovery = true;
                }

                Assert.That(env.StepWithPolicy(entrepreneurChoices), Is.True,
                    "无头整局策略推进不应停滞，当前回合=" + env.State.Round + " 阶段=" + env.State.Phase);
            }

            Assert.That(didMidGameRecovery, Is.True, "整局应已推进过第 5 回合并完成中途存档恢复校验");
            Assert.That(env.State.Round, Is.EqualTo(8));
            Assert.That(env.State.Phase, Is.EqualTo(GamePhase.FinalScoring));
            Assert.That(env.State.FinalScoring?.IsResolved, Is.True,
                "麦哲伦与克莱门莎同局 8 回合无头整局应完整推进至终局计分完成");
        }

        [Test]
        public void EmmaRules_E00SixChooseOne_E1ACoopTracksAndRewards_E3ACleanupNonStacking()
        {
            var manifest = DiyPackManifest.Parse(JObject.Parse(File.ReadAllText(Path.Combine(EmmaPackRoot, "pack.json"), Encoding.UTF8)));
            Assert.That(manifest.Author, Does.Contain("nicol"), "合并后的企业家DIY包作者栏须包含 nicol");

            using var env = new BootstrappedDiySession(3, 901, EmmaPackRoot);
            var entChoices = new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.emma.ability.E00",
                [2] = "entrepreneur.ability.A01",
                [3] = "entrepreneur.ability.D09"
            };
            var faces = new HashSet<string>
            {
                "diy.entrepreneur.emma.candidate.E1A",
                "diy.entrepreneur.emma.candidate.E3A"
            };

            // 1. 推进至 E00 专属合作企业 6 选 1 窗口（包含未发出企业板与对手弃选企业板）
            InteractionRequest exclusiveChoiceReq = null;
            for (int guard = 0; guard < 300; guard++)
            {
                exclusiveChoiceReq = env.OpenRequests.FirstOrDefault(r =>
                    r.AnsweringPlayerId == 1 && r.PromptKey == "diy.entrepreneur:emma.E00.choose_exclusive.prompt");
                if (exclusiveChoiceReq != null) break;
                Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
            }
            Assert.That(exclusiveChoiceReq, Is.Not.Null, "初始企业确认后应弹出艾玛 E00 专属合作企业选择窗口");
            Assert.That(exclusiveChoiceReq.CandidateIds, Has.Count.EqualTo(6),
                "官方 10 家企业扣除场上 4 家初始企业后，剩余合作企业池应为 6 选 1（含对手弃掉的候选板）");

            // 挑选一家非科室型普通企业（如雷神工业／喀兰贸易／黑钢国际／企鹅物流）避免科室额外分支干扰断言
            string chosenExclusiveId = exclusiveChoiceReq.CandidateIds
                .FirstOrDefault(cid =>
                {
                    var b = env.State.ItemZones.Items.Single(i => i.ItemId == cid);
                    var def = env.Registry.EnterpriseDefinitions.FindEnterprise(b.DefinitionId);
                    return def != null && def.DepartmentRewardPolicy != "active_department" && def.DefinitionId != "infected.enterprise.rhodes_island";
                }) ?? exclusiveChoiceReq.CandidateIds[0];
            env.AnswerOption(exclusiveChoiceReq, chosenExclusiveId);

            // 完成放置 0 级标记但尚未进入第 1 回合选面时，核对场上 5 家企业与合作轨道状态
            var entQuery = new EnterpriseStateQuery(env.Registry.EnterpriseDefinitions);
            for (int guard = 0; guard < 20 && entQuery.GetLevel(env.State, 1, chosenExclusiveId) < 0; guard++)
                env.StepWithPolicy(entChoices, faces);

            string entDisplayZone = FindZone(env.State, "enterprises").ZoneId;
            var activeBoards = env.State.ItemZones.Items.Where(i => i.ZoneId == entDisplayZone).ToList();
            Assert.That(activeBoards, Has.Count.EqualTo(5), "场上企业合作区应有 4 家初始企业 + 1 家艾玛专属合作企业（共 5 家）");
            var exclusiveBoard = activeBoards.Single(i => i.ItemId == chosenExclusiveId);
            Assert.That(exclusiveBoard.OwnerSubject.Kind, Is.EqualTo(ItemSubjectKind.Player));
            Assert.That(exclusiveBoard.OwnerSubject.PlayerId, Is.EqualTo(1));
            Assert.That(entQuery.GetLevel(env.State, 1, chosenExclusiveId), Is.EqualTo(0), "艾玛本人应在专属合作企业 0 级位置拥有 1 个玩家标记");
            Assert.That(entQuery.GetLevel(env.State, 2, chosenExclusiveId), Is.EqualTo(EnterpriseStateQuery.MissingCooperationLevel),
                "未选 E1B 时其他玩家在专属合作企业轨道上应无玩家标记（-1）");
            Assert.That(entQuery.GetLevel(env.State, 3, chosenExclusiveId), Is.EqualTo(EnterpriseStateQuery.MissingCooperationLevel));

            // 2. 完成入场并进入第 1 回合（选 E1A：专属企业升 1 级 + 发动企业特效 + 获得 1 岩 1 碎 1 铁）
            AdvanceUntilActionWindow(env, 1, 1, faces);
            Assert.That(entQuery.GetLevel(env.State, 1, chosenExclusiveId), Is.GreaterThanOrEqualTo(1),
                "E1A 立即效果应已将艾玛在专属合作企业的等级提高至少 1 级");

            // 验证 E1A 持续效果 1：艾玛再提高 1 级专属合作企业等级 -> 获得 1 岩 1 碎 1 铁
            var p1ResBefore = env.State.FindPlayer(1).Resources.Clone();
            string upSelfRootId = env.Engine.CreateRoot(EnterpriseEffectExecutor.UpgradeSpec(1, chosenExclusiveId, 1));
            env.Pump();
            for (int guard = 0; guard < 30 && env.OpenRequests.Count > 0; guard++)
                Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
            var upSelfRoot = env.State.EffectRuntime.EffectNodes.Single(n => n.EffectId == upSelfRootId);
            Assert.That(upSelfRoot.Status, Is.EqualTo(EffectNodeStatus.Completed));
            Assert.That(env.State.FindPlayer(1).Resources.Originium, Is.GreaterThanOrEqualTo(p1ResBefore.Originium + 1));
            Assert.That(env.State.FindPlayer(1).Resources.OriginiumShard, Is.GreaterThanOrEqualTo(p1ResBefore.OriginiumShard + 1));
            Assert.That(env.State.FindPlayer(1).Resources.Iron, Is.GreaterThanOrEqualTo(p1ResBefore.Iron + 1));

            // 验证 E1A 持续效果 2：玩家 2 提高 1 级非专属合作企业等级 -> 玩家 2 获得 ChooseResources(amount=1)
            string nonExclusiveId = activeBoards.First(b => b.ItemId != chosenExclusiveId && entQuery.GetLevel(env.State, 2, b.ItemId) < 5).ItemId;
            var p2ResBefore = env.State.FindPlayer(2).Resources.Clone();
            env.Engine.CreateRoot(EnterpriseEffectExecutor.UpgradeSpec(2, nonExclusiveId, 1));
            env.Pump();
            InteractionRequest p2ChooseResReq = null;
            for (int guard = 0; guard < 30; guard++)
            {
                p2ChooseResReq = env.OpenRequests.FirstOrDefault(r =>
                    r.AnsweringPlayerId == 2 && r.AnswerSchema == "resource_allocation");
                if (p2ChooseResReq != null) break;
                if (env.OpenRequests.Count == 0) break;
                Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
            }
            Assert.That(p2ChooseResReq, Is.Not.Null, "其他玩家提高非专属合作企业等级时，应由该升级玩家本人回答 1 个基础资源选择");
            var allocCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 2 };
            allocCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = p2ChooseResReq.GetStableInteractionId();
            allocCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = p2ChooseResReq.StateRevision.ToString(CultureInfo.InvariantCulture);
            allocCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "Iron=1";
            Assert.That(env.Session.Submit(allocCmd).Succeeded, Is.True);
            Assert.That(env.State.FindPlayer(2).Resources.Iron, Is.GreaterThanOrEqualTo(p2ResBefore.Iron + 1));

            // 3. 推进至第 3 回合选 E3A（电铲采掘），指定发放企业合作标记给玩家 2，并验证持有多枚标记在收尾阶段不叠加次数
            for (int guard = 0; guard < 1200; guard++)
            {
                var grantReq = env.OpenRequests.FirstOrDefault(r =>
                    r.AnsweringPlayerId == 1 && r.PromptKey == "diy.entrepreneur:emma.E3A.grant.prompt");
                if (grantReq != null)
                {
                    env.AnswerOption(grantReq, "p2");
                    break;
                }
                Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
            }
            string p2RewardZone = env.State.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.player_rewards" && z.OwnerPlayerId == 2).ZoneId;
            var p2Tokens = env.State.ItemZones.Items.Where(i =>
                i.ZoneId == p2RewardZone && i.DefinitionId == "diy.entrepreneur.emma.award.cooperation_token").ToList();
            Assert.That(p2Tokens, Has.Count.EqualTo(1), "E3A 应将 1 枚企业合作标记放入玩家 2 的玩家奖励区");

            // 额外再给玩家 2 放入第 2 枚企业合作标记，验证收尾阶段不叠加次数
            var extraCoopToken = GameStateCloneService.DeepClone(p2Tokens[0]);
            extraCoopToken.ItemId = p2Tokens[0].ItemId + "_extra";
            env.State.ItemZones.Items.Add(extraCoopToken);
            Assert.That(env.State.ItemZones.Items.Count(i =>
                i.ZoneId == p2RewardZone && i.DefinitionId == "diy.entrepreneur.emma.award.cooperation_token"), Is.EqualTo(2));

            // 给玩家 2 充足源岩，推进到玩家 2 的收尾窗口，验证只弹出 1 次 E3A 收尾条件确认且升级候选不含专属合作企业
            env.State.FindPlayer(2).Resources.Originium = 10;
            int e3aPromptsForP2 = 0;
            for (int guard = 0; guard < 600; guard++)
            {
                if (env.State.Round > 3) break;
                var p2CleanupCond = env.OpenRequests.FirstOrDefault(r =>
                    r.AnsweringPlayerId == 2 &&
                    r.Presentation?.Prompt?.Key == "diy.entrepreneur:emma.E3A.cleanup.condition");
                if (p2CleanupCond != null)
                {
                    e3aPromptsForP2++;
                    var acceptCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 2 };
                    acceptCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = p2CleanupCond.GetStableInteractionId();
                    acceptCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = p2CleanupCond.StateRevision.ToString(CultureInfo.InvariantCulture);
                    acceptCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "true";
                    Assert.That(env.Session.Submit(acceptCmd).Succeeded, Is.True);

                    var upReq = env.OpenRequests.FirstOrDefault(r => r.AnsweringPlayerId == 2 && r.InteractionTypeId == "enterprise.upgrade");
                    if (upReq != null)
                    {
                        Assert.That(upReq.CandidateIds, Does.Not.Contain(chosenExclusiveId), "E3A 收尾升级候选必须排除艾玛的专属合作企业");
                        env.AnswerOption(upReq, upReq.CandidateIds[0]);
                    }
                    continue;
                }
                Assert.That(env.StepWithPolicy(entChoices, faces), Is.True);
            }
            Assert.That(e3aPromptsForP2, Is.EqualTo(1), "玩家 2 持有 2 枚企业合作标记时，单回合收尾阶段也只能触发 1 次 E3A 兑换（不叠加次数）");
        }

        [Test]
        public void EmmaRules_E1BJointTracks_E5AAndE5B_E7ACrossLicenseAndE7BCluster()
        {
            // 分支一：验证 E1B 联合开发轨道落子 + E5B 每回合两次触发 + E7B 降级产出与终局计分
            using (var env = new BootstrappedDiySession(2, 902, EmmaPackRoot))
            {
                var entChoices = new Dictionary<int, string>
                {
                    [1] = "diy.entrepreneur.emma.ability.E00",
                    [2] = "entrepreneur.ability.A01"
                };
                var facesB = new HashSet<string>
                {
                    "diy.entrepreneur.emma.candidate.E1B",
                    "diy.entrepreneur.emma.candidate.E3B",
                    "diy.entrepreneur.emma.candidate.E5B",
                    "diy.entrepreneur.emma.candidate.E7B"
                };

                env.CompleteSetupThroughEntrance(entChoices, facesB);
                AdvanceUntilActionWindow(env, 1, 1, facesB);

                string entDisplayZone = FindZone(env.State, "enterprises").ZoneId;
                var exclusiveBoard = env.State.ItemZones.Items.Single(i =>
                    i.ZoneId == entDisplayZone && i.OwnerSubject.Kind == ItemSubjectKind.Player && i.OwnerSubject.PlayerId == 1);
                var entQuery = new EnterpriseStateQuery(env.Registry.EnterpriseDefinitions);
                Assert.That(entQuery.GetLevel(env.State, 1, exclusiveBoard.ItemId), Is.EqualTo(2),
                    "E1B 立即效果应将艾玛在专属合作企业的等级升至 2 级");
                Assert.That(entQuery.GetLevel(env.State, 2, exclusiveBoard.ItemId), Is.EqualTo(0),
                    "E1B 立即效果应将其他玩家的 1 个玩家标记放在专属合作企业的 0 级位置");
                string p2UpRootId = env.Engine.CreateRoot(EnterpriseEffectExecutor.UpgradeSpec(2, exclusiveBoard.ItemId, 1));
                env.Pump();
                while (env.OpenRequests.Count > 0) Assert.That(env.StepWithPolicy(entChoices, facesB), Is.True);
                Assert.That(entQuery.GetLevel(env.State, 2, exclusiveBoard.ItemId), Is.GreaterThanOrEqualTo(1),
                    "放置 0 级标记后，其他玩家即可正常升级专属合作企业");

                // 推进至第 5 回合验证 E5B（每回合两次：专属合作企业的企业特效被触发后 -> 获得合计 3 个基础资源）
                AdvanceUntilActionWindow(env, 5, 1, facesB);
                if (entQuery.GetLevel(env.State, 1, exclusiveBoard.ItemId) < 3)
                {
                    env.Engine.CreateRoot(EnterpriseEffectExecutor.UpgradeSpec(1, exclusiveBoard.ItemId, 1));
                    env.Pump();
                    while (env.OpenRequests.Count > 0) Assert.That(env.StepWithPolicy(entChoices, facesB), Is.True);
                }

                int e5bTriggerPrompts = 0;
                for (int t = 0; t < 3; t++)
                {
                    var actSpec = EffectSpec.Create(LuaDomainEffectTypeIds.ActivateEnterpriseSpecial,
                        Object("apiVersion", NormalizedValue.CreateInteger(1),
                            "player", NormalizedValue.CreateString("1"),
                            "unlockedByPlayer", NormalizedValue.CreateString("1"),
                            "enterpriseItemIds", Strings(new[] { exclusiveBoard.ItemId })), 1);
                    env.Engine.CreateRoot(actSpec);
                    env.Pump();
                    for (int guard = 0; guard < 40 && env.OpenRequests.Count > 0; guard++)
                    {
                        var r = env.OpenRequests.FirstOrDefault(q =>
                            q.AnsweringPlayerId == 1 &&
                            q.Presentation?.Prompt?.Key == "diy.entrepreneur:emma.E5B.resources.prompt");
                        if (r != null)
                        {
                            e5bTriggerPrompts++;
                            var cmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                            cmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = r.GetStableInteractionId();
                            cmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = r.StateRevision.ToString(CultureInfo.InvariantCulture);
                            cmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "Originium=1,OriginiumShard=1,Iron=1";
                            Assert.That(env.Session.Submit(cmd).Succeeded, Is.True);
                            continue;
                        }
                        Assert.That(env.StepWithPolicy(entChoices, facesB), Is.True);
                    }
                }
                Assert.That(e5bTriggerPrompts, Is.EqualTo(2), "同一回合内专属合作企业特效触发 3 次时，E5B 应严格触发 2 次");

                // 推进至第 7 回合验证 E7B（降低 1 级专属企业等级 -> 每个非核心指挥塔的彩色唯一设施给 1 岩 1 碎 1 铁）
                AdvanceUntilActionWindow(env, 7, 1, facesB);
                string deckZoneId = FindZone(env.State, "facility_deck").ZoneId;
                var builtUniqueGroups = FacilityLayerQuery.AllCityItems(env.State, 1)
                    .Select(id => FacilityCardDatabase.Get(env.State, env.State.ItemZones.Items.Single(x => x.ItemId == id).DefinitionId))
                    .Where(d => d != null && d.Unique).Select(d => d.UniqueGroupId).ToHashSet();
                var rainbowCard = env.State.ItemZones.Items.First(i =>
                {
                    if (i.ZoneId != deckZoneId) return false;
                    var def = FacilityCardDatabase.Get(env.State, i.DefinitionId);
                    return def != null && def.Color == "rainbow" && def.Unique &&
                           def.FacilityId != FacilityCardDatabase.CoreCommandTower &&
                           !builtUniqueGroups.Contains(def.UniqueGroupId);
                });
                env.Engine.CreateRoot(EffectSpec.Create(FacilityEntryEffectTypeIds.Build,
                    Object("apiVersion", NormalizedValue.CreateInteger(3),
                        "player", NormalizedValue.CreateString("1"),
                        "targetMode", NormalizedValue.CreateString("explicit"),
                        "facilityId", NormalizedValue.CreateString(rainbowCard.ItemId),
                        "sourceKind", NormalizedValue.CreateString("deck"),
                        "paymentMode", NormalizedValue.CreateString("free"),
                        "consumeMainAction", NormalizedValue.CreateBoolean(false)), 1));
                env.Pump();
                while (env.OpenRequests.Count > 0) Assert.That(env.StepWithPolicy(entChoices, facesB), Is.True);

                int expectedRainbowUnique = FacilityLayerQuery.AllCityItems(env.State, 1)
                    .Select(id => FacilityCardDatabase.Get(env.State, env.State.ItemZones.Items.Single(x => x.ItemId == id).DefinitionId))
                    .Count(d => d != null && d.Color == "rainbow" && d.Unique && d.FacilityId != FacilityCardDatabase.CoreCommandTower && d.UniqueGroupId != "核心指挥塔");
                Assert.That(expectedRainbowUnique, Is.GreaterThanOrEqualTo(1));

                int lvBeforeE7B = entQuery.GetLevel(env.State, 1, exclusiveBoard.ItemId);
                Assert.That(lvBeforeE7B, Is.GreaterThanOrEqualTo(1));
                var resBeforeE7B = env.State.FindPlayer(1).Resources.Clone();
                var e7bOpt = env.Registry.QueryActions(env.State, 1).Single(a =>
                    a.SourceRef.AuthorizedPlayerId == 1 && a.ActionId == "diy.entrepreneur.emma.E7B.special");
                Assert.That(env.Session.Submit(AbilityActionCommand.Create(1, e7bOpt)).Succeeded, Is.True);
                for (int guard = 0; guard < 20 && env.OpenRequests.Count > 0; guard++)
                {
                    var condReq = env.OpenRequests.FirstOrDefault(q =>
                        q.AnsweringPlayerId == 1 && q.Presentation?.Prompt?.Key == "diy.entrepreneur:emma.E7B.action.condition");
                    if (condReq != null)
                    {
                        var okCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                        okCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = condReq.GetStableInteractionId();
                        okCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = condReq.StateRevision.ToString(CultureInfo.InvariantCulture);
                        okCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "true";
                        Assert.That(env.Session.Submit(okCmd).Succeeded, Is.True);
                        continue;
                    }
                    Assert.That(env.StepWithPolicy(entChoices, facesB), Is.True);
                }
                Assert.That(entQuery.GetLevel(env.State, 1, exclusiveBoard.ItemId), Is.EqualTo(lvBeforeE7B - 1),
                    "E7B 特殊行动应将艾玛在专属合作企业的等级降低 1 级");
                Assert.That(env.State.FindPlayer(1).Resources.Originium - resBeforeE7B.Originium, Is.EqualTo(expectedRainbowUnique),
                    "初始核心指挥塔不计入 E7B 特殊行动产出，应严格按非核心指挥塔的彩色唯一设施数量产出资源");
                Assert.That(env.State.FindPlayer(1).Resources.OriginiumShard - resBeforeE7B.OriginiumShard, Is.EqualTo(expectedRainbowUnique));
                Assert.That(env.State.FindPlayer(1).Resources.Iron - resBeforeE7B.Iron, Is.EqualTo(expectedRainbowUnique));
            }

            // 分支二：验证 E5A 特殊行动及其触发后额外主行动 + E7A 交叉授权被动候选集与快速行动（含单侧无特效自动跳过）
            using (var env = new BootstrappedDiySession(2, 903, EmmaPackRoot))
            {
                var entChoices = new Dictionary<int, string>
                {
                    [1] = "diy.entrepreneur.emma.ability.E00",
                    [2] = "entrepreneur.ability.A01"
                };
                var facesA = new HashSet<string>
                {
                    "diy.entrepreneur.emma.candidate.E1A",
                    "diy.entrepreneur.emma.candidate.E3A",
                    "diy.entrepreneur.emma.candidate.E5A",
                    "diy.entrepreneur.emma.candidate.E7A"
                };

                env.CompleteSetupThroughEntrance(entChoices, facesA);
                AdvanceUntilActionWindow(env, 5, 1, facesA);
                env.State.FindPlayer(1).Resources.OriginiumShard = 10;
                env.State.FindPlayer(1).Resources.PureOriginium = 3;

                var e5aOpt = env.Registry.QueryActions(env.State, 1).Single(a =>
                    a.SourceRef.AuthorizedPlayerId == 1 && a.ActionId == "diy.entrepreneur.emma.E5A.special");
                Assert.That(env.Session.Submit(AbilityActionCommand.Create(1, e5aOpt)).Succeeded, Is.True);
                bool triggeredE5AAfterSpecial = false;
                for (int guard = 0; guard < 40 && env.OpenRequests.Count > 0; guard++)
                {
                    var afterReq = env.OpenRequests.FirstOrDefault(q =>
                        q.AnsweringPlayerId == 1 && q.Presentation?.Prompt?.Key == "diy.entrepreneur:emma.E5A.after_special.condition");
                    if (afterReq != null)
                    {
                        triggeredE5AAfterSpecial = true;
                        if (afterReq.CandidateIds.Contains("pay"))
                        {
                            env.AnswerOption(afterReq, "pay");
                        }
                        else
                        {
                            var payCmd = new GameCommand { Kind = GameCommandKind.AnswerInteraction, PlayerId = 1 };
                            payCmd.Parameters[AnswerInteractionCommandHandler.InteractionIdParameter] = afterReq.GetStableInteractionId();
                            payCmd.Parameters[AnswerInteractionCommandHandler.ExpectedRevisionParameter] = afterReq.StateRevision.ToString(CultureInfo.InvariantCulture);
                            payCmd.Parameters[AnswerInteractionCommandHandler.AnswerValueParameter] = "true";
                            Assert.That(env.Session.Submit(payCmd).Succeeded, Is.True);
                        }
                        continue;
                    }
                    var payResourceReq = env.OpenRequests.FirstOrDefault(q =>
                        q.AnsweringPlayerId == 1 && q.CandidateIds.Contains("pay"));
                    if (payResourceReq != null)
                    {
                        env.AnswerOption(payResourceReq, "pay");
                        continue;
                    }
                    Assert.That(env.StepWithPolicy(entChoices, facesA), Is.True);
                }
                Assert.That(triggeredE5AAfterSpecial, Is.True, "执行 E5A 特殊行动后应触发 SpecialActionCompleted 并弹出支付 1 至纯源石换取 1 次主要行动");
                Assert.That(env.State.FindPlayer(1).RemainingMainActionsThisTurn, Is.EqualTo(2),
                    "原 1 次主要行动消费于特殊行动后，E5A 正文 +1 次、E5A 特殊行动后支付 1 至纯源石再 +1 次，本回合剩余主要行动应为 2");

                // 推进至第 7 回合选 E7A（立即给对手 P2 发 1 枚企业合作标记）
                AdvanceUntilActionWindow(env, 7, 1, facesA);
                string p2RewardZone = env.State.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.player_rewards" && z.OwnerPlayerId == 2).ZoneId;
                Assert.That(env.State.ItemZones.Items.Any(i =>
                    i.ZoneId == p2RewardZone && i.DefinitionId == "diy.entrepreneur.emma.award.cooperation_token"), Is.True);

                string entDisplayZone = FindZone(env.State, "enterprises").ZoneId;
                var entQuery = new EnterpriseStateQuery(env.Registry.EnterpriseDefinitions);
                var exclusiveBoard = env.State.ItemZones.Items.Single(i =>
                    i.ZoneId == entDisplayZone && i.OwnerSubject.Kind == ItemSubjectKind.Player && i.OwnerSubject.PlayerId == 1);
                var nonExclusiveBoard = env.State.ItemZones.Items.First(i =>
                    i.ZoneId == entDisplayZone && i.ItemId != exclusiveBoard.ItemId);

                // 让玩家 2 在 nonExclusiveBoard 升到 5 级（艾玛在该企业保持 0 级），验证艾玛发动 [企业特效] 时可选玩家 2 已解锁特效且受 maxLevel 约束
                int p2Cur = entQuery.GetLevel(env.State, 2, nonExclusiveBoard.ItemId);
                if (p2Cur < 5)
                {
                    env.Engine.CreateRoot(EnterpriseEffectExecutor.UpgradeSpec(2, nonExclusiveBoard.ItemId, 5 - p2Cur));
                    env.Pump();
                    while (env.OpenRequests.Count > 0) Assert.That(env.StepWithPolicy(entChoices, facesA), Is.True);
                }
                string p1CoopTrackOnNonEx = env.State.ItemZones.Zones.Single(z => z.ParentId == nonExclusiveBoard.ItemId && z.LocalZoneId == "cooperation_1").ZoneId;
                var p1MarkerOnNonEx = env.State.ItemZones.Items.Single(i => i.ZoneId == p1CoopTrackOnNonEx);
                p1MarkerOnNonEx.SlotId = "level_0";

                string p1SpecialRootId = env.Engine.CreateRoot(EffectSpec.Create(LuaDomainEffectTypeIds.ActivateEnterpriseSpecial,
                    Object("apiVersion", NormalizedValue.CreateInteger(1),
                        "player", NormalizedValue.CreateString("1"),
                        "unlockedByPlayer", NormalizedValue.CreateString("1"),
                        "maxLevel", NormalizedValue.CreateInteger(3),
                        "enterpriseItemIds", Strings(new[] { nonExclusiveBoard.ItemId })), 1));
                env.Pump();
                var p1SpecialReq = env.OpenRequests.FirstOrDefault(q => q.OwnerEffectId == p1SpecialRootId);
                Assert.That(p1SpecialReq, Is.Not.Null, "E7A 应允许艾玛借用持合作标记的对手已解锁的企业特效");
                var nonExDef = env.Registry.EnterpriseDefinitions.FindEnterprise(nonExclusiveBoard.DefinitionId);
                foreach (var lv5Special in nonExDef.Levels.Where(l => l.Kind == "special" && l.Level > 3))
                {
                    string lv5Cid = StableIdFactory.Create("candidate", nonExclusiveBoard.ItemId, lv5Special.AbilityId);
                    Assert.That(p1SpecialReq.CandidateIds, Does.Not.Contain(lv5Cid), "等级受限的 [企业特效] 交叉授权时仍须遵守 maxLevel=3 限制");
                }
                while (env.OpenRequests.Count > 0) Assert.That(env.StepWithPolicy(entChoices, facesA), Is.True);

                // 验证对手 P2 触发 [企业特效] 时可选艾玛在专属合作企业已解锁的企业特效
                if (entQuery.GetLevel(env.State, 1, exclusiveBoard.ItemId) < 3)
                {
                    env.Engine.CreateRoot(EnterpriseEffectExecutor.UpgradeSpec(1, exclusiveBoard.ItemId, 3 - entQuery.GetLevel(env.State, 1, exclusiveBoard.ItemId)));
                    env.Pump();
                    while (env.OpenRequests.Count > 0) Assert.That(env.StepWithPolicy(entChoices, facesA), Is.True);
                }
                string p2SpecialRootId = env.Engine.CreateRoot(EffectSpec.Create(LuaDomainEffectTypeIds.ActivateEnterpriseSpecial,
                    Object("apiVersion", NormalizedValue.CreateInteger(1),
                        "player", NormalizedValue.CreateString("2"),
                        "unlockedByPlayer", NormalizedValue.CreateString("2"),
                        "enterpriseItemIds", Strings(new[] { exclusiveBoard.ItemId })), 2));
                env.Pump();
                var p2SpecialReq = env.OpenRequests.FirstOrDefault(q => q.OwnerEffectId == p2SpecialRootId);
                Assert.That(p2SpecialReq, Is.Not.Null, "持有企业合作标记的对手即使在专属合作企业无标记，也可通过 E7A 选择艾玛已解锁的专属企业特效");
                while (env.OpenRequests.Count > 0) Assert.That(env.StepWithPolicy(entChoices, facesA), Is.True);

                // 验证 E7A 快速行动：当艾玛在专属合作企业被置回 0 级（无特效）而对手 P2 有特效时，有特效一方正常触发，无特效一方自动跳过
                string p1ExTrack = env.State.ItemZones.Zones.Single(z => z.ParentId == exclusiveBoard.ItemId && z.LocalZoneId == "cooperation_1").ZoneId;
                env.State.ItemZones.Items.Single(i => i.ZoneId == p1ExTrack).SlotId = "level_0";
                var e7aOpt = env.Registry.QueryActions(env.State, 1).Single(a =>
                    a.SourceRef.AuthorizedPlayerId == 1 && a.ActionId == "diy.entrepreneur.emma.E7A.quick");
                Assert.That(env.Session.Submit(AbilityActionCommand.Create(1, e7aOpt)).Succeeded, Is.True);
                bool emmaTriggeredOppSpecial = false;
                bool oppPromptedForEmptyExclusive = false;
                for (int guard = 0; guard < 40 && env.OpenRequests.Count > 0; guard++)
                {
                    if (env.OpenRequests.Any(q => q.AnsweringPlayerId == 1 && q.InteractionTypeId == "enterprise.special"))
                        emmaTriggeredOppSpecial = true;
                    if (env.OpenRequests.Any(q => q.AnsweringPlayerId == 2 && q.InteractionTypeId == "enterprise.special"))
                        oppPromptedForEmptyExclusive = true;
                    Assert.That(env.StepWithPolicy(entChoices, facesA), Is.True);
                }
                Assert.That(emmaTriggeredOppSpecial, Is.True, "E7A 快速行动中对手已解锁特效的一侧应正常触发");
                Assert.That(oppPromptedForEmptyExclusive, Is.False, "艾玛在专属企业 0 级无已解锁特效时，对手一侧应自动按空候选跳过");
            }
        }

        [Test]
        public void FullHeadlessMatch_AllThreeDiyEntrepreneurs_CompletesAll8RoundsAndMidMatchRecovery()
        {
            using var env = new BootstrappedDiySession(3, 818, MagallanPackRoot, ClementiaPackRoot, EmmaPackRoot);
            var entrepreneurChoices = new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.magallan.ability.V00",
                [2] = "diy.entrepreneur.clementia.ability.C00",
                [3] = "diy.entrepreneur.emma.ability.E00"
            };
            env.CompleteSetupThroughEntrance(entrepreneurChoices);

            bool didMidGameRecovery = false;
            for (int step = 0; step < 4500; step++)
            {
                if (env.State.Round == 8 && env.State.Phase == GamePhase.FinalScoring && env.State.FinalScoring?.IsResolved == true)
                    break;

                Assert.That(env.State.EffectRuntime.Status, Is.Not.EqualTo(EffectRuntimeStatus.PausedFault),
                    env.FormatFaultDiagnostic());

                if (!didMidGameRecovery && env.State.Round == 5 && env.State.Phase == GamePhase.ActionRound1)
                {
                    var recovered = HostRecoveryService.Recover(env.Session.CreateHostArchive(), env.Registry);
                    Assert.That(recovered.Succeeded, Is.True, "第 5 回合含麦哲伦、克莱门莎、艾玛三包 DIY 状态的存档恢复必须成功: " + recovered.Diagnostic);
                    Assert.That(RuleStateDigestService.Compute(recovered.State), Is.EqualTo(RuleStateDigestService.Compute(env.State)));
                    didMidGameRecovery = true;
                }

                Assert.That(env.StepWithPolicy(entrepreneurChoices), Is.True,
                    "三包联合无头整局策略推进不应停滞，当前回合=" + env.State.Round + " 阶段=" + env.State.Phase);
            }

            Assert.That(didMidGameRecovery, Is.True, "整局应已推进过第 5 回合并完成中途存档恢复校验");
            Assert.That(env.State.Round, Is.EqualTo(8));
            Assert.That(env.State.Phase, Is.EqualTo(GamePhase.FinalScoring));
            Assert.That(env.State.FinalScoring?.IsResolved, Is.True,
                "麦哲伦、克莱门莎与艾玛同局 8 回合无头整局应完整推进至终局计分完成");
        }

        [Test]
        public void FullHeadlessMatch_AllFourBuiltinDiyEntrepreneurs_CompletesAll8RoundsAndMidMatchRecovery()
        {
            using var env = new BootstrappedDiySession(4, 1212, PopePackRoot, MagallanPackRoot, ClementiaPackRoot, EmmaPackRoot);
            var entrepreneurChoices = new Dictionary<int, string>
            {
                [1] = "diy.entrepreneur.pope.ability.E00",
                [2] = "diy.entrepreneur.magallan.ability.V00",
                [3] = "diy.entrepreneur.clementia.ability.C00",
                [4] = "diy.entrepreneur.emma.ability.E00"
            };
            var cardPresentationType = PresentationType("EntrepreneurCardPresentation");
            var abilityMethod = cardPresentationType.GetMethod("Ability", AllFlags);
            var deckMethod = cardPresentationType.GetMethod("Deck", AllFlags);
            var artworkProp = cardPresentationType.GetProperty("Artwork", AllFlags);
            foreach (string defId in entrepreneurChoices.Values)
            {
                object card = abilityMethod.Invoke(null, new object[] { defId });
                Assert.That(card, Is.Not.Null, "EntrepreneurCardPresentation.Ability 必须从 ActivePack 解析 DIY 企业家: " + defId);
                Assert.That((Sprite)artworkProp.GetValue(card), Is.Not.Null, "DIY 企业家能力牌贴图必须可从 ActivePack 加载: " + defId);
                var deck = (ICollection)deckMethod.Invoke(null, new object[] { defId, null });
                int expectedCards = defId.Contains("magallan") ? 10 : 9;
                Assert.That(deck.Count, Is.EqualTo(expectedCards), "DIY 企业家卡组预览应包含能力牌与全部回合抉择面: " + defId);
            }
            env.CompleteSetupThroughEntrance(entrepreneurChoices);

            bool didMidGameRecovery = false;
            for (int step = 0; step < 6000; step++)
            {
                if (env.State.Round == 8 && env.State.Phase == GamePhase.FinalScoring && env.State.FinalScoring?.IsResolved == true)
                    break;

                Assert.That(env.State.EffectRuntime.Status, Is.Not.EqualTo(EffectRuntimeStatus.PausedFault),
                    env.FormatFaultDiagnostic());

                if (!didMidGameRecovery && env.State.Round == 5 && env.State.Phase == GamePhase.ActionRound1)
                {
                    var recovered = HostRecoveryService.Recover(env.Session.CreateHostArchive(), env.Registry);
                    Assert.That(recovered.Succeeded, Is.True, "第 5 回合含教宗、麦哲伦、克莱门莎、艾玛四包 DIY 状态的存档恢复必须成功: " + recovered.Diagnostic);
                    Assert.That(RuleStateDigestService.Compute(recovered.State), Is.EqualTo(RuleStateDigestService.Compute(env.State)));
                    didMidGameRecovery = true;
                }

                Assert.That(env.StepWithPolicy(entrepreneurChoices), Is.True,
                    "四包联合四人无头整局策略推进不应停滞，当前回合=" + env.State.Round + " 阶段=" + env.State.Phase + " 诊断=" + env.FormatFaultDiagnostic());
            }

            Assert.That(didMidGameRecovery, Is.True, "四人整局应已推进过第 5 回合并完成中途存档恢复校验");
            Assert.That(env.State.Round, Is.EqualTo(8));
            Assert.That(env.State.Phase, Is.EqualTo(GamePhase.FinalScoring));
            Assert.That(env.State.FinalScoring?.IsResolved, Is.True,
                "教宗、麦哲伦、克莱门莎与艾玛四人同局 8 回合无头整局应完整推进至终局计分完成");
        }

        [Test]
        public void RoomPage_UnifiedEntrepreneurDiyToggle_ExposesSingleOptionAndSwitchesWithoutLag()
        {
            string[] packagedPacks = Directory.GetDirectories(Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "内置DIY", "包")));
            Assert.That(packagedPacks.Select(Path.GetFileName).ToArray(), Is.EqualTo(new[] { "企业家DIY" }),
                "内置DIY/包 下只应保留单一合并后的「企业家DIY」包");

            var core = ExternalContentPack.Load(CoreRoot);
            string tempDataRoot = Path.GetFullPath(Path.Combine("TestResults", "DIY-RoomToggleBench", Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(tempDataRoot);

            var unifiedSnap = DiyPackSnapshot.Load(UnifiedEntrepreneurPackRoot);
            Assert.That(unifiedSnap.Manifest.PackId, Is.EqualTo("diy.entrepreneur"));
            Assert.That(unifiedSnap.Manifest.Expansions.Count, Is.EqualTo(1));
            Assert.That(unifiedSnap.Manifest.Expansions[0].ExpansionId, Is.EqualTo("diy.entrepreneur.collection"));
            Assert.That(unifiedSnap.Manifest.Expansions[0].DisplayName, Is.EqualTo("企业家DIY"));

            CopyDirectory(UnifiedEntrepreneurPackRoot, Path.Combine(tempDataRoot, "Mods", unifiedSnap.Manifest.PackId, unifiedSnap.Manifest.Version));
            // 模拟覆盖安装残留旧四拆包目录，验证扫描器自动忽略已被 diy.entrepreneur 合并替代的旧拆包
            string wipPope = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "内置DIY", "开发中", "教宗企业家"));
            if (Directory.Exists(wipPope))
                CopyDirectory(wipPope, Path.Combine(tempDataRoot, "Mods", "diy.entrepreneur.pope", "0.1.0"));

            var paths = new DiyDataPaths(tempDataRoot);
            var discovered = DiyPackDiscovery.Scan(paths);
            Assert.That(discovered.Select(d => d.PackId).ToArray(), Is.EqualTo(new[] { "diy.entrepreneur" }),
                "合并包存在时应自动忽略旧四拆包目录，避免房间页重复出现多个企业家DIY扩展按钮");

            var profile = DiyVersionProfile.Empty();
            profile.BindUniqueDefaults(discovered);
            var repository = new DiyInstalledRepository(core, discovered, profile);
            var options = repository.GetOptions();
            Assert.That(ReferenceEquals(options, repository.GetOptions()), Is.True, "DiyInstalledRepository.GetOptions 应缓存玩法目录");

            var diyExpansions = options.Expansions.Where(e => e.PackId != "core").ToArray();
            Assert.That(diyExpansions.Length, Is.EqualTo(1));
            Assert.That(diyExpansions[0].Id, Is.EqualTo("diy.entrepreneur.collection"));
            Assert.That(diyExpansions[0].DisplayName, Is.EqualTo("企业家DIY"));
            Assert.That(diyExpansions[0].Available, Is.True, diyExpansions[0].UnavailableReason);

            var providerType = MultiplayerType("BasicRoomContentCapabilityProvider");
            var provider = (YC.Infrastructure.Multiplayer.IRoomContentCapabilityProvider)Activator.CreateInstance(
                providerType, new object[] { (Func<ExternalContentPack>)(() => core), (Func<DiyInstalledRepository>)(() => repository) });
            var service = new YC.Infrastructure.Multiplayer.RoomConfigurationService(provider, localPlayers: true);

            var room = new RoomState
            {
                RoomId = "ROOM-BENCH",
                HostPlayerId = 1,
                LocalPlayerId = 1,
                Configuration = new GameRuleConfiguration
                {
                    PlayerCount = 2,
                    MapId = StaticMapDefinitions.ThreePlayerMapId,
                    RuleModeId = "entrepreneur",
                    EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" },
                    OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion
                },
                SeatSlots = new List<RoomSeatSlotState>
                {
                    new RoomSeatSlotState { SeatIndex = 0, Status = "occupied", Occupant = new PlayerSeat { PlayerId = 1, PlayerName = "房主", Color = PlayerColor.Green, LobbyMemberPresent = true } },
                    new RoomSeatSlotState { SeatIndex = 1, Status = "occupied", Occupant = new PlayerSeat { PlayerId = 2, PlayerName = "本地玩家 2", Color = PlayerColor.Yellow, LobbyMemberPresent = true } },
                    new RoomSeatSlotState { SeatIndex = 2, Status = "open" },
                    new RoomSeatSlotState { SeatIndex = 3, Status = "open" }
                }
            };
            room.Configuration.ContentPackHash = provider.GetContentPackHash(room.Configuration);
            foreach (var p in room.Seats) { p.ContentPackHash = room.Configuration.ContentPackHash; p.RuleContractVersion = room.Configuration.RuleContractVersion; }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var onResult = service.ChangeConfiguration(room, new YC.Infrastructure.Multiplayer.ChangeRoomConfigurationRequest
            {
                CommandId = "toggle-on-1",
                RoomId = room.RoomId,
                RequestingPlayerId = 1,
                ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision,
                MapId = room.Configuration.MapId,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected", "diy.entrepreneur.collection" }
            });
            sw.Stop();
            long coldOnMs = sw.ElapsedMilliseconds;
            Assert.That(onResult.Success, Is.True, onResult.ReasonCode);
            Assert.That(room.Configuration.LockedContentPacks.Any(l => l.PackId == "diy.entrepreneur"), Is.True);

            sw.Restart();
            var offResult = service.ChangeConfiguration(room, new YC.Infrastructure.Multiplayer.ChangeRoomConfigurationRequest
            {
                CommandId = "toggle-off-1",
                RoomId = room.RoomId,
                RequestingPlayerId = 1,
                ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision,
                MapId = room.Configuration.MapId,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" }
            });
            sw.Stop();
            long offMs = sw.ElapsedMilliseconds;
            Assert.That(offResult.Success, Is.True, offResult.ReasonCode);

            sw.Restart();
            var warmOnResult = service.ChangeConfiguration(room, new YC.Infrastructure.Multiplayer.ChangeRoomConfigurationRequest
            {
                CommandId = "toggle-on-2",
                RoomId = room.RoomId,
                RequestingPlayerId = 1,
                ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision,
                MapId = room.Configuration.MapId,
                RuleModeId = "entrepreneur",
                EnabledExpansionIds = new List<string> { "core", "enterprise", "infected", "diy.entrepreneur.collection" }
            });
            sw.Stop();
            long warmOnMs = sw.ElapsedMilliseconds;
            Assert.That(warmOnResult.Success, Is.True, warmOnResult.ReasonCode);

            sw.Restart();
            Assert.That(service.AddLocalPlayer(room, new YC.Infrastructure.Multiplayer.AddLocalRoomPlayerRequest
            {
                CommandId = "add-p3",
                RoomId = room.RoomId,
                RequestingPlayerId = 1,
                ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision,
                SeatIndex = 2,
                PlayerName = "本地玩家 3"
            }).Success, Is.True);
            Assert.That(service.AddLocalPlayer(room, new YC.Infrastructure.Multiplayer.AddLocalRoomPlayerRequest
            {
                CommandId = "add-p4",
                RoomId = room.RoomId,
                RequestingPlayerId = 1,
                ExpectedConfigurationRevision = room.Configuration.ConfigurationRevision,
                SeatIndex = 3,
                PlayerName = "本地玩家 4"
            }).Success, Is.True);
            Assert.That(service.TryValidateLaunch(room, out string launchReason), Is.True, launchReason);
            sw.Stop();
            long seatChangesMs = sw.ElapsedMilliseconds;

            TestContext.WriteLine($"[RoomToggleBench] coldOn={coldOnMs}ms, off={offMs}ms, warmOn={warmOnMs}ms, addSeats3And4={seatChangesMs}ms");
            Assert.That(coldOnMs, Is.LessThan(650), $"首次开启企业家DIY不应主线程卡顿，实际耗时 {coldOnMs}ms");
            Assert.That(offMs, Is.LessThan(200), $"关闭企业家DIY不应卡顿，实际耗时 {offMs}ms");
            Assert.That(warmOnMs, Is.LessThan(50), $"再次开启企业家DIY应命中缓存瞬时完成，实际耗时 {warmOnMs}ms");
            Assert.That(seatChangesMs, Is.LessThan(1500), $"开启企业家DIY后连续两次增席并切四人图不应严重卡顿，实际总耗时 {seatChangesMs}ms");
        }

        private static void AdvanceUntilActionWindow(BootstrappedDiySession env, int targetRound, int targetPlayerId, ISet<string> preferredFaces)
        {
            for (int guard = 0; guard < 1800; guard++)
            {
                Assert.That(env.State.EffectRuntime.Status, Is.Not.EqualTo(EffectRuntimeStatus.PausedFault),
                    env.FormatFaultDiagnostic());
                if (env.State.Round == targetRound &&
                    (env.State.Phase == GamePhase.ActionRound1 || env.State.Phase == GamePhase.ActionRound2) &&
                    env.State.CurrentPlayerId == targetPlayerId &&
                    env.OpenRequests.Count == 0 &&
                    !env.State.FindPlayer(targetPlayerId).ActedMainActionThisTurn)
                {
                    return;
                }
                Assert.That(env.StepWithPolicy(null, preferredFaces), Is.True,
                    "推进到目标行动轮前不应无合法动作停滞，当前回合=" + env.State.Round + " 阶段=" + env.State.Phase + " 诊断=" + env.FormatFaultDiagnostic());
            }
            Assert.Fail("未能在预算步数内推进至第 " + targetRound + " 回合玩家 " + targetPlayerId + " 的行动轮窗口");
        }

        private static void MoveItemForFixture(GameState state, ItemInstanceState item, string targetZoneId, string slotId = "")
        {
            string oldZoneId = item.ZoneId;
            if (!string.IsNullOrEmpty(oldZoneId) && oldZoneId != targetZoneId)
            {
                var oldOrder = state.ItemZones.Orders.FirstOrDefault(o => o.ZoneId == oldZoneId);
                oldOrder?.ItemIds.Remove(item.ItemId);
            }
            item.ZoneId = targetZoneId;
            item.SlotId = slotId ?? "";
            var newOrder = state.ItemZones.Orders.FirstOrDefault(o => o.ZoneId == targetZoneId);
            if (newOrder != null && !newOrder.ItemIds.Contains(item.ItemId))
                newOrder.ItemIds.Add(item.ItemId);
        }

        private static string PlacePlayerCubeForFixture(GameState state, int playerId, string slotId)
        {
            string supplyZone = FindZone(state, "supply", playerId).ZoneId;
            var cube = state.ItemZones.Items.First(i => i.ZoneId == supplyZone && i.TypeId == "core.player_marker" && i.OwnerSubject.PlayerId == playerId);
            var targetZone = state.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.influence_slots" && z.LegalSlotIds.Contains(slotId));
            MoveItemForFixture(state, cube, targetZone.ZoneId, slotId);
            return cube.ItemId;
        }

        private static string PlacePlayerDroneForFixture(GameState state, int playerId, string slotId)
        {
            string supplyZone = FindZone(state, "supply", playerId).ZoneId;
            var drone = state.ItemZones.Items.First(i => i.ZoneId == supplyZone && i.TypeId == "entrepreneur.gang_marker" && i.OwnerSubject.PlayerId == playerId);
            var targetZone = state.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.influence_slots" && z.LegalSlotIds.Contains(slotId));
            MoveItemForFixture(state, drone, targetZone.ZoneId, slotId);
            return drone.ItemId;
        }

        private static void MoveMobileCityForFixture(GameState state, int playerId, string locationId)
        {
            var city = state.ItemZones.Items.Single(i => i.PhysicalKind == ItemPhysicalKind.MobileCity && i.OwnerSubject.PlayerId == playerId);
            var locParent = state.ItemZones.Zones.Single(z => z.TemplateId == "core.zone.map_location" && z.LocalZoneId == locationId);
            var cityZone = state.ItemZones.Zones.Single(z => z.ParentId == locParent.ZoneId && z.TemplateId == "core.zone.city_dock");
            MoveItemForFixture(state, city, cityZone.ZoneId);
        }
    }
}
