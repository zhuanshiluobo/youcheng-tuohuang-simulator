using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YC.Application.Gameplay;
using YC.Application.Interactions;
using YC.Application.Presentation;
using YC.Application.Sessions;
using YC.Application.Setup;
using YC.Domain.Cards;
using YC.Domain.CityStyles;
using YC.Domain.Commands;
using YC.Domain.Economy;
using YC.Domain.Effects;
using YC.Domain.Exploration;
using YC.Domain.Facilities;
using YC.Domain.Harvest;
using YC.Domain.Influence;
using YC.Domain.Interactions;
using YC.Domain.Maps;
using YC.Domain.Movement;
using YC.Domain.Rules;
using YC.Domain.Scoring;
using YC.Domain.SpecialActions;
using YC.Domain.State;

namespace YC.Infrastructure.Lua
{
    public sealed class HeadlessSimOptions
    {
        public string ContentRoot = string.Empty;
        public int PlayerCount = 4;
        public string MapId = string.Empty;
        public string RuleModeId = "entrepreneur";
        public List<string> EnabledExpansionIds = new List<string> { "core", "enterprise", "infected" };
        public int? ExplicitSeed;
        public IReadOnlyList<int> LaunchPlayerOrder;
        public string GameId = string.Empty;
        /// <summary>快通道模式：跳过文本目录预编译与非必要 UI 物化，仅保留纯规则推进与决断采样。</summary>
        public bool FastMode = true;
        /// <summary>全校验抽检模式：开启完整文案预编译与逐命令一致性核验。</summary>
        public bool FullValidationMode = false;
        public PlayerStageSchedulingMode SchedulingMode = PlayerStageSchedulingMode.Sequential;
        public ExternalContentPack PreloadedPack;
    }

    public sealed class HeadlessMatchSession
    {
        public GameSession Session;
        public EffectRegistry EffectRegistry;
        public ActiveContentCatalog ActiveCatalog;
        public MapQueryService MapQuery;
        public InfluenceService InfluenceService;
        public CityMovementService MovementService;
        public ExplorationService ExplorationService;
        public ResourceCollectionService ResourceCollectionService;
        public EventDeckService EventDeckService;
        public BuildFacilityService BuildFacilityService;
        public SpecialActionOptionQueryService SpecialActionOptionQuery;
        public RoundExecutionService RoundExecutionService;
        public GameplayTextResolver TextResolver;
        public int Seed;
        public bool FastMode;
        public bool FullValidationMode;

        public GameStateView ProjectForPlayer(int playerId)
        {
            return Session.ProjectFor(GameStateViewer.Player(playerId));
        }

        public bool IsTerminal()
        {
            var s = Session.State;
            return (s.Round == 8 && s.Phase == GamePhase.FinalScoring && s.FinalScoring?.IsResolved == true) ||
                   s.Phase == GamePhase.GameOver;
        }

        public bool IsFaulted()
        {
            var s = Session.State;
            return s.EffectRuntime.Status == EffectRuntimeStatus.PausedFault ||
                   !string.IsNullOrEmpty(s.EffectRuntime.LastFaultCode) ||
                   s.EffectRuntime.EffectNodes.Any(n => n.Status == EffectNodeStatus.Faulted);
        }
    }

    /// <summary>
    /// 纯 C# 无头官方会话工厂：严格复用同一套 YC.Domain 与 Lua 注册链，零 UnityEngine 依赖。
    /// 支持 FastMode（跳过 TextResolver 预编译与冗余开销）与 FullValidationMode 等价校验。
    /// </summary>
    public static class HeadlessMatchSessionFactory
    {
        private static readonly object StaticDatabaseInitLock = new object();

        public static void EnsureStaticDatabasesInitialized(ExternalContentPack pack)
        {
            if (pack == null) throw new ArgumentNullException(nameof(pack));
            lock (StaticDatabaseInitLock)
            {
                if (!CharacterCardDatabase.IsInitialized) CharacterCardDatabase.Initialize(pack.CreateCharacters());
                if (!EventCardDatabase.IsInitialized) EventCardDatabase.InitializeExternal(pack.CreateEvents());
                if (!FacilityCardDatabase.IsInitialized) FacilityCardDatabase.InitializeExternal(pack.CreateFacilities());
                if (!CityStyleDatabase.IsInitialized) CityStyleDatabase.InitializeExternal(pack.CreateCityStyles());
                if (!SpecialActionDatabase.IsInitialized) SpecialActionDatabase.InitializeExternal(pack.CreateSpecialActions());
            }
        }
        public static string ResolveDefaultContentRoot()
        {
            var cwd = Directory.GetCurrentDirectory();
            var direct = Path.Combine(cwd, "Assets", "StreamingAssets", "Content", "core");
            if (Directory.Exists(direct)) return direct;
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "Assets", "StreamingAssets", "Content", "core");
                if (Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("无法定位官方内容目录 Assets/StreamingAssets/Content/core。");
        }

        public static HeadlessMatchSession Create(HeadlessSimOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            string contentRoot = string.IsNullOrWhiteSpace(options.ContentRoot)
                ? ResolveDefaultContentRoot()
                : options.ContentRoot;
            var pack = options.PreloadedPack ?? ExternalContentPack.Load(contentRoot);

            string mapId = string.IsNullOrWhiteSpace(options.MapId)
                ? (options.PlayerCount == 4 ? StaticMapDefinitions.FourPlayerMapId : StaticMapDefinitions.ThreePlayerMapId)
                : options.MapId;
            var configuration = new GameRuleConfiguration
            {
                MapId = mapId,
                PlayerCount = options.PlayerCount,
                RuleModeId = string.IsNullOrWhiteSpace(options.RuleModeId) ? "standard" : options.RuleModeId,
                OfficialPreparationContract = GameRuleConfiguration.OfficialPreparationVersion,
                EnabledExpansionIds = options.EnabledExpansionIds != null && options.EnabledExpansionIds.Count > 0
                    ? new List<string>(options.EnabledExpansionIds)
                    : new List<string> { "core" },
                PlayerStageSchedulingMode = options.SchedulingMode
            };

            return CreateWithPack(pack, configuration, options.ExplicitSeed, options.LaunchPlayerOrder,
                options.GameId, options.FastMode, options.FullValidationMode);
        }

        public static HeadlessMatchSession CreateWithPack(
            ExternalContentPack pack,
            GameRuleConfiguration configuration,
            int? explicitSeed = null,
            IReadOnlyList<int> explicitLaunchOrder = null,
            string explicitGameId = null,
            bool fastMode = true,
            bool fullValidationMode = false,
            IList<PlayerSeat> customSeats = null,
            GameplayRandomState explicitRandomState = null)
        {
            if (pack == null) throw new ArgumentNullException(nameof(pack));
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));
            EnsureStaticDatabasesInitialized(pack);

            var configClone = configuration.Clone();
            var activeCatalog = ActiveContentCatalogBuilder.Build(pack, configClone);
            configClone.ContentPackHash = activeCatalog.ContentPackHash;

            GameplayTextResolver textResolver = null;
            if (!fastMode || fullValidationMode)
            {
                textResolver = new GameplayTextResolver(activeCatalog.TextCatalog, cacheScopeId: "catalog:" + activeCatalog.ContentPackHash);
                textResolver.Precompile();
            }

            var seats = customSeats != null && customSeats.Count > 0
                ? customSeats.Select(s => new PlayerSeat
                {
                    PlayerId = s.PlayerId,
                    PlayerName = s.PlayerName,
                    Color = s.Color,
                    SteamId = s.SteamId,
                    OperatorId = s.OperatorId
                }).ToList()
                : Enumerable.Range(1, configClone.PlayerCount).Select(id => new PlayerSeat
                {
                    PlayerId = id,
                    PlayerName = "AI-" + id,
                    Color = (PlayerColor)(id - 1)
                }).ToList();

            string gameId = string.IsNullOrWhiteSpace(explicitGameId) ? Guid.NewGuid().ToString("N") : explicitGameId;
            int seed = explicitSeed ?? GameplayRandomSeed.CreateMatchSeed();
            var randomState = explicitRandomState != null
                ? explicitRandomState.Clone()
                : GameplayRandomRuntime.Create(gameId);

            List<int> launchOrder;
            if (explicitLaunchOrder != null && explicitLaunchOrder.Count == seats.Count)
            {
                launchOrder = new List<int>(explicitLaunchOrder);
            }
            else
            {
                var tempState = new GameState
                {
                    GameId = gameId,
                    EventDeckSeed = seed,
                    RandomRuntime = randomState
                };
                launchOrder = seats.Select(s => s.PlayerId).ToList();
                GameplayRandomRuntime.Shuffle(launchOrder, tempState, GameplayRandomRuntime.LaunchOrder);
            }

            var mapQuery = new MapQueryService(StaticMapDefinitions.Resolve(configClone.MapId));
            var eventDeckService = new EventDeckService(seed);

            var state = GameLaunchStateFactory.CreateInitialState(
                LaunchMode.Local,
                1,
                seats,
                configClone,
                seed,
                activeCatalog.SetupRecipe,
                activeCatalog.ContentDefinitions,
                launchOrder,
                gameId,
                randomState,
                activeCatalog);

            var resourceTokenService = new ResourceTokenService();
            var session = new GameSession(state);
            var influenceService = new InfluenceService(mapQuery);
            var effectRegistry = new EffectRegistry();

            RouteResourceSelectionEffectExecutor.Register(effectRegistry, mapQuery);
            activeCatalog.Register(effectRegistry);
            session.ConfigurePaymentSourceQueries(effectRegistry);
            InfluenceEffectExecutor.Register(effectRegistry, influenceService);
            ResourceEffectExecutor.Register(effectRegistry);

            var travelCostService = new TravelCostService(mapQuery);
            var movementService = new CityMovementService(
                mapQuery,
                influenceService,
                travelCostService,
                eventDeckService,
                resourceTokenService);
            CityMoveEffectExecutor.Register(
                effectRegistry,
                mapQuery,
                influenceService,
                movementService,
                travelCostService,
                resourceTokenService);

            var mainActionBudgetService = new MainActionBudgetService();
            var specialActionLifecycleService = new SpecialActionLifecycleService();
            var resourceSaleService = new ResourceSaleService();
            var turnOrderService = new TurnOrderService();
            var characterCardService = new CharacterCardService(
                turnOrderService,
                resourceSaleService,
                mapQuery,
                influenceService,
                movementService);
            var roundExecutionService = new RoundExecutionService(
                turnOrderService,
                characterCardService,
                mainActionBudgetService,
                specialActionLifecycleService,
                effectRegistry,
                null,
                new FinalScoringService(mapQuery));
            var roundAdvanceService = new RoundAdvanceService(roundExecutionService);

            session.RegisterHandler(new DeployInfluenceCommandHandler(influenceService, roundAdvanceService, effectRegistry));
            session.RegisterHandler(new DispatchInfluenceCommandHandler(influenceService, roundAdvanceService, effectRegistry));
            var moveCityCommandHandler = new MoveCityCommandHandler(movementService, roundAdvanceService, effectRegistry);
            var specialActionOptionQuery = new SpecialActionOptionQueryService(
                mapQuery,
                influenceService,
                movementService,
                specialActionLifecycleService,
                mainActionBudgetService);
            CityStyleSpecialActionEffectExecutor.Register(
                effectRegistry,
                specialActionOptionQuery,
                new CandidatePolicyRegistry(),
                mapQuery,
                influenceService,
                movementService);
            session.RegisterHandler(new UseSpecialActionCommandHandler(
                effectRegistry,
                specialActionOptionQuery,
                moveCityCommandHandler));
            session.RegisterHandler(moveCityCommandHandler);

            var explorationService = new ExplorationService(
                mapQuery,
                influenceService,
                eventDeckService,
                resourceTokenService);
            ExplorationEffectExecutor.Register(
                effectRegistry,
                mapQuery,
                explorationService,
                eventDeckService,
                resourceTokenService);
            EventCardEffectExecutor.Register(
                effectRegistry,
                mapQuery,
                influenceService,
                eventDeckService,
                resourceTokenService);
            session.RegisterHandler(new ExploreLocationCommandHandler(
                explorationService,
                roundAdvanceService,
                effectRegistry));
            FacilityEntryEffectExecutor.Register(effectRegistry);
            var buildFacilityService = BuildFacilityService.CreateForEffectTree();
            session.RegisterHandler(new BuildFacilityCommandHandler(
                buildFacilityService,
                roundAdvanceService,
                effectRegistry));
            session.RegisterHandler(new DeclareCityStyleCommandHandler(new DeclareCityStyleService(), effectRegistry));
            RoundStartedRedZoneRule.Register(effectRegistry, mapQuery);
            session.RegisterHandler(new SetupCommandHandler(
                mapQuery,
                eventDeckService,
                resourceTokenService,
                turnOrderService,
                roundExecutionService));
            session.RegisterHandler(new CoverCharacterCardCommandHandler(characterCardService, effectRegistry));
            session.RegisterHandler(new UseCharacterCardCommandHandler(characterCardService, effectRegistry));
            session.RegisterHandler(new AnswerInteractionCommandHandler(effectRegistry, roundExecutionService));
            session.RegisterHandler(new InvokeSettlementOptionCommandHandler(effectRegistry, roundExecutionService));
            session.RegisterHandler(new PreparePaymentDraftCommandHandler(effectRegistry, roundExecutionService));
            session.RegisterHandler(new EndActionCommandHandler(
                roundAdvanceService,
                new FinalScoringService(mapQuery),
                effectRegistry,
                roundExecutionService,
                roundExecutionService.Advance));
            var resourceCollectionService = new ResourceCollectionService(mapQuery);
            session.RegisterHandler(new CollectResourceCommandHandler(resourceCollectionService, roundAdvanceService));

            var entrance = roundExecutionService.StartEntrance(session.State);
            if (!entrance.IsValid)
            {
                throw new InvalidOperationException("无头会话无法启动入场主链：" + entrance.Reason);
            }

            return new HeadlessMatchSession
            {
                Session = session,
                EffectRegistry = effectRegistry,
                ActiveCatalog = activeCatalog,
                MapQuery = mapQuery,
                InfluenceService = influenceService,
                MovementService = movementService,
                ExplorationService = explorationService,
                ResourceCollectionService = resourceCollectionService,
                EventDeckService = eventDeckService,
                BuildFacilityService = buildFacilityService,
                SpecialActionOptionQuery = specialActionOptionQuery,
                RoundExecutionService = roundExecutionService,
                TextResolver = textResolver,
                Seed = seed,
                FastMode = fastMode,
                FullValidationMode = fullValidationMode
            };
        }

        public static HeadlessMatchSession ReplayFromSave(MatchSaveData saveData, string contentRoot = null, bool fastMode = true)
        {
            if (saveData == null) throw new ArgumentNullException(nameof(saveData));
            saveData.Validate();
            var launch = saveData.ReadLaunchMetadata();
            var pack = ExternalContentPack.Load(string.IsNullOrWhiteSpace(contentRoot) ? ResolveDefaultContentRoot() : contentRoot);
            var seats = saveData.Seats.Select(s => s.ToSeat()).ToList();
            var config = launch.Configuration.Clone();
            config.PlayerStageSchedulingMode = saveData.Mode == LaunchMode.Local
                ? PlayerStageSchedulingMode.Sequential
                : PlayerStageSchedulingMode.Concurrent;

            var headless = CreateWithPack(
                pack,
                config,
                launch.EventDeckSeed,
                launch.LaunchPlayerOrder,
                saveData.GameId,
                fastMode,
                !fastMode,
                seats,
                GameplayRandomRuntime.Create(saveData.GameId));

            if (!string.IsNullOrWhiteSpace(saveData.ReplayCommandsJson))
            {
                MatchCommandReplayRecorder.ReplayIntoSession(headless.Session, saveData.ReplayCommandsJson);
            }
            return headless;
        }
    }

    public sealed class MatchReplayVerificationResult
    {
        public bool Succeeded;
        public string Diagnostic = string.Empty;
        public int ReplayedCommandCount;
        public int ExpectedRound;
        public int ActualRound;
        public int ExpectedStateRevision;
        public int ActualStateRevision;
        public Dictionary<int, int> ExpectedScores = new Dictionary<int, int>();
        public Dictionary<int, int> ActualScores = new Dictionary<int, int>();
    }

    public static class MatchReplayVerifier
    {
        public static MatchReplayVerificationResult Verify(MatchSaveData saveData, string contentRoot = null)
        {
            var result = new MatchReplayVerificationResult();
            if (saveData == null)
            {
                result.Diagnostic = "存档为空。";
                return result;
            }

            try
            {
                var log = MatchCommandReplayRecorder.Parse(saveData.ReplayCommandsJson);
                result.ReplayedCommandCount = log.Commands?.Count ?? 0;

                var archiveState = saveData.ReadArchiveState();
                result.ExpectedRound = (int?)archiveState?["Round"] ?? saveData.Round;
                result.ExpectedStateRevision = (int?)archiveState?["EffectRuntime"]?["StateRevision"] ?? 0;
                if (archiveState?["Players"] is JArray playersArray)
                {
                    foreach (var p in playersArray)
                    {
                        int pid = (int)p["PlayerId"];
                        int score = (int?)p["Score"] ?? 0;
                        result.ExpectedScores[pid] = score;
                    }
                }

                var replayed = HeadlessMatchSessionFactory.ReplayFromSave(saveData, contentRoot, fastMode: true);
                var state = replayed.Session.State;
                result.ActualRound = state.Round;
                result.ActualStateRevision = state.EffectRuntime?.StateRevision ?? 0;
                foreach (var p in state.Players)
                {
                    result.ActualScores[p.PlayerId] = p.Score;
                }

                bool scoresMatch = result.ExpectedScores.Count == result.ActualScores.Count &&
                    result.ExpectedScores.All(kv => result.ActualScores.TryGetValue(kv.Key, out int actual) && actual == kv.Value);

                if (result.ActualRound != result.ExpectedRound)
                {
                    result.Diagnostic = $"回合不一致: 期望 {result.ExpectedRound}, 实际 {result.ActualRound}";
                    return result;
                }
                if (!scoresMatch)
                {
                    result.Diagnostic = "玩家得分不一致。";
                    return result;
                }

                result.Succeeded = true;
                result.Diagnostic = "重放验证通过。";
                return result;
            }
            catch (Exception ex)
            {
                result.Succeeded = false;
                result.Diagnostic = ex.Message;
                return result;
            }
        }
    }
}
